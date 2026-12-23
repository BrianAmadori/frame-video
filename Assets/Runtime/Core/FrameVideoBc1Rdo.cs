using System;

namespace Brian.FrameVideo
{
    /// <summary>Rewrites some of a frame's BC1 blocks with the bytes of an earlier block, so the frame packs smaller.</summary>
    /// <remarks>
    /// <para>
    /// This is the RDO pass, which runs after the blocks are compressed and before they are packed. A block takes the 8 bytes of one of the
    /// <see cref="Window"/> stored blocks before it when that costs less in <c>error + lambda * estimated packed bytes</c>.
    /// A repeated block packs to almost nothing, so a higher lambda gives up picture quality for a smaller file.
    /// </para>
    /// <para>
    /// The error is the summed squared difference between a block's decoded pixels and the pixels it was compressed from.
    /// Alpha counts only when the video has it. In an opaque video, the transparent black of BC1's 3-color mode counts as the black that shows.
    /// </para>
    /// <para>
    /// The packed bytes are estimated as LZ4 packs them, and counted in half bytes so the costs stay whole numbers.
    /// </para>
    /// <para>
    /// <see cref="Apply"/> returns early at a lambda of 0. The cost alone would still swap a block when an earlier one decodes closer to its pixels.
    /// </para>
    /// <para>
    /// Burst can compile the code, because it has no managed objects. Each call touches only its own frame and scratch,
    /// so several threads can run it at once.
    /// </para>
    /// </remarks>
    public static unsafe class FrameVideoBc1Rdo
    {
        /// <summary>How many stored blocks back a block can copy from.</summary>
        public const int Window = 64;

        /// <summary>The size of a BC1 block, in bytes.</summary>
        public const int BlockBytes = 8;

        /// <summary>The bytes of a block's 16 RGBA32 pixels, stored as 4 rows of 4.</summary>
        public const int BlockPixelBytes = FrameVideoBlockPacker.BlockPixelBytes;

        /// <summary>The scratch bytes that <see cref="Apply"/> needs: the ring of decoded blocks, and one opaque block's target pixels.</summary>
        public const int ScratchBytes = (Ring + 1) * BlockPixelBytes;

        /// <summary>What a block's own bytes cost, in half bytes: 8 literal bytes.</summary>
        public const int OwnHalfBytes = 16;

        /// <summary>What a copy of an earlier block costs, in half bytes: one LZ4 match, about 2 bytes.</summary>
        public const int CopyHalfBytes = 4;

        /// <summary>What a copy of the block just before costs, in half bytes. It usually extends a match.</summary>
        public const int RunHalfBytes = 1;

        /// <summary>How many decoded blocks the ring holds. Must be a power of two above <see cref="Window"/>.</summary>
        /// <remarks>In a smaller ring, the current block would share a slot with a block of the window.</remarks>
        const int Ring = 128;

        /// <summary>Rewrites <paramref name="blocks"/> in place. Returns how many blocks changed their bytes.</summary>
        /// <remarks>
        /// Each block keeps its own bytes or takes those of an earlier block, whichever costs less. A tie keeps its own.
        /// The earlier block may be rewritten already.
        /// </remarks>
        /// <param name="blocks">The frame's stored BC1 blocks, back to back, in the order of the stream file.</param>
        /// <param name="pixels">The pixels that each block was compressed from, <see cref="BlockPixelBytes"/> per block, in the same order.</param>
        /// <param name="blockCount">How many stored blocks the frame has.</param>
        /// <param name="lambda">How much squared error one saved byte is worth. 0 or less leaves every block as it is.</param>
        /// <param name="hasAlpha">1 when the video has alpha, which then counts in the error. 0 for an opaque video.</param>
        /// <param name="scratch"><see cref="ScratchBytes"/> bytes that the pass overwrites.</param>
        public static int Apply(byte* blocks, byte* pixels, int blockCount, int lambda, int hasAlpha, byte* scratch)
        {
            if (lambda <= 0)
                return 0;

            // For opaque videos, set alpha to 255 on both sides, so it doesn't count.
            byte* opaqueTarget = scratch + Ring * BlockPixelBytes;

            int changed = 0;
            for (int block = 0; block < blockCount; block++)
            {
                byte* own = blocks + block * BlockBytes;
                byte* target = pixels + block * BlockPixelBytes;
                byte* decoded = scratch + (block & (Ring - 1)) * BlockPixelBytes;
                Decode(own, decoded);

                if (hasAlpha == 0)
                {
                    for (int i = 0; i < BlockPixelBytes; i += 4)
                    {
                        *(uint*)(opaqueTarget + i) = *(uint*)(target + i) | 0xFF000000u;
                        decoded[i + 3] = 255;
                    }

                    target = opaqueTarget;
                }

                long best = 2L * Error(decoded, target) + (long)lambda * OwnHalfBytes;
                int bestFrom = -1;

                int first = Math.Max(0, block - Window);
                for (int from = block - 1; from >= first; from--)
                {
                    int halfBytes = from == block - 1 ? RunHalfBytes : CopyHalfBytes;
                    long floor = (long)lambda * halfBytes;
                    if (floor >= best)
                        continue;

                    // Stop at this bound, because 2 x error + floor would reach best.
                    int bound = (int)Math.Min(int.MaxValue, (best - floor + 1) / 2);
                    int error = ErrorBelow(scratch + (from & (Ring - 1)) * BlockPixelBytes, target, bound);
                    long cost = 2L * error + floor;
                    if (cost < best)
                    {
                        best = cost;
                        bestFrom = from;
                    }
                }

                if (bestFrom < 0)
                    continue;

                byte* source = blocks + bestFrom * BlockBytes;
                if (*(ulong*)source != *(ulong*)own)
                    changed++;

                *(ulong*)own = *(ulong*)source;
                byte* sourceDecoded = scratch + (bestFrom & (Ring - 1)) * BlockPixelBytes;
                for (int i = 0; i < BlockPixelBytes; i += 8)
                {
                    *(ulong*)(decoded + i) = *(ulong*)(sourceDecoded + i);
                }
            }

            return changed;
        }

        /// <summary>Decodes a BC1 block into 16 RGBA32 pixels, 4 rows of 4.</summary>
        /// <remarks>
        /// The block has colors 0 and 1 in 5:6:5, and mixes colors 2 and 3 from them, rounded. When color 0 is above color 1 as a 16-bit number,
        /// colors 2 and 3 are a third and two thirds of the way to color 1, and every pixel is opaque.
        /// Otherwise color 2 is halfway, and color 3 is transparent black.
        /// </remarks>
        public static void Decode(byte* block, byte* rgba)
        {
            int color0 = block[0] | block[1] << 8;
            int color1 = block[2] | block[3] << 8;

            uint palette0 = Expand(color0) | 0xFF000000u;
            uint palette1 = Expand(color1) | 0xFF000000u;
            uint palette2;
            uint palette3;

            if (color0 > color1)
            {
                palette2 = Mix(palette0, palette1, 2, 1, 3) | 0xFF000000u;
                palette3 = Mix(palette0, palette1, 1, 2, 3) | 0xFF000000u;
            }
            else
            {
                palette2 = Mix(palette0, palette1, 1, 1, 2) | 0xFF000000u;
                palette3 = 0;
            }

            uint selectors = (uint)(block[4] | block[5] << 8 | block[6] << 16 | block[7] << 24);
            uint* output = (uint*)rgba;
            for (int pixel = 0; pixel < 16; pixel++)
            {
                uint selector = selectors >> (2 * pixel) & 3;
                uint color = selector == 0 ? palette0 : selector == 1 ? palette1 : selector == 2 ? palette2 : palette3;
                output[pixel] = color;
            }
        }

        /// <summary>Returns the summed squared difference of two blocks' pixels, in all four channels.</summary>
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

        /// <summary>Returns the <see cref="Error"/>, or a partial sum that is at least <paramref name="bound"/>.</summary>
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

        /// <summary>Widens a 5:6:5 color to RGBA32 with an alpha of 0, as a little-endian uint.</summary>
        static uint Expand(int color)
        {
            uint red = (uint)(color >> 11 & 31);
            uint green = (uint)(color >> 5 & 63);
            uint blue = (uint)(color & 31);
            red = red << 3 | red >> 2;
            green = green << 2 | green >> 4;
            blue = blue << 3 | blue >> 2;
            return red | green << 8 | blue << 16;
        }

        /// <summary>Mixes two colors by weight, rounded to the nearest, with an alpha of 0.</summary>
        static uint Mix(uint a, uint b, uint weightA, uint weightB, uint divisor)
        {
            uint result = 0;
            for (int shift = 0; shift < 24; shift += 8)
            {
                uint channel = ((a >> shift & 0xFF) * weightA + (b >> shift & 0xFF) * weightB + divisor / 2) / divisor;
                result |= channel << shift;
            }

            return result;
        }
    }
}
