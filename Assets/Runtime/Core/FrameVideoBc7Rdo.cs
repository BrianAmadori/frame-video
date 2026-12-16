using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A rate-distortion pass over one frame's BC7 blocks, after the encoder and before the lossless pass. Each stored block may take the 16 bytes
    /// of one of the <see cref="Window"/> stored blocks before it in the frame, in stream order, when that costs less in
    /// <c>error + lambda * estimated packed bytes</c>. A block that repeats an earlier block's bytes packs to almost nothing in LZ4 and Boludin,
    /// so a higher lambda trades picture for size.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The error is the summed squared difference of the 16 pixels' premultiplied red, green and blue, each channel times its alpha as
    /// <c>(c * a + 127) / 255</c>, and of their alpha. A pixel at alpha 0 adds no color error, as it shows nothing.
    /// A candidate is never taken when its pixels at alpha 0 differ from those of the block's own decode, so the pass never opens a hole
    /// in an effect nor shows a clear area, at any lambda. The reserved mode, which Unity never writes, is never taken.
    /// </para>
    /// <para>
    /// The packed-bytes estimate follows LZ4, as <see cref="FrameVideoBc1Rdo"/>'s does: a block's own bytes are 16 literal bytes, a copy of an earlier
    /// block is one match, about 2 bytes, and a copy of the block just before is about half a byte. The costs count in half bytes: 32, 4 and 1.
    /// </para>
    /// <para>
    /// Lambda counts in sixteenths, <see cref="LambdaSteps"/>, so each strength is its own step: lambda 16 weighs a half byte as one unit of squared error.
    /// BC7 blocks hold so little error that BC1's whole-number lambdas move too far at once. A clean clip lost 0.3 dB at lambda 1 and 1.3 dB at lambda 2.
    /// </para>
    /// <para>
    /// Lambda 0 returns before touching anything. Each block is decoded once, into a ring of premultiplied pixels and alpha-zero masks,
    /// so a candidate costs one mask compare and one 64-byte squared difference.
    /// The code is plain pointer code with no managed objects, so Burst compiles it. Each frame is its own pass, so frames run on any thread.
    /// </para>
    /// </remarks>
    public static unsafe class FrameVideoBc7Rdo
    {
        /// <summary>How many stored blocks before a block it may copy.</summary>
        public const int Window = 64;

        /// <summary>The size of a BC7 block.</summary>
        public const int BlockBytes = FrameVideoBc7Decoder.BlockBytes;

        /// <summary>The size of one block's pixels as <see cref="Apply"/> reads them: 16 RGBA32 pixels, 4 rows of 4.</summary>
        public const int BlockPixelBytes = FrameVideoBlockPacker.BlockPixelBytes;

        /// <summary>The block's own bytes, in half bytes: 16 literal bytes.</summary>
        public const int OwnHalfBytes = 32;

        /// <summary>A copy of a block further back than the one just before, in half bytes: one LZ4 match, about 2 bytes.</summary>
        public const int CopyHalfBytes = 4;

        /// <summary>A copy of the block just before, in half bytes: about half a byte, as it usually extends the match before it.</summary>
        public const int RunHalfBytes = 1;

        /// <summary>Lambda counts in this many steps per unit, so lambda 16 is one unit of squared error per half byte.</summary>
        public const int LambdaSteps = 16;

        /// <summary>The weight of one unit of squared error in a cost: 2 x <see cref="LambdaSteps"/>, as the BC1 pass weighs error twice.</summary>
        const int ErrorWeight = 2 * LambdaSteps;

        /// <summary>The ring of decoded blocks: a power of two above <see cref="Window"/>, so the window and the current block never share a slot.</summary>
        const int Ring = 128;

        /// <summary>A mask bit above the 16 pixels' bits, set for a block in the reserved mode, so no block's mask equals it.</summary>
        const uint ReservedMask = 1u << 16;

        /// <summary>
        /// The scratch <see cref="Apply"/> needs: the premultiplied decodes and alpha-zero masks of the blocks in the window and of the block being chosen,
        /// one block's plain decode, and its premultiplied target pixels.
        /// </summary>
        public const int ScratchBytes = Ring * BlockPixelBytes + Ring * sizeof(uint) + 2 * BlockPixelBytes;

        /// <summary>
        /// The lambda, in sixteenths, for a video's Compression Strength: the strength itself, so strength 16 is lambda 1. 0 or less is no pass.
        /// </summary>
        public static int LambdaOf(int compressionStrength)
        {
            return Math.Max(0, compressionStrength);
        }

        /// <summary>
        /// Rewrites <paramref name="blocks"/> in place: each block keeps its own bytes or takes those an earlier block holds by then, whichever costs least.
        /// A tie keeps the block's own bytes. Returns how many blocks changed their bytes.
        /// </summary>
        /// <param name="blocks">The frame's stored BC7 blocks, back to back, in stream order.</param>
        /// <param name="pixels">The pixels the encoder compressed each block from, <see cref="BlockPixelBytes"/> per block, in the same order.</param>
        /// <param name="blockCount">The number of stored blocks.</param>
        /// <param name="lambda">How much squared error one half byte saved is worth, in sixteenths. 0 or less leaves every block as it is.</param>
        /// <param name="scratch"><see cref="ScratchBytes"/> bytes of scratch.</param>
        public static int Apply(byte* blocks, byte* pixels, int blockCount, int lambda, byte* scratch)
        {
            if (lambda <= 0)
                return 0;

            byte* ring = scratch;
            uint* masks = (uint*)(scratch + Ring * BlockPixelBytes);
            byte* decoded = scratch + Ring * BlockPixelBytes + Ring * sizeof(uint);
            byte* target = decoded + BlockPixelBytes;

            int changed = 0;
            for (int block = 0; block < blockCount; block++)
            {
                byte* own = blocks + block * BlockBytes;
                int slot = block & (Ring - 1);
                byte* ownPixels = ring + slot * BlockPixelBytes;

                bool isValid = FrameVideoBc7Decoder.Decode(own, decoded);
                Premultiply(decoded, ownPixels);
                uint ownMask = ClearMask(decoded) | (isValid ? 0 : ReservedMask);
                masks[slot] = ownMask;
                Premultiply(pixels + block * BlockPixelBytes, target);

                long best = (long)ErrorWeight * Error(ownPixels, target) + (long)lambda * OwnHalfBytes;
                int bestFrom = -1;

                int first = Math.Max(0, block - Window);
                for (int from = block - 1; from >= first; from--)
                {
                    int halfBytes = from == block - 1 ? RunHalfBytes : CopyHalfBytes;
                    long floor = (long)lambda * halfBytes;
                    if (floor >= best)
                        continue;

                    int fromSlot = from & (Ring - 1);
                    if (masks[fromSlot] != ownMask)
                        continue;

                    // The copy wins only when ErrorWeight x error + floor < best, so the error may stop counting once it reaches that bound.
                    int bound = (int)Math.Min(int.MaxValue, (best - floor + ErrorWeight - 1) / ErrorWeight);
                    int error = ErrorBelow(ring + fromSlot * BlockPixelBytes, target, bound);
                    long cost = (long)ErrorWeight * error + floor;
                    if (cost < best)
                    {
                        best = cost;
                        bestFrom = from;
                    }
                }

                if (bestFrom < 0)
                    continue;

                ulong* source = (ulong*)(blocks + bestFrom * BlockBytes);
                ulong* destination = (ulong*)own;
                if (source[0] != destination[0] || source[1] != destination[1])
                    changed++;

                destination[0] = source[0];
                destination[1] = source[1];

                ulong* sourcePixels = (ulong*)(ring + (bestFrom & (Ring - 1)) * BlockPixelBytes);
                ulong* ownWords = (ulong*)ownPixels;
                for (int i = 0; i < BlockPixelBytes / 8; i++)
                {
                    ownWords[i] = sourcePixels[i];
                }
            }

            return changed;
        }

        /// <summary>
        /// Premultiplies 16 RGBA32 pixels: each of red, green and blue becomes <c>(c * a + 127) / 255</c>, and alpha stays. Alpha 255 leaves a color as it is.
        /// </summary>
        public static void Premultiply(byte* rgba, byte* result)
        {
            for (int i = 0; i < BlockPixelBytes; i += 4)
            {
                int alpha = rgba[i + 3];
                result[i] = (byte)((rgba[i] * alpha + 127) / 255);
                result[i + 1] = (byte)((rgba[i + 1] * alpha + 127) / 255);
                result[i + 2] = (byte)((rgba[i + 2] * alpha + 127) / 255);
                result[i + 3] = (byte)alpha;
            }
        }

        /// <summary>The summed squared difference of 16 RGBA32 pixels' four channels.</summary>
        public static int Error(byte* a, byte* b)
        {
            int sum = 0;
            for (int i = 0; i < BlockPixelBytes; i++)
            {
                int difference = a[i] - b[i];
                sum += difference * difference;
            }

            return sum;
        }

        /// <summary>One bit per pixel whose alpha is 0, pixel 0 in bit 0.</summary>
        public static uint ClearMask(byte* rgba)
        {
            uint mask = 0;
            for (int pixel = 0; pixel < 16; pixel++)
            {
                if (rgba[pixel * 4 + 3] == 0)
                    mask |= 1u << pixel;
            }

            return mask;
        }

        /// <summary>
        /// <see cref="Error"/>, which may stop after any row of 4 pixels once the sum reaches <paramref name="bound"/>, and then returns that partial sum,
        /// at least <paramref name="bound"/>. Below the bound, it returns the whole error.
        /// </summary>
        static int ErrorBelow(byte* a, byte* b, int bound)
        {
            int sum = 0;
            for (int row = 0; row < BlockPixelBytes; row += 16)
            {
                for (int i = row; i < row + 16; i++)
                {
                    int difference = a[i] - b[i];
                    sum += difference * difference;
                }

                if (sum >= bound)
                    return sum;
            }

            return sum;
        }
    }
}
