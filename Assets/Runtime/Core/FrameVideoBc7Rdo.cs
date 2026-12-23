using System;

namespace Brian.FrameVideo
{
    /// <summary>Lets each BC7 block copy an earlier block's bytes, when the bytes saved outweigh the error.</summary>
    /// <remarks>
    /// <para>
    /// The pass runs after the encoder and before the lossless pass. A block may take the 16 bytes of one of the <see cref="Window"/> stored blocks
    /// before it, in stream order, when that costs less in <c>error + lambda * estimated packed bytes</c>.
    /// A repeated block packs to almost nothing in LZ4 and Boludin, so a higher lambda trades picture for size.
    /// </para>
    /// <para>
    /// The error compares a block's decode with the pixels that the encoder was given. It sums the squared differences of their alpha,
    /// and of their red, green and blue premultiplied by alpha as <c>(c * a + 127) / 255</c>. A pixel at alpha 0 adds no color error, because it shows nothing.
    /// A candidate whose pixels at alpha 0 differ from those of the block's own decode is never taken, so the pass never opens a hole
    /// in an effect or fills a clear area, at any lambda. The reserved mode, which Unity never writes, gets its own mask bit, so a valid block never takes it.
    /// </para>
    /// <para>
    /// The packed-bytes estimate follows LZ4, like the one of <see cref="FrameVideoBc1Rdo"/>. A block's own bytes are 16 literal bytes,
    /// a copy of an earlier block is one match of about 2 bytes, and a copy of the block just before is about half a byte.
    /// The costs count in half bytes: 32, 4 and 1.
    /// </para>
    /// <para>
    /// Lambda counts in sixteenths (<see cref="LambdaSteps"/>), so each strength is its own step, and lambda 16 weighs one byte as one unit of squared error.
    /// We need the finer step because BC7 blocks hold so little error that BC1's whole-number lambdas move too far at once.
    /// A clean clip lost 0.3 dB at a whole lambda of 1, and 1.3 dB at 2.
    /// </para>
    /// <para>
    /// Lambda 0 returns before touching anything. Each block is decoded once into a ring of premultiplied pixels and alpha-zero masks,
    /// so a candidate costs one mask compare and one 64-byte squared difference.
    /// Burst compiles the code because it is plain pointer code with no managed objects. Frames can run on any thread, because each frame is its own pass.
    /// </para>
    /// </remarks>
    public static unsafe class FrameVideoBc7Rdo
    {
        /// <summary>How many stored blocks before a block it may copy.</summary>
        public const int Window = 64;

        /// <summary>The size of a BC7 block.</summary>
        public const int BlockBytes = FrameVideoBc7Decoder.BlockBytes;

        /// <summary>One block's pixels: 16 RGBA32 pixels, 4 rows of 4.</summary>
        public const int BlockPixelBytes = FrameVideoBlockPacker.BlockPixelBytes;

        /// <summary>The block's own bytes, in half bytes: 16 literal bytes.</summary>
        public const int OwnHalfBytes = 32;

        /// <summary>A copy further back, in half bytes: one LZ4 match of about 2 bytes.</summary>
        public const int CopyHalfBytes = 4;

        /// <summary>A copy of the block just before, in half bytes, as it extends the match.</summary>
        public const int RunHalfBytes = 1;

        /// <summary>Lambda steps per unit, so lambda 16 weighs one byte as one unit of error.</summary>
        public const int LambdaSteps = 16;

        /// <summary>The weight of squared error, because lambda counts sixteenths and costs count half bytes.</summary>
        const int ErrorWeight = 2 * LambdaSteps;

        /// <summary>The ring of decoded blocks, a power of two above <see cref="Window"/>, so slots never clash.</summary>
        const int Ring = 128;

        /// <summary>A mask bit for the reserved mode, so no valid block matches it.</summary>
        const uint ReservedMask = 1u << 16;

        /// <summary>The scratch that <see cref="Apply"/> needs, for the decodes of the ring and of the current block.</summary>
        public const int ScratchBytes = Ring * BlockPixelBytes + Ring * sizeof(uint) + 2 * BlockPixelBytes;

        /// <summary>Returns the lambda in sixteenths for a Compression Strength, which is the strength itself.</summary>
        public static int LambdaOf(int compressionStrength)
        {
            return Math.Max(0, compressionStrength);
        }

        /// <summary>Rewrites <paramref name="blocks"/> in place, and returns how many changed their bytes.</summary>
        /// <remarks>
        /// Each block keeps its own bytes or takes an earlier block's bytes as they are by then, whichever costs least. A tie keeps the block's own bytes.
        /// </remarks>
        /// <param name="blocks">The frame's stored BC7 blocks, back to back, in stream order.</param>
        /// <param name="pixels">The pixels that the encoder compressed each block from, <see cref="BlockPixelBytes"/> per block, in the same order.</param>
        /// <param name="blockCount">The number of stored blocks.</param>
        /// <param name="lambda">How much squared error one byte saved is worth, in sixteenths. 0 or less leaves every block as it is.</param>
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

                    // Stop counting at the bound, because past it the copy can't win.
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

        /// <summary>Premultiplies 16 RGBA32 pixels as <c>(c * a + 127) / 255</c>, and keeps alpha.</summary>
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

        /// <summary>Returns the summed squared difference of the four channels of 16 RGBA32 pixels.</summary>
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

        /// <summary>Returns one bit per pixel whose alpha is 0, with pixel 0 in bit 0.</summary>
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

        /// <summary>Returns <see cref="Error"/>, but may stop once the sum reaches <paramref name="bound"/>.</summary>
        /// <remarks>It stops only after a row of 4 pixels, and returns that partial sum, at least <paramref name="bound"/>. Below the bound, it returns the whole error.</remarks>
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
