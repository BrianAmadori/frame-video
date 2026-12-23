using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Holds the two slowest loops of a motion bake as delegates, so Burst can replace them.
    /// </summary>
    /// <remarks>
    /// The delegates keep this Unity-free assembly without a reference to Burst. Every version of a loop must give the same bytes.
    /// </remarks>
    public sealed unsafe class FrameVideoMotionKernels
    {
        /// <summary>The signature of <see cref="FrameVideoMotion.SearchRow"/>.</summary>
        public delegate void SearchRowKernel(byte* a, byte* b, byte* quarterA, byte* quarterB, int width, int height, int blockSize, int searchRange, int row,
            sbyte* vectorsX, sbyte* vectorsY);

        /// <summary>The signature of <see cref="FrameVideoMotion.Rebuild"/>.</summary>
        public delegate void RebuildKernel(byte* a, byte* b, int width, int height, sbyte* vectorsX, sbyte* vectorsY, byte* warps, int blockSize,
            int tNumerator, int tDenominator, int firstRow, int rowCount, byte* destination);

        /// <summary>The default loops, which are the managed methods of <see cref="FrameVideoMotion"/>.</summary>
        public static readonly FrameVideoMotionKernels Managed = new FrameVideoMotionKernels(FrameVideoMotion.SearchRow, FrameVideoMotion.Rebuild);

        public readonly SearchRowKernel searchRow;
        public readonly RebuildKernel rebuild;

        /// <summary>Creates kernels from another version of the loops, such as Burst entry points.</summary>
        public FrameVideoMotionKernels(SearchRowKernel searchRow, RebuildKernel rebuild)
        {
            this.searchRow = searchRow;
            this.rebuild = rebuild;
        }
    }

    /// <summary>The settings of a motion bake. The stream file keeps all of them except the bias.</summary>
    public struct FrameVideoMotionSettings
    {
        /// <summary>How many decoded frames each stored frame stands for, 2 to 4.</summary>
        public int interval;

        /// <summary>The motion block size, 8 or 16 pixels.</summary>
        public int blockSize;

        /// <summary>The longest motion between two stored frames that the search finds, 16 or 32 pixels.</summary>
        public int searchRange;

        /// <summary>How much better than a crossfade a motion block must score to warp, from -50 to 50 percent.</summary>
        public int biasPercent;

        /// <summary>Throws <see cref="ArgumentException"/> when a setting is out of its range.</summary>
        public void Check()
        {
            if (interval < FrameVideoMotion.MinInterval || interval > FrameVideoMotion.MaxInterval)
                throw new ArgumentException($"A motion interval of {interval} isn't between {FrameVideoMotion.MinInterval} and {FrameVideoMotion.MaxInterval}.");

            if (!FrameVideoMotion.IsBlockSize(blockSize))
                throw new ArgumentException($"A motion block size of {blockSize} isn't {FrameVideoMotion.SmallBlock} or {FrameVideoMotion.LargeBlock}.");

            if (!FrameVideoMotion.IsSearchRange(searchRange))
                throw new ArgumentException($"A motion search range of {searchRange} isn't {FrameVideoMotion.ShortRange} or {FrameVideoMotion.LongRange}.");

            if (biasPercent < -50 || biasPercent > 50)
                throw new ArgumentException($"A motion bias of {biasPercent}% isn't between -50% and 50%.");
        }
    }

    /// <summary>The motion field of one motion pair, as the stream file stores it.</summary>
    public sealed class FrameVideoMotionResult
    {
        /// <summary>The field packed with LZ4, or unpacked when packing doesn't help. Empty when the whole pair crossfades.</summary>
        public byte[] stored = new byte[0];

        /// <summary>How many motion blocks warp.</summary>
        public int warpedBlocks;

        /// <summary>How many motion blocks the field has.</summary>
        public int blockCount;
    }

    /// <summary>
    /// Builds motion fields, and keeps the motion only where it gets closer to the real frames than a crossfade.
    /// </summary>
    public static unsafe class FrameVideoMotionField
    {
        /// <summary>The LZ4 level of the fields, the same one that packs the frames.</summary>
        const int Lz4Level = 9;

        /// <summary>
        /// Builds the motion field between two stored frames. It is empty when they are the same, or have no frames between them.
        /// </summary>
        /// <remarks>
        /// <paramref name="a"/> and <paramref name="b"/> are padded RGBA32 frames, from the bottom row up.
        /// <paramref name="between"/> holds the decoded frames between them, in order and evenly spaced.
        /// </remarks>
        /// <param name="threads">How many threads to use. The field is the same with any count.</param>
        /// <param name="kernels">The loops to run, or null for the managed ones. The field is the same with either.</param>
        public static FrameVideoMotionResult Build(byte[] a, byte[] b, IReadOnlyList<byte[]> between, int width, int height, bool hasAlpha,
            FrameVideoMotionSettings settings, int threads = 1, FrameVideoMotionKernels kernels = null)
        {
            settings.Check();
            kernels = kernels ?? FrameVideoMotionKernels.Managed;

            int blockSize = settings.blockSize;
            int gridWidth = FrameVideoMotion.GridSize(width, blockSize);
            int gridHeight = FrameVideoMotion.GridSize(height, blockSize);
            int blockCount = gridWidth * gridHeight;
            int frameBytes = width * height * 4;
            FrameVideoMotionResult result = new FrameVideoMotionResult { blockCount = blockCount };

            if (a.Length < frameBytes || b.Length < frameBytes)
                throw new ArgumentException($"Frames of {width}x{height} need {frameBytes} bytes.");

            // Crossfade when the frames are the same, or have none between them.
            if (between.Count == 0 || BytesEqual(a, b, frameBytes))
                return result;

            ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };

            // Pad the planes, so the search doesn't have to clamp every sample.
            int padding = FrameVideoMotion.FullPadding(blockSize, settings.searchRange);
            int quarterPadding = FrameVideoMotion.QuarterPadding(blockSize, settings.searchRange);
            int quarterWidth = width / 4, quarterHeight = height / 4;
            int paddedWidth = width + 2 * padding, paddedHeight = height + 2 * padding;
            int paddedQuarterWidth = quarterWidth + 2 * quarterPadding, paddedQuarterHeight = quarterHeight + 2 * quarterPadding;
            int planeOrigin = (padding * paddedWidth + padding) * 4;
            int quarterOrigin = (quarterPadding * paddedQuarterWidth + quarterPadding) * 4;

            byte[] plane = new byte[frameBytes], quarter = new byte[frameBytes / 16];
            byte[] paddedA = new byte[paddedWidth * paddedHeight * 4], paddedB = new byte[paddedA.Length];
            byte[] paddedQuarterA = new byte[paddedQuarterWidth * paddedQuarterHeight * 4], paddedQuarterB = new byte[paddedQuarterA.Length];
            sbyte[] rawX = new sbyte[blockCount], rawY = new sbyte[blockCount];
            sbyte[] vectorsX = new sbyte[blockCount], vectorsY = new sbyte[blockCount];

            fixed (byte* pa = a, pb = b, pm = plane, pq = quarter, ppa = paddedA, ppb = paddedB, pqa = paddedQuarterA, pqb = paddedQuarterB)
            {
                FrameVideoMotion.MatchPlane(pa, width * height, hasAlpha, pm);
                FrameVideoMotion.PadPlane(pm, width, height, padding, ppa);
                FrameVideoMotion.QuarterPlane(pm, width, height, pq);
                FrameVideoMotion.PadPlane(pq, quarterWidth, quarterHeight, quarterPadding, pqa);

                FrameVideoMotion.MatchPlane(pb, width * height, hasAlpha, pm);
                FrameVideoMotion.PadPlane(pm, width, height, padding, ppb);
                FrameVideoMotion.QuarterPlane(pm, width, height, pq);
                FrameVideoMotion.PadPlane(pq, quarterWidth, quarterHeight, quarterPadding, pqb);
            }

            // Search the rows in parallel, because each one has its own vectors.
            Parallel.For(0, gridHeight, options, row =>
            {
                fixed (byte* ppa = paddedA, ppb = paddedB, pqa = paddedQuarterA, pqb = paddedQuarterB)
                fixed (sbyte* px = rawX, py = rawY)
                {
                    kernels.searchRow(ppa + planeOrigin, ppb + planeOrigin, pqa + quarterOrigin, pqb + quarterOrigin, width, height, blockSize, settings.searchRange, row, px, py);
                }
            });

            fixed (sbyte* prx = rawX, pry = rawY, pvx = vectorsX, pvy = vectorsY)
            {
                FrameVideoMotion.Median(prx, pry, gridWidth, gridHeight, pvx, pvy);
            }

            byte[] warps = CheckWarps(a, b, between, width, height, hasAlpha, settings, vectorsX, vectorsY, options, kernels);

            for (int i = 0; i < blockCount; i++)
            {
                result.warpedBlocks += warps[i];
            }

            if (result.warpedBlocks == 0)
                return result;

            byte[] field = new byte[FrameVideoMotion.FieldSize(blockCount)];
            fixed (sbyte* pvx = vectorsX, pvy = vectorsY)
            fixed (byte* pw = warps, pf = field)
            {
                FrameVideoMotion.PackField(pvx, pvy, pw, blockCount, pf);
            }

            result.stored = Pack(field);
            return result;
        }

        /// <summary>
        /// Rebuilds the real frames both ways, and returns 1 for each motion block that warps and 0 for the others.
        /// </summary>
        static byte[] CheckWarps(byte[] a, byte[] b, IReadOnlyList<byte[]> between, int width, int height, bool hasAlpha, FrameVideoMotionSettings settings,
            sbyte[] vectorsX, sbyte[] vectorsY, ParallelOptions options, FrameVideoMotionKernels kernels)
        {
            int blockSize = settings.blockSize;
            int gridWidth = FrameVideoMotion.GridSize(width, blockSize);
            int gridHeight = FrameVideoMotion.GridSize(height, blockSize);
            int blockCount = gridWidth * gridHeight;
            byte[] noWarps = new byte[blockCount];
            long[] motionErrors = new long[blockCount];
            long[] crossfadeErrors = new long[blockCount];
            byte[] warped = new byte[width * height * 4];
            byte[] crossfaded = new byte[width * height * 4];

            for (int i = 0; i < between.Count; i++)
            {
                byte[] truth = between[i];
                // Space the frames by count, because the last pair can be shorter.
                int tNumerator = i + 1;
                int tDenominator = between.Count + 1;

                // Rebuild the rows in parallel, because each one has its own pixels.
                Parallel.For(0, gridHeight, options, row =>
                {
                    int firstRow = row * blockSize;
                    int rowCount = Math.Min(blockSize, height - firstRow);

                    fixed (byte* pa = a, pb = b, pw = warped, pc = crossfaded, pn = noWarps)
                    fixed (sbyte* px = vectorsX, py = vectorsY)
                    {
                        kernels.rebuild(pa, pb, width, height, px, py, null, blockSize, tNumerator, tDenominator, firstRow, rowCount, pw);
                        kernels.rebuild(pa, pb, width, height, px, py, pn, blockSize, tNumerator, tDenominator, firstRow, rowCount, pc);
                    }
                });

                fixed (byte* pt = truth, pw = warped, pc = crossfaded)
                fixed (long* pme = motionErrors, pce = crossfadeErrors)
                {
                    FrameVideoMotion.AddBlockErrors(pt, pw, width, height, blockSize, hasAlpha, pme);
                    FrameVideoMotion.AddBlockErrors(pt, pc, width, height, blockSize, hasAlpha, pce);
                }
            }

            byte[] warps = new byte[blockCount];
            for (int i = 0; i < blockCount; i++)
            {
                warps[i] = FrameVideoMotion.KeepsMotion(motionErrors[i], crossfadeErrors[i], settings.biasPercent) ? (byte)1 : (byte)0;
            }

            return warps;
        }

        /// <summary>Packs a motion field with LZ4. Returns it unpacked when packing doesn't help.</summary>
        static byte[] Pack(byte[] field)
        {
            byte[] packed = new byte[field.Length];
            byte[] state = new byte[FrameVideoLz4HcEncoder.StateSize];

            // One byte less, so a field that doesn't shrink won't fit.
            int size = FrameVideoLz4HcEncoder.Encode(field, field.Length, packed, field.Length - 1, Lz4Level, state);
            if (size <= 0 || size >= field.Length)
                return field;

            Array.Resize(ref packed, size);
            return packed;
        }

        static bool BytesEqual(byte[] a, byte[] b, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (a[i] != b[i])
                    return false;
            }

            return true;
        }
    }
}
