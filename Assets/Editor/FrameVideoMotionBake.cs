using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Stands between the decoder and the bake for a video baked with motion: it passes on every Nth decoded frame, which the bake compresses
    /// and stores, plus the last decoded frame when the decode ends between them, so the video ends on the source's last frame.
    /// It builds each pair's motion field from the two stored frames and the decoded frames between them, on worker threads.
    /// Fields build apart and land in pair order, so the stream doesn't depend on the thread count.
    /// </summary>
    sealed class FrameVideoMotionBake : IDisposable
    {
        readonly FrameVideoBaker.FrameReader source;
        readonly int contentWidth, contentHeight, width, height;
        readonly bool hasAlpha;
        readonly int blackThreshold;
        readonly FrameVideoMotionSettings settings;
        readonly FrameVideoMotionKernels kernels;
        readonly SemaphoreSlim slots;
        readonly List<Task<FrameVideoMotionResult>> builds = new List<Task<FrameVideoMotionResult>>();
        readonly List<byte[]> between = new List<byte[]>();
        readonly Stopwatch buildTime = new Stopwatch();
        long buildTicks;
        byte[] lastStored;
        byte[] lastBetween;
        bool hasEnded;
        int decodedFrames;

        /// <param name="source">The decoder's frames, every one, at the content size.</param>
        /// <param name="contentWidth">The decoded frames' width.</param>
        /// <param name="contentHeight">The decoded frames' height.</param>
        /// <param name="width">The stream's padded width, which the field covers.</param>
        /// <param name="height">The stream's padded height.</param>
        /// <param name="hasAlpha">True for a BC7 video with alpha, whose search ignores invisible color and whose check scores over gray.</param>
        /// <param name="blackThreshold">An opaque video's black threshold: blocks the bake stores as black are black in the frames the search and the check see too.</param>
        /// <param name="settings">The motion settings.</param>
        /// <param name="threads">The most fields that build at once, each on one thread.</param>
        /// <param name="kernels">The search's loops, such as their Burst entry points.</param>
        public FrameVideoMotionBake(FrameVideoBaker.FrameReader source, int contentWidth, int contentHeight, int width, int height, bool hasAlpha, int blackThreshold,
            FrameVideoMotionSettings settings, int threads, FrameVideoMotionKernels kernels)
        {
            settings.Check();
            this.source = source;
            this.contentWidth = contentWidth;
            this.contentHeight = contentHeight;
            this.width = width;
            this.height = height;
            this.hasAlpha = hasAlpha;
            this.blackThreshold = hasAlpha ? 0 : blackThreshold;
            this.settings = settings;
            this.kernels = kernels;
            slots = new SemaphoreSlim(Math.Max(1, threads));
            threadCount = Math.Max(1, threads);
        }

        /// <summary>The most fields that build at once.</summary>
        public readonly int threadCount;

        /// <summary>The fields' build time summed over their threads.</summary>
        public TimeSpan buildTimeTotal => TimeSpan.FromTicks(Interlocked.Read(ref buildTicks));

        /// <summary>The number of frames the decoder gave so far, stored or not.</summary>
        public int decodedFrameCount => decodedFrames;

        /// <summary>
        /// A <see cref="FrameVideoBaker.FrameReader"/>: fills <paramref name="buffer"/> with the next stored frame, reading past the frames between,
        /// and returns its size, 0 once the frames ended, or -1 when the read was canceled. When the decode ends among the frames between,
        /// the last of them is the video's last frame, so it is stored too, and its pair is shorter than the interval.
        /// </summary>
        public int Read(byte[] buffer, Func<bool> isCanceled)
        {
            if (hasEnded)
                return 0;

            if (lastStored != null)
            {
                while (between.Count < settings.interval - 1)
                {
                    int readBetween = source(buffer, isCanceled);
                    if (readBetween < 0)
                        return readBetween;

                    if (readBetween == 0)
                        return EndAmongFramesBetween(buffer);

                    decodedFrames++;
                    between.Add(Padded(buffer));
                    if (lastBetween == null || lastBetween.Length != buffer.Length)
                        lastBetween = new byte[buffer.Length];

                    Buffer.BlockCopy(buffer, 0, lastBetween, 0, buffer.Length);
                }
            }

            int read = source(buffer, isCanceled);
            if (read < 0)
                return read;

            if (read == 0)
                return EndAmongFramesBetween(buffer);

            decodedFrames++;
            Store(buffer);
            return read;
        }

        /// <summary>
        /// Ends the frames after the decode ended: with frames read past the last stored one, the last of them becomes the last stored frame,
        /// and its content goes into <paramref name="buffer"/>. Returns its size, or 0 when there was none.
        /// </summary>
        int EndAmongFramesBetween(byte[] buffer)
        {
            hasEnded = true;
            if (between.Count == 0)
                return 0;

            between.RemoveAt(between.Count - 1);
            Buffer.BlockCopy(lastBetween, 0, buffer, 0, buffer.Length);
            Store(buffer);
            return buffer.Length;
        }

        void Store(byte[] content)
        {
            byte[] stored = Padded(content);
            if (lastStored != null)
            {
                StartBuild(lastStored, between.ToArray(), stored);
                between.Clear();
            }

            lastStored = stored;
        }

        /// <summary>
        /// Waits for every field and returns their stored bytes in pair order. Throws what a build threw.
        /// <paramref name="warpedBlocks"/> and <paramref name="blockCount"/> count over every pair.
        /// </summary>
        public List<byte[]> Finish(out long warpedBlocks, out long blockCount, out long storedBytes)
        {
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

            if (blackThreshold > 0)
                BlackOutEmptyBlocks(padded);

            return padded;
        }

        /// <summary>Makes every block the bake stores as empty, at or below the black threshold, opaque black, as the stream shows it.</summary>
        void BlackOutEmptyBlocks(byte[] padded)
        {
            int blocksWide = width / FrameVideoBlockMap.BlockPixels;
            int blockRows = height / FrameVideoBlockMap.BlockPixels;
            bool[] storedBlocks = new bool[blocksWide * blockRows];
            FrameVideoBlockMap.FindStoredBlocks(padded, width, height, false, blackThreshold, storedBlocks, 0, blockRows);

            for (int block = 0; block < storedBlocks.Length; block++)
            {
                if (storedBlocks[block])
                    continue;

                int x0 = block % blocksWide * FrameVideoBlockMap.BlockPixels, y0 = block / blocksWide * FrameVideoBlockMap.BlockPixels;
                for (int y = y0; y < y0 + FrameVideoBlockMap.BlockPixels; y++)
                {
                    for (int x = x0; x < x0 + FrameVideoBlockMap.BlockPixels; x++)
                    {
                        int i = (y * width + x) * 4;
                        padded[i] = 0;
                        padded[i + 1] = 0;
                        padded[i + 2] = 0;
                        padded[i + 3] = 255;
                    }
                }
            }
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
