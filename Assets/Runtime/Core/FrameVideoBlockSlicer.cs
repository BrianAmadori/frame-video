using System;
using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Cuts the compressed chunks a <see cref="FrameVideoBlockPacker"/>'s chunks became back into frames, in frame order.
    /// Add each frame's block flags as the packer packs it, and each compressed chunk in chunk order.
    /// A frame is ready once every chunk its blocks went into has come back.
    /// </summary>
    public sealed class FrameVideoBlockSlicer
    {
        readonly int blockSize;
        readonly Queue<PendingFrame> pendingFrames = new Queue<PendingFrame>();

        byte[] blocks = new byte[0];
        int start;
        int end;

        struct PendingFrame
        {
            public bool[] storedBlocks;
            public int blockCount;
        }

        /// <summary>Starts a slicer of compressed blocks <paramref name="blockSize"/> bytes long: 8 for BC1, 16 for BC7.</summary>
        public FrameVideoBlockSlicer(int blockSize)
        {
            this.blockSize = blockSize;
        }

        /// <summary>The number of frames added and not taken yet.</summary>
        public int pendingFrameCount => pendingFrames.Count;

        /// <summary>
        /// Adds the next frame: its block flags, which the slicer keeps until the frame is taken, and how many of its blocks are stored.
        /// </summary>
        public void AddFrame(bool[] storedBlocks, int blockCount)
        {
            pendingFrames.Enqueue(new PendingFrame { storedBlocks = storedBlocks, blockCount = blockCount });
        }

        /// <summary>
        /// Adds the next chunk's compressed blocks: the first <paramref name="blockCount"/> blocks of <paramref name="compressed"/>,
        /// starting at <paramref name="offset"/>, in slot order.
        /// </summary>
        public void AddCompressedChunk(byte[] compressed, int offset, int blockCount)
        {
            int byteCount = blockCount * blockSize;
            if (offset + byteCount > compressed.Length)
                throw new ArgumentException($"A chunk of {blockCount} blocks needs {byteCount} bytes from {offset}, but only {compressed.Length - offset} are there.", nameof(compressed));

            // Taken frames leave room at the start, which moves back before the buffer grows.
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

        /// <summary>
        /// Takes the next frame when all its blocks have come back. Returns false when it hasn't, or when no frame is pending.
        /// </summary>
        /// <param name="storedBlocks">The frame's block flags, as added.</param>
        /// <param name="blockData">Holds the frame's compressed stored blocks, back to back, until the next <see cref="AddCompressedChunk"/>.</param>
        /// <param name="offset">Where the frame's first block starts in <paramref name="blockData"/>.</param>
        public bool TryTakeFrame(out bool[] storedBlocks, out byte[] blockData, out int offset)
        {
            storedBlocks = null;
            blockData = blocks;
            offset = start;

            if (pendingFrames.Count == 0)
                return false;

            PendingFrame next = pendingFrames.Peek();
            int byteCount = next.blockCount * blockSize;
            if (end - start < byteCount)
                return false;

            pendingFrames.Dequeue();
            storedBlocks = next.storedBlocks;
            start += byteCount;
            return true;
        }
    }
}
