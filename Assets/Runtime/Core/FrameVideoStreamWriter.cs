using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Writes a frame video stream file, one frame at a time. <see cref="FrameVideoStreamFormat"/> describes the layout and reads it.
    /// </summary>
    /// <remarks>
    /// Create the writer, call <see cref="WriteFrame"/> once per frame in order, then call <see cref="Finish"/>.
    /// The stream must be seekable, because <see cref="Finish"/> goes back to fill in the frame table.
    /// The writer leaves the stream open.
    /// </remarks>
    public sealed class FrameVideoStreamWriter
    {
        readonly Stream stream;
        readonly FrameVideoStreamHeader header;
        int framesWritten;

        /// <summary>
        /// Starts a stream file on <paramref name="stream"/>.
        /// </summary>
        /// <param name="stream">A writable, seekable stream, positioned at the file's start.</param>
        /// <param name="header">
        /// Every header field but the frame table. The writer fills <see cref="FrameVideoStreamHeader.frameOffsets"/>,
        /// <see cref="FrameVideoStreamHeader.frameSizes"/> and <see cref="FrameVideoStreamHeader.frameDataStart"/>.
        /// </param>
        public FrameVideoStreamWriter(Stream stream, FrameVideoStreamHeader header)
        {
            bool hasEmptyBlock = header.emptyBlock != null && header.emptyBlock.Length == header.blockSize;
            if (!hasEmptyBlock)
                throw new ArgumentException($"The header's empty block must hold exactly {header.blockSize} bytes.", nameof(header));

            if (header.frameCount <= 0)
                throw new ArgumentException("A stream needs at least one frame.", nameof(header));

            this.stream = stream;
            this.header = header;

            header.version = FrameVideoStreamFormat.Version;
            header.frameOffsets = new long[header.frameCount];
            header.frameSizes = new int[header.frameCount];
            header.frameDataStart = FrameVideoStreamFormat.HeaderSize(header);

            WriteHeader();
        }

        /// <summary>
        /// Writes the next frame: its block map, then the blocks <paramref name="storedBlocks"/> marks as stored.
        /// </summary>
        /// <param name="storedBlocks">One flag per block, true for a block to store.</param>
        /// <param name="compressedFrame">The full compressed frame, every block in order, as Unity's raw texture data holds it.</param>
        public void WriteFrame(IReadOnlyList<bool> storedBlocks, byte[] compressedFrame)
        {
            int blockCount = header.blockCount;
            int blockSize = header.blockSize;

            if (framesWritten >= header.frameCount)
                throw new InvalidOperationException($"The stream was started for {header.frameCount} frames, and all of them are written.");

            if (storedBlocks.Count != blockCount)
                throw new ArgumentException($"A frame has {blockCount} blocks, but got {storedBlocks.Count} flags.", nameof(storedBlocks));

            if (compressedFrame.Length < blockCount * blockSize)
                throw new ArgumentException($"A compressed frame needs {blockCount * blockSize} bytes, but got {compressedFrame.Length}.", nameof(compressedFrame));

            long frameStart = stream.Position;
            int size = FrameVideoBlockMap.Write(storedBlocks, stream);

            for (int i = 0; i < blockCount; i++)
            {
                if (!storedBlocks[i])
                    continue;

                stream.Write(compressedFrame, i * blockSize, blockSize);
                size += blockSize;
            }

            header.frameOffsets[framesWritten] = frameStart - header.frameDataStart;
            header.frameSizes[framesWritten] = size;
            framesWritten++;
        }

        /// <summary>
        /// Fills in the frame table once every frame is written, and leaves the stream at its end.
        /// </summary>
        public void Finish()
        {
            if (framesWritten != header.frameCount)
                throw new InvalidOperationException($"The stream was started for {header.frameCount} frames, but {framesWritten} were written.");

            long end = stream.Position;

            stream.Position = 0;
            WriteHeader();

            stream.Position = end;
            stream.Flush();
        }

        void WriteHeader()
        {
            using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                FrameVideoStreamFormat.WriteHeader(writer, header);
            }
        }
    }
}
