using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Stands between the decoder and the bake for a video baked with motion: it passes on every Nth decoded frame, which the bake compresses
    /// and stores, and builds each pair's motion field from the two stored frames and the decoded frames between them, on worker threads.
    /// Fields build apart and land in pair order, so the stream doesn't depend on the thread count.
    /// </summary>
    sealed class FrameVideoMotionBake : IDisposable
    {
        readonly FrameVideoBaker.FrameReader source;
        readonly int contentWidth, contentHeight, width, height;
        readonly bool hasAlpha;
        readonly bool hasLoopPair;
        readonly FrameVideoMotionSettings settings;
        readonly FrameVideoMotionKernels kernels;
        readonly SemaphoreSlim slots;
        readonly List<Task<FrameVideoMotionResult>> builds = new List<Task<FrameVideoMotionResult>>();
        readonly List<byte[]> between = new List<byte[]>();
        readonly Stopwatch buildTime = new Stopwatch();
        long buildTicks;
        byte[] firstStored;
        byte[] lastStored;
        bool hasEnded;

        /// <param name="source">The decoder's frames, every one, at the content size.</param>
        /// <param name="contentWidth">The decoded frames' width.</param>
        /// <param name="contentHeight">The decoded frames' height.</param>
        /// <param name="width">The stream's padded width, which the field covers.</param>
        /// <param name="height">The stream's padded height.</param>
        /// <param name="hasAlpha">True for a BC7 video with alpha, whose search ignores invisible color and whose check scores over gray.</param>
        /// <param name="hasLoopPair">True to build a field from the last stored frame to the first too, for a looping video.</param>
        /// <param name="settings">The motion settings.</param>
        /// <param name="threads">The most fields that build at once, each on one thread.</param>
        /// <param name="kernels">The search's loops, such as their Burst entry points.</param>
        public FrameVideoMotionBake(FrameVideoBaker.FrameReader source, int contentWidth, int contentHeight, int width, int height, bool hasAlpha, bool hasLoopPair,
            FrameVideoMotionSettings settings, int threads, FrameVideoMotionKernels kernels)
        {
            settings.Check();
            this.source = source;
            this.contentWidth = contentWidth;
            this.contentHeight = contentHeight;
            this.width = width;
            this.height = height;
            this.hasAlpha = hasAlpha;
            this.hasLoopPair = hasLoopPair;
            this.settings = settings;
            this.kernels = kernels;
            slots = new SemaphoreSlim(Math.Max(1, threads));
            threadCount = Math.Max(1, threads);
        }

        /// <summary>The most fields that build at once.</summary>
        public readonly int threadCount;

        /// <summary>The fields' build time summed over their threads.</summary>
        public TimeSpan buildTimeTotal => TimeSpan.FromTicks(Interlocked.Read(ref buildTicks));

        /// <summary>
        /// A <see cref="FrameVideoBaker.FrameReader"/>: fills <paramref name="buffer"/> with the next stored frame, reading past the frames between,
        /// and returns its size, 0 once the frames ended, or -1 when the read was canceled.
        /// </summary>
        public int Read(byte[] buffer, Func<bool> isCanceled)
        {
            if (hasEnded)
                return 0;

            if (firstStored != null)
            {
                // The frames between this stored frame and the next. The decode can end among them.
                while (between.Count < settings.interval - 1)
                {
                    int readBetween = source(buffer, isCanceled);
                    if (readBetween <= 0)
                        return End(readBetween);

                    between.Add(Padded(buffer));
                }
            }

            int read = source(buffer, isCanceled);
            if (read <= 0)
                return End(read);

            byte[] stored = Padded(buffer);
            if (firstStored == null)
            {
                firstStored = stored;
            }
            else
            {
                StartBuild(lastStored, between.ToArray(), stored);
                between.Clear();
            }

            lastStored = stored;
            return read;
        }

        int End(int read)
        {
            if (read < 0)
                return read;

            hasEnded = true;
            return 0;
        }

        /// <summary>
        /// Waits for every field, adds the loop pair's when the video loops, and returns their stored bytes in pair order.
        /// Throws what a build threw. <paramref name="warpedBlocks"/> and <paramref name="blockCount"/> count over every pair.
        /// </summary>
        public List<byte[]> Finish(out long warpedBlocks, out long blockCount, out long storedBytes)
        {
            // The loop pair goes from the last stored frame to the first, through the frames the decode gave after the last stored one.
            if (hasLoopPair && firstStored != null)
                StartBuild(lastStored, between.ToArray(), firstStored);

            List<byte[]> fields = new List<byte[]>(builds.Count);
            warpedBlocks = 0;
            blockCount = 0;
            storedBytes = 0;

            for (int i = 0; i < builds.Count; i++)
            {
                FrameVideoMotionResult result = builds[i].GetAwaiter().GetResult();
                fields.Add(result.stored);
                warpedBlocks += result.warpedBlocks;
                blockCount += result.blockCount;
                storedBytes += result.stored.Length;
            }

            return fields;
        }

        void StartBuild(byte[] a, byte[][] frames, byte[] b)
        {
            // Waits for a free slot, so at most threadCount fields hold their frames at once.
            slots.Wait();
            builds.Add(Task.Run(() =>
            {
                long start = Stopwatch.GetTimestamp();
                try
                {
                    return FrameVideoMotionField.Build(a, b, frames, width, height, hasAlpha, settings, 1, kernels);
                }
                finally
                {
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    Interlocked.Add(ref buildTicks, (long)(elapsed * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)));
                    slots.Release();
                }
            }));
        }

        /// <summary>A copy of a decoded frame at the padded size, its edges repeated into the padding, as the bake pads the frames it stores.</summary>
        byte[] Padded(byte[] content)
        {
            byte[] padded = new byte[width * height * 4];
            int rowBytes = contentWidth * 4;

            for (int y = 0; y < height; y++)
            {
                int sourceRow = Math.Min(y, contentHeight - 1);
                Buffer.BlockCopy(content, sourceRow * rowBytes, padded, y * width * 4, rowBytes);

                for (int x = contentWidth; x < width; x++)
                {
                    Buffer.BlockCopy(content, sourceRow * rowBytes + (contentWidth - 1) * 4, padded, (y * width + x) * 4, 4);
                }
            }

            return padded;
        }

        /// <summary>Waits for the fields still building, as after a cancel, so none runs on once the bake ends.</summary>
        public void Dispose()
        {
            for (int i = 0; i < builds.Count; i++)
            {
                try
                {
                    builds[i].Wait();
                }
                catch (AggregateException)
                {
                    // Finish reports a build's failure. A bake that ends early has its own reason.
                }
            }

            slots.Dispose();
        }
    }
}
