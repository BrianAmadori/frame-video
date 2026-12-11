using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The motion search's two heavy loops, as delegates. <see cref="FrameVideoMotionField.Build"/> calls them through an instance,
    /// whose delegates default to the managed methods of <see cref="FrameVideoMotion"/>. The editor's bake passes Burst entry points,
    /// so this Unity-free assembly needs no Burst reference. Both give the same bytes.
    /// </summary>
    public sealed unsafe class FrameVideoMotionKernels
    {
        /// <summary>See <see cref="FrameVideoMotion.SearchRow"/>.</summary>
        public delegate void SearchRowKernel(byte* a, byte* b, byte* quarterA, byte* quarterB, int width, int height, int blockSize, int searchRange, int row,
            sbyte* vectorsX, sbyte* vectorsY);

        /// <summary>See <see cref="FrameVideoMotion.Rebuild"/>.</summary>
        public delegate void RebuildKernel(byte* a, byte* b, int width, int height, sbyte* vectorsX, sbyte* vectorsY, byte* warps, int blockSize,
            int tNumerator, int tDenominator, int firstRow, int rowCount, byte* destination);

        /// <summary>The managed kernels, which every call without other kernels uses.</summary>
        public static readonly FrameVideoMotionKernels Managed = new FrameVideoMotionKernels(FrameVideoMotion.SearchRow, FrameVideoMotion.Rebuild);

        public readonly SearchRowKernel searchRow;
        public readonly RebuildKernel rebuild;

        /// <summary>Kernels from other implementations of the same loops, such as their Burst entry points.</summary>
        public FrameVideoMotionKernels(SearchRowKernel searchRow, RebuildKernel rebuild)
        {
            this.searchRow = searchRow;
            this.rebuild = rebuild;
        }
    }

    /// <summary>The motion settings a video bakes with, as the stream records them.</summary>
    public struct FrameVideoMotionSettings
    {
        /// <summary>How many decoded frames each stored frame stands for, 2 to 4.</summary>
        public int interval;

        /// <summary>The field's block size in pixels, 8 or 16.</summary>
        public int blockSize;

        /// <summary>The longest motion between two stored frames the search finds, 16 or 32 pixels.</summary>
        public int searchRange;

        /// <summary>How much better motion must score than a crossfade for a block to keep it, in percent, -50 to 50.</summary>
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

    /// <summary>One pair's motion field as the stream stores it, with what the bake logs about it.</summary>
    public sealed class FrameVideoMotionResult
    {
        /// <summary>The bytes the stream stores: empty for a pair that crossfades everywhere, the LZ4 block, or the unpacked field when packing didn't make it smaller.</summary>
        public byte[] stored = new byte[0];

        /// <summary>The number of blocks that keep their motion.</summary>
        public int warpedBlocks;

        /// <summary>The number of blocks in the field.</summary>
        public int blockCount;
    }

    /// <summary>
    /// Builds one pair's motion field: matches stored frame A against stored frame B, filters the vectors, then keeps motion only on the blocks where
    /// warping rebuilds the real frames between them better than a crossfade does, as the bake can check, since it decoded those frames.
    /// </summary>
    public static unsafe class FrameVideoMotionField
    {
        /// <summary>The LZ4 level fields pack at, as frames do.</summary>
        const int Lz4Level = 9;

        /// <summary>
        /// Builds the field between stored frames <paramref name="a"/> and <paramref name="b"/>, padded RGBA32 frames of <paramref name="width"/> x <paramref name="height"/>,
        /// rows bottom first. <paramref name="between"/> holds the decoded frames between them, in order: with n of them, the i-th sits at (i + 1) / (n + 1)
        /// of the way, so the pair before a video's last frame, which can be shorter than the interval, scales by its own gap.
        /// With no frame between, the field is empty and the pair crossfades.
        /// </summary>
        /// <param name="threads">The threads the search and the check run on, 1 for one.</param>
        /// <param name="kernels">The loops to run, or null for the managed ones. The field doesn't depend on it.</param>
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

            // Two identical frames, or no real frames to check against, give an empty field: the pair crossfades, which shows the same picture.
            if (between.Count == 0 || BytesEqual(a, b, frameBytes))
                return result;

            ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };

            // The search samples padded planes, whose repeated edges stand in for clamping every sample.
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

            // Rows search apart: each writes only its own row, and reads only its own row's earlier vectors.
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
        /// Rebuilds every frame between A and B twice, warped on every block and crossfaded, sums each block's error against the real frames,
        /// and returns 1 per block that keeps its motion under the settings' bias, 0 per block that crossfades.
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
                int tNumerator = i + 1;
                int tDenominator = between.Count + 1;

                // Block rows rebuild apart, in slices of whole block rows, so each slice's errors land in its own blocks.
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

        /// <summary>Packs a field with LZ4, or keeps it unpacked when packing doesn't make it smaller.</summary>
        static byte[] Pack(byte[] field)
        {
            byte[] packed = new byte[field.Length];
            byte[] state = new byte[FrameVideoLz4HcEncoder.StateSize];

            // One byte less than the field, so a field that wouldn't get smaller fails to fit and is stored unpacked.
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
