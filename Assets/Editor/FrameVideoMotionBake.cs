using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Passes on the decoded frames that a video with motion stores, and builds the motion fields between them on worker threads.
    /// </summary>
    /// <remarks>
    /// Stores every Nth decoded frame and the last one, so the video ends on the source's last frame.
    /// Builds each motion field from its two stored frames and the decoded frames between them.
    /// The fields come out in pair order, so the stream file doesn't depend on the thread count.
    /// </remarks>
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

        /// <param name="source">Gives every decoded frame, at the content size.</param>
        /// <param name="contentWidth">The decoded frames' width.</param>
        /// <param name="contentHeight">The decoded frames' height.</param>
        /// <param name="width">The stream file's padded width, which the motion field covers.</param>
        /// <param name="height">The stream file's padded height.</param>
        /// <param name="hasAlpha">True for a video with alpha, where the motion search ignores invisible color and its check scores over gray.</param>
        /// <param name="blackThreshold">An opaque video's black threshold. Its empty blocks turn black for the motion search too.</param>
        /// <param name="settings">The motion settings.</param>
        /// <param name="threads">How many motion fields can build at once, each on one thread.</param>
        /// <param name="kernels">The loops of the motion search, such as their Burst versions.</param>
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

        /// <summary>How many motion fields can build at once.</summary>
        public readonly int threadCount;

        /// <summary>The build time of the motion fields, summed over their threads.</summary>
        public TimeSpan buildTimeTotal => TimeSpan.FromTicks(Interlocked.Read(ref buildTicks));

        /// <summary>How many frames were decoded so far, stored or not.</summary>
        public int decodedFrameCount => decodedFrames;

        /// <summary>
        /// Fills <paramref name="buffer"/> with the next stored frame and returns its size, as a <see cref="FrameVideoBaker.FrameReader"/> does.
        /// </summary>
        /// <remarks>
        /// Returns 0 once the frames end, or -1 when the read was canceled.
        /// When the decode ends between two stored frames, stores the last decoded one too, so its motion pair is shorter than the interval.
        /// </remarks>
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
        /// Stores the last decoded frame, unless it is stored already, and copies it into <paramref name="buffer"/>. Returns its size, or 0.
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

        /// <summary>Waits for every motion field and returns their stored bytes in pair order.</summary>
        /// <remarks>
        /// Throws the exception of a build that failed.
        /// <paramref name="warpedBlocks"/> and <paramref name="blockCount"/> count the motion blocks of every pair.
        /// </remarks>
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
            // Wait for a free slot, so at most threadCount fields keep their frames in memory.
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

        /// <summary>
        /// Returns a padded copy of a decoded frame, with its edges repeated and its empty blocks black, as the stream file shows it.
        /// </summary>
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

        /// <summary>Turns every empty block opaque black, as the stream file shows it.</summary>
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

        /// <summary>Waits for the motion fields that are still building, so none outlives the bake.</summary>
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
                    // Ignore it, because Finish throws it too, or the bake already ended for another reason.
                }
            }

            slots.Dispose();
        }
    }
}
