using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A rate-distortion pass over one frame's BC1 blocks, after the encoder and before the lossless pass. Each stored block may take the 8 bytes
    /// of one of the <see cref="Window"/> stored blocks before it in the frame, in stream order, when that costs less in
    /// <c>error + lambda * estimated packed bytes</c>. A block that repeats an earlier block's bytes packs to almost nothing, so a higher lambda
    /// trades picture for size.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The error is the summed squared difference of the 16 pixels' red, green and blue between a block's decoded bytes and the pixels
    /// the encoder was given, and of their alpha when the video has alpha. Then a block in BC1's 3-color mode whose pixels decode transparent
    /// never stands in for an opaque one, nor the other way round. An opaque video's alpha doesn't count, so a block whose selector 3 decodes
    /// transparent black is weighed as the black its texture shows, and alpha never makes the pass swap a block.
    /// </para>
    /// <para>
    /// The packed-bytes estimate follows LZ4: a block's own bytes are 8 literal bytes, a copy of an earlier block is one match, about 2 bytes,
    /// and a copy of the block just before is about half a byte, since it usually extends a match already running.
    /// The costs are counted in half bytes, so they stay whole numbers: 16, 4 and 1.
    /// </para>
    /// <para>
    /// Lambda 0 returns before touching anything. The cost alone wouldn't keep the bytes: the encoder's own block is not always the closest
    /// in squared error, and an earlier block sometimes decodes closer, which the cost would pick even at lambda 0.
    /// </para>
    /// <para>
    /// The code is plain pointer code with no managed objects, so Burst compiles it. Each frame is its own pass, so frames run on any thread.
    /// </para>
    /// </remarks>
    public static unsafe class FrameVideoBc1Rdo
    {
        /// <summary>How many stored blocks before a block it may copy.</summary>
        public const int Window = 64;

        /// <summary>The size of a BC1 block.</summary>
        public const int BlockBytes = 8;

        /// <summary>The size of one block's pixels as <see cref="Apply"/> reads them: 16 RGBA32 pixels, 4 rows of 4.</summary>
        public const int BlockPixelBytes = 64;

        /// <summary>
        /// The scratch <see cref="Apply"/> needs: the decoded pixels of the blocks in the window and of the block being chosen,
        /// and an opaque video's target pixels with their alpha set to 255.
        /// </summary>
        public const int ScratchBytes = (Ring + 1) * BlockPixelBytes;

        /// <summary>The block's own bytes, in half bytes: 8 literal bytes.</summary>
        public const int OwnHalfBytes = 16;

        /// <summary>A copy of a block further back than the one just before, in half bytes: one LZ4 match, about 2 bytes.</summary>
        public const int CopyHalfBytes = 4;

        /// <summary>A copy of the block just before, in half bytes: about half a byte, as it usually extends the match before it.</summary>
        public const int RunHalfBytes = 1;

        /// <summary>The ring of decoded blocks: a power of two above <see cref="Window"/>, so the window and the current block never share a slot.</summary>
        const int Ring = 128;

        /// <summary>
        /// Rewrites <paramref name="blocks"/> in place: each block keeps its own bytes or takes those an earlier block holds by then, whichever costs least.
        /// A tie keeps the block's own bytes. Returns how many blocks changed their bytes.
        /// </summary>
        /// <param name="blocks">The frame's stored BC1 blocks, back to back, in stream order.</param>
        /// <param name="pixels">The pixels the encoder compressed each block from, <see cref="BlockPixelBytes"/> per block, in the same order.</param>
        /// <param name="blockCount">The number of stored blocks.</param>
        /// <param name="lambda">How many units of squared error one byte saved is worth. 0 or less leaves every block as it is.</param>
        /// <param name="hasAlpha">1 when the video has alpha, so alpha counts in the error. 0 for an opaque video, where it doesn't.</param>
        /// <param name="scratch"><see cref="ScratchBytes"/> bytes of scratch.</param>
        public static int Apply(byte* blocks, byte* pixels, int blockCount, int lambda, int hasAlpha, byte* scratch)
        {
            if (lambda <= 0)
                return 0;

            // An opaque video compares every pixel at alpha 255, decoded and target alike, so alpha adds nothing to the error.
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

                    // The copy wins only when 2 x error + floor < best, so the error may stop counting once it reaches that bound.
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

        /// <summary>
        /// Decodes one BC1 block into 16 RGBA32 pixels, 4 rows of 4. Colors 0 and 1 widen from 5:6:5 by repeating their top bits.
        /// When color 0 is above color 1 as a 16-bit number, colors 2 and 3 lie a third and two thirds of the way to color 1, rounded, and every pixel is opaque.
        /// Otherwise color 2 is halfway, rounded, and color 3 is transparent black.
        /// </summary>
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

        /// <summary>
        /// Copies the pixels of <paramref name="count"/> blocks of a chunk, from slot <paramref name="firstSlot"/>, into <paramref name="destination"/> at
        /// <paramref name="offset"/>, <see cref="BlockPixelBytes"/> per block in slot order, as <see cref="Apply"/> reads them.
        /// </summary>
        public static void CopyBlockPixels(FrameVideoChunk chunk, int firstSlot, int count, byte[] destination, int offset)
        {
            const int BlockPixels = FrameVideoBlockMap.BlockPixels;
            int blocksWide = chunk.width / BlockPixels;
            int rowBytes = chunk.width * 4;
            int blockRowBytes = BlockPixels * 4;

            if (offset + count * BlockPixelBytes > destination.Length)
                throw new ArgumentException($"{count} blocks' pixels need {count * BlockPixelBytes} bytes from {offset}, but only {destination.Length - offset} are there.", nameof(destination));

            int lastStart = ((firstSlot + count - 1) / blocksWide * BlockPixels + BlockPixels - 1) * rowBytes + ((firstSlot + count - 1) % blocksWide + 1) * blockRowBytes;
            if (count > 0 && lastStart > chunk.pixels.Length)
                throw new ArgumentException($"Slots {firstSlot} to {firstSlot + count - 1} reach past the chunk's pixels.", nameof(count));

            // Each block row of 16 bytes moves as two 8-byte copies: a block call per row would cost more than the copy.
            fixed (byte* source = chunk.pixels)
            fixed (byte* target = destination)
            {
                for (int i = 0; i < count; i++)
                {
                    int slot = firstSlot + i;
                    byte* from = source + (slot / blocksWide) * BlockPixels * rowBytes + (slot % blocksWide) * blockRowBytes;
                    byte* to = target + offset + i * BlockPixelBytes;
                    for (int row = 0; row < BlockPixels; row++)
                    {
                        *(ulong*)(to + row * blockRowBytes) = *(ulong*)(from + row * rowBytes);
                        *(ulong*)(to + row * blockRowBytes + 8) = *(ulong*)(from + row * rowBytes + 8);
                    }
                }
            }
        }

        /// <summary>Widens a 5:6:5 color to RGBA32 as a little-endian uint, alpha 0.</summary>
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

        /// <summary>Mixes two colors' red, green and blue as (a * weightA + b * weightB) / divisor, rounded to the nearest. Alpha comes out 0.</summary>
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
