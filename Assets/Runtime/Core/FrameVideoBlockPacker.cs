using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// An image of 4x4 blocks packed from the stored blocks of one or more frames, which a compressor turns into BC1 or BC7 in one go.
    /// </summary>
    /// <remarks>
    /// Slot k of a chunk is the block at column k % blocksWide and block row k / blocksWide, counting rows in data order,
    /// so a compressor that keeps the data's row order gives back the slots' blocks in slot order.
    /// </remarks>
    public sealed class FrameVideoChunk
    {
        /// <summary>The chunk's RGBA32 pixels, row by row in data order. May be longer than <see cref="width"/> x <see cref="height"/> x 4.</summary>
        public byte[] pixels;

        /// <summary>The chunk's width in pixels.</summary>
        public int width;

        /// <summary>The chunk's height in pixels: whole block rows, up to the last row that holds a block.</summary>
        public int height;

        /// <summary>The number of blocks packed into the chunk, in slots 0 and up.</summary>
        public int blockCount;

        /// <summary>The chunk's place in the bake, from 0.</summary>
        public int index;
    }

    /// <summary>Where one frame's stored blocks went among all the blocks a <see cref="FrameVideoBlockPacker"/> packed.</summary>
    public struct FrameVideoPackedFrame
    {
        /// <summary>The number of blocks packed before this frame's first one, across every chunk.</summary>
        public int firstBlock;

        /// <summary>The number of blocks the frame stores.</summary>
        public int blockCount;
    }

    /// <summary>
    /// Copies the stored blocks of each frame, in frame order, into chunks of a fixed size. A frame's blocks may run on into the next chunk.
    /// BC1 and BC7 compress each 4x4 block on its own, so a block compressed in a chunk comes out as it would in its own frame,
    /// and a few large chunks compress faster than many frames, most of whose blocks are empty.
    /// </summary>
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
        /// Starts a packer of chunks <paramref name="blocksWide"/> x <paramref name="blocksHigh"/> blocks large.
        /// </summary>
        /// <param name="blocksWide">The chunk's width in blocks.</param>
        /// <param name="blocksHigh">The chunk's height in blocks.</param>
        /// <param name="takeBuffer">
        /// Gives a pixel buffer for each new chunk, at least <see cref="bufferSize"/> bytes long, so the caller can reuse the buffers of compressed chunks.
        /// </param>
        public FrameVideoBlockPacker(int blocksWide, int blocksHigh, Func<byte[]> takeBuffer)
        {
            bool hasBlocks = blocksWide > 0 && blocksHigh > 0;
            if (!hasBlocks)
                throw new ArgumentException($"A chunk needs at least one block, but got {blocksWide}x{blocksHigh} blocks.");

            this.blocksWide = blocksWide;
            this.blocksHigh = blocksHigh;
            this.takeBuffer = takeBuffer;
        }

        /// <summary>The size of one block's pixels as <see cref="CopyBlockPixels"/> lays them out: 16 RGBA32 pixels, 4 rows of 4.</summary>
        public const int BlockPixelBytes = BlockPixels * BlockPixels * 4;

        /// <summary>The number of blocks a full chunk holds.</summary>
        public int capacity => blocksWide * blocksHigh;

        /// <summary>The size in bytes of a chunk's pixel buffer.</summary>
        public int bufferSize => capacity * BlockPixels * BlockPixels * 4;

        /// <summary>
        /// Copies the blocks <paramref name="storedBlocks"/> marks, from a frame's RGBA32 pixels, into the chunks.
        /// Hands each chunk that fills to <paramref name="onChunkFull"/>, and returns where the frame's blocks went.
        /// </summary>
        /// <param name="pixels">The frame's pixels, row by row, 4 bytes per pixel.</param>
        /// <param name="width">The frame's width in pixels, a multiple of 4.</param>
        /// <param name="height">The frame's height in pixels, a multiple of 4.</param>
        /// <param name="storedBlocks">One flag per block of the frame, in the frame's block order.</param>
        /// <param name="onChunkFull">Receives each chunk that fills. The packer never touches a chunk again once it's handed over.</param>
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

                // Stored blocks side by side copy as one run, which stays in one row of the frame and one row of the chunk,
                // so each of its 4 pixel rows is one copy.
                int blockX = block % frameBlocksWide;
                int slotX = current.blockCount % blocksWide;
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

        /// <summary>
        /// Hands the chunk that isn't full yet to <paramref name="onChunk"/>, cut to the block rows it uses, when it holds any block.
        /// Call it once after the last frame.
        /// </summary>
        public void Flush(Action<FrameVideoChunk> onChunk)
        {
            if (current == null)
                return;

            int rows = (current.blockCount + blocksWide - 1) / blocksWide;
            current.height = rows * BlockPixels;

            // The last row's unused slots are cleared, so a reused buffer gives the compressor the same input every time.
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

        /// <summary>
        /// Copies the pixels of <paramref name="count"/> blocks of a chunk, from slot <paramref name="firstSlot"/>, into <paramref name="destination"/> at
        /// <paramref name="offset"/>, <see cref="BlockPixelBytes"/> per block in slot order, as a lossy pass such as <see cref="FrameVideoBc1Rdo.Apply"/> reads them.
        /// </summary>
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

        /// <summary>
        /// Copies <paramref name="run"/> blocks side by side, from block (<paramref name="blockX"/>, <paramref name="blockY"/>) of the frame,
        /// into the slots from <paramref name="slot"/> on. The run must fit in the rest of the frame's block row and of the chunk's slot row.
        /// </summary>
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
