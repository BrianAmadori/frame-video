using System;
using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>Cuts the blocks of a <see cref="FrameVideoBlockPacker"/>'s chunks back into frames, in frame order.</summary>
    /// <remarks>
    /// Add the frames in the order that the packer got them, and the blocks of each chunk in chunk order.
    /// A frame is ready once the blocks of all its chunks are added.
    /// </remarks>
    public sealed class FrameVideoBlockSlicer
    {
        readonly int blockSize;
        readonly Queue<PendingFrame> pendingFrames = new Queue<PendingFrame>();

        byte[] blocks = new byte[0];
        int start;
        int end;

        struct PendingFrame
        {
            public List<int> blockRuns;
            public int blockCount;
        }

        /// <summary>
        /// Creates a slicer for blocks of <paramref name="blockSize"/> bytes: 8 for BC1, 16 for BC7,
        /// <see cref="FrameVideoBlockPacker.BlockPixelBytes"/> for raw pixels.
        /// </summary>
        public FrameVideoBlockSlicer(int blockSize)
        {
            this.blockSize = blockSize;
        }

        /// <summary>How many added frames weren't taken yet.</summary>
        public int pendingFrameCount => pendingFrames.Count;

        /// <summary>Adds the next frame: the runs of its block map, and how many stored blocks it has.</summary>
        /// <remarks>
        /// The slicer keeps the list of runs until the frame is taken, so don't change it before then.
        /// A waiting frame keeps only its runs, because a mostly empty frame has few of them.
        /// </remarks>
        public void AddFrame(List<int> blockRuns, int blockCount)
        {
            pendingFrames.Enqueue(new PendingFrame { blockRuns = blockRuns, blockCount = blockCount });
        }

        /// <summary>
        /// Adds the next chunk's blocks, in slot order: <paramref name="blockCount"/> blocks of <paramref name="compressed"/>,
        /// from <paramref name="offset"/> on.
        /// </summary>
        public void AddCompressedChunk(byte[] compressed, int offset, int blockCount)
        {
            int byteCount = blockCount * blockSize;
            if (offset + byteCount > compressed.Length)
                throw new ArgumentException($"A chunk of {blockCount} blocks needs {byteCount} bytes from {offset}, but only {compressed.Length - offset} are there.", nameof(compressed));

            // Reuse the room of the taken frames before growing the buffer.
            if (start > 0)
            {
                Buffer.BlockCopy(blocks, start, blocks, 0, end - start);
                end -= start;
                start = 0;
            }

            if (end + byteCount > blocks.Length)
                Array.Resize(ref blocks, Math.Max(end + byteCount, blocks.Length * 2));

            Buffer.BlockCopy(compressed, offset, blocks, end, byteCount);
            end += byteCount;
        }

        /// <summary>Takes the next frame if all its blocks were added. Returns false otherwise.</summary>
        /// <param name="blockRuns">The list of runs that the frame was added with.</param>
        /// <param name="blockData">The buffer that holds the frame's blocks, back to back. Valid until the next <see cref="AddCompressedChunk"/>.</param>
        /// <param name="offset">Where the frame's first block starts in <paramref name="blockData"/>.</param>
        public bool TryTakeFrame(out List<int> blockRuns, out byte[] blockData, out int offset)
        {
            blockRuns = null;
            blockData = blocks;
            offset = start;

            if (pendingFrames.Count == 0)
                return false;

            PendingFrame next = pendingFrames.Peek();
            int byteCount = next.blockCount * blockSize;
            if (end - start < byteCount)
                return false;

            pendingFrames.Dequeue();
            blockRuns = next.blockRuns;
            start += byteCount;
            return true;
        }
    }
}
