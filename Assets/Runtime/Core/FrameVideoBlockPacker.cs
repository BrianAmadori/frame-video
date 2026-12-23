using System;

namespace Brian.FrameVideo
{
    /// <summary>An image with the stored blocks of one or more frames, so they compress in one go.</summary>
    /// <remarks>
    /// Each block has a slot. Slot k is at column k % blocksWide of block row k / blocksWide, with the rows in data order.
    /// A compressor that keeps that row order returns the blocks in slot order.
    /// </remarks>
    public sealed class FrameVideoChunk
    {
        /// <summary>The chunk's RGBA32 pixels, in data order. May be longer than <see cref="width"/> x <see cref="height"/> x 4.</summary>
        public byte[] pixels;

        /// <summary>The chunk's width in pixels.</summary>
        public int width;

        /// <summary>The chunk's height in pixels, up to the last block row in use.</summary>
        public int height;

        /// <summary>How many blocks the chunk holds, in the slots from 0 up.</summary>
        public int blockCount;

        /// <summary>The chunk's place in the bake, from 0.</summary>
        public int index;
    }

    /// <summary>Where a frame's stored blocks are, among all the blocks that the <see cref="FrameVideoBlockPacker"/> copied.</summary>
    public struct FrameVideoPackedFrame
    {
        /// <summary>How many blocks come before the frame's first one, in all the chunks.</summary>
        public int firstBlock;

        /// <summary>How many stored blocks the frame has.</summary>
        public int blockCount;
    }

    /// <summary>Copies the stored blocks of each frame, in frame order, into chunks of a fixed size.</summary>
    /// <remarks>
    /// A frame's blocks may continue in the next chunk. A block compresses the same in a chunk as in its frame,
    /// because BC1 and BC7 compress each block on its own. A few large chunks also compress faster than many mostly empty frames.
    /// </remarks>
    public sealed class FrameVideoBlockPacker
    {
        const int BlockPixels = FrameVideoBlockMap.BlockPixels;

        readonly int blocksWide;
        readonly int blocksHigh;
        readonly Func<byte[]> takeBuffer;

        FrameVideoChunk current;
        int chunkCount;
        int packedCount;

        /// <summary>
        /// Creates a packer that fills chunks of <paramref name="blocksWide"/> x <paramref name="blocksHigh"/> blocks.
        /// </summary>
        /// <param name="blocksWide">The chunk's width in blocks.</param>
        /// <param name="blocksHigh">The chunk's height in blocks.</param>
        /// <param name="takeBuffer">Returns a buffer of <see cref="bufferSize"/> bytes or more for each new chunk, such as one of a compressed chunk.</param>
        public FrameVideoBlockPacker(int blocksWide, int blocksHigh, Func<byte[]> takeBuffer)
        {
            bool hasBlocks = blocksWide > 0 && blocksHigh > 0;
            if (!hasBlocks)
                throw new ArgumentException($"A chunk needs at least one block, but got {blocksWide}x{blocksHigh} blocks.");

            this.blocksWide = blocksWide;
            this.blocksHigh = blocksHigh;
            this.takeBuffer = takeBuffer;
        }

        /// <summary>The bytes of a block's 16 RGBA32 pixels, stored as 4 rows of 4.</summary>
        public const int BlockPixelBytes = BlockPixels * BlockPixels * 4;

        /// <summary>How many blocks a full chunk holds.</summary>
        public int capacity => blocksWide * blocksHigh;

        /// <summary>The size of a chunk's pixel buffer, in bytes.</summary>
        public int bufferSize => capacity * BlockPixels * BlockPixels * 4;

        /// <summary>Copies a frame's stored blocks into the chunks. Returns where they went.</summary>
        /// <param name="pixels">The frame's RGBA32 pixels, row by row in data order.</param>
        /// <param name="width">The frame's width in pixels, a multiple of 4.</param>
        /// <param name="height">The frame's height in pixels, a multiple of 4.</param>
        /// <param name="storedBlocks">One flag per block, true for a stored block, in the frame's block order.</param>
        /// <param name="onChunkFull">Receives each full chunk. The packer doesn't touch that chunk again.</param>
        public FrameVideoPackedFrame AddFrame(byte[] pixels, int width, int height, bool[] storedBlocks, Action<FrameVideoChunk> onChunkFull)
        {
            int frameBlocksWide = width / BlockPixels;
            int blockCount = storedBlocks.Length;
            FrameVideoPackedFrame packed = new FrameVideoPackedFrame { firstBlock = packedCount };

            if (blockCount != FrameVideoBlockMap.BlockCount(width, height))
                throw new ArgumentException($"A {width}x{height} frame has {FrameVideoBlockMap.BlockCount(width, height)} blocks, but got {blockCount} flags.", nameof(storedBlocks));

            int block = 0;
            while (block < blockCount)
            {
                if (!storedBlocks[block])
                {
                    block++;
                    continue;
                }

                if (current == null)
                    StartChunk();

                // Copy side-by-side blocks as one run, with one copy per pixel row.
                int blockX = block % frameBlocksWide;
                int slotX = current.blockCount % blocksWide;
                // The run can't go past its row in the frame or the chunk.
                int longestRun = Math.Min(frameBlocksWide - blockX, blocksWide - slotX);
                int run = 1;
                while (run < longestRun && storedBlocks[block + run])
                {
                    run++;
                }

                CopyRun(pixels, width, blockX, block / frameBlocksWide, current.blockCount, run);
                current.blockCount += run;
                packed.blockCount += run;
                packedCount += run;
                block += run;

                if (current.blockCount == capacity)
                {
                    onChunkFull(current);
                    current = null;
                }
            }

            return packed;
        }

        /// <summary>Passes the chunk that isn't full yet to <paramref name="onChunk"/>. Call it once, after the last frame.</summary>
        /// <remarks>Cuts the chunk to the block rows that it uses. Doesn't call <paramref name="onChunk"/> when every chunk was full.</remarks>
        public void Flush(Action<FrameVideoChunk> onChunk)
        {
            if (current == null)
                return;

            int rows = (current.blockCount + blocksWide - 1) / blocksWide;
            current.height = rows * BlockPixels;

            // Clear the unused slots, because a reused buffer still has old pixels.
            int usedSlots = current.blockCount % blocksWide;
            if (usedSlots > 0)
            {
                int rowBytes = current.width * 4;
                int lastRowStart = (rows - 1) * BlockPixels * rowBytes;
                int usedBytes = usedSlots * BlockPixels * 4;

                for (int row = 0; row < BlockPixels; row++)
                {
                    Array.Clear(current.pixels, lastRowStart + row * rowBytes + usedBytes, rowBytes - usedBytes);
                }
            }

            onChunk(current);
            current = null;
        }

        /// <summary>Copies the pixels of <paramref name="count"/> blocks of a chunk into <paramref name="destination"/>, in slot order.</summary>
        /// <remarks>
        /// Reads from slot <paramref name="firstSlot"/> on, and writes <see cref="BlockPixelBytes"/> per block from <paramref name="offset"/> on.
        /// <see cref="FrameVideoBc1Rdo.Apply"/> needs this layout.
        /// </remarks>
        public static unsafe void CopyBlockPixels(FrameVideoChunk chunk, int firstSlot, int count, byte[] destination, int offset)
        {
            int blocksWide = chunk.width / BlockPixels;
            int rowBytes = chunk.width * 4;
            int blockRowBytes = BlockPixels * 4;

            if (offset + count * BlockPixelBytes > destination.Length)
                throw new ArgumentException($"{count} blocks' pixels need {count * BlockPixelBytes} bytes from {offset}, but only {destination.Length - offset} are there.", nameof(destination));

            int lastStart = ((firstSlot + count - 1) / blocksWide * BlockPixels + BlockPixels - 1) * rowBytes + ((firstSlot + count - 1) % blocksWide + 1) * blockRowBytes;
            if (count > 0 && lastStart > chunk.pixels.Length)
                throw new ArgumentException($"Slots {firstSlot} to {firstSlot + count - 1} reach past the chunk's pixels.", nameof(count));

            // Copy with 8-byte moves, because a Buffer.BlockCopy call per row costs more.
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

        void StartChunk()
        {
            byte[] buffer = takeBuffer();
            if (buffer.Length < bufferSize)
                throw new ArgumentException($"A chunk buffer needs {bufferSize} bytes, but got {buffer.Length}.");

            current = new FrameVideoChunk
            {
                pixels = buffer,
                width = blocksWide * BlockPixels,
                height = blocksHigh * BlockPixels,
                index = chunkCount,
            };

            chunkCount++;
        }

        /// <summary>Copies <paramref name="run"/> blocks that sit side by side from the frame into the chunk.</summary>
        /// <remarks>
        /// The run goes from block (<paramref name="blockX"/>, <paramref name="blockY"/>) of the frame to the slots from <paramref name="slot"/> on.
        /// It must fit in the rest of the frame's block row and of the chunk's slot row.
        /// </remarks>
        void CopyRun(byte[] pixels, int frameWidth, int blockX, int blockY, int slot, int run)
        {
            int slotX = slot % blocksWide;
            int slotY = slot / blocksWide;
            int chunkRowBytes = current.width * 4;
            int frameRowBytes = frameWidth * 4;
            const int BlockRowBytes = BlockPixels * 4;
            int runBytes = run * BlockRowBytes;

            for (int row = 0; row < BlockPixels; row++)
            {
                int source = (blockY * BlockPixels + row) * frameRowBytes + blockX * BlockRowBytes;
                int target = (slotY * BlockPixels + row) * chunkRowBytes + slotX * BlockRowBytes;
                Buffer.BlockCopy(pixels, source, current.pixels, target, runBytes);
            }
        }
    }
}
