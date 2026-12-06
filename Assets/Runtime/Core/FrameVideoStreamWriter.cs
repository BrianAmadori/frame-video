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
    /// Create the writer, call <see cref="WriteFrame(bool[], byte[], int)"/> once per frame in order, then call <see cref="Finish"/>.
    /// When the frame count is known up front, the frames go straight into the stream file, which must be seekable,
    /// because <see cref="Finish"/> goes back to fill in the frame table.
    /// When the frame count is known only at the end, as with a video ffmpeg decodes, the frames go into a separate frame data stream,
    /// and <see cref="Finish"/> writes the header and then copies the frames after it.
    /// The writer leaves every stream open.
    /// </remarks>
    public sealed class FrameVideoStreamWriter
    {
        readonly Stream stream;
        readonly Stream frameData;
        readonly FrameVideoStreamHeader header;
        readonly bool isFrameCountKnown;
        readonly long frameDataBase;
        readonly List<long> frameOffsets = new List<long>();
        readonly List<int> frameSizes = new List<int>();
        readonly List<int> runs = new List<int>();

        /// <summary>
        /// Starts a stream file of <see cref="FrameVideoStreamHeader.frameCount"/> frames on <paramref name="stream"/>.
        /// </summary>
        /// <param name="stream">A writable, seekable stream, positioned at the file's start.</param>
        /// <param name="header">
        /// Every header field but the frame table. The writer fills <see cref="FrameVideoStreamHeader.frameOffsets"/>,
        /// <see cref="FrameVideoStreamHeader.frameSizes"/> and <see cref="FrameVideoStreamHeader.frameDataStart"/>.
        /// </param>
        public FrameVideoStreamWriter(Stream stream, FrameVideoStreamHeader header)
        {
            CheckEmptyBlock(header);

            if (header.frameCount <= 0)
                throw new ArgumentException("A stream needs at least one frame.", nameof(header));

            this.stream = stream;
            this.header = header;
            frameData = stream;
            isFrameCountKnown = true;

            header.version = FrameVideoStreamFormat.Version;
            header.frameOffsets = new long[header.frameCount];
            header.frameSizes = new int[header.frameCount];
            header.frameDataStart = FrameVideoStreamFormat.HeaderSize(header);
            frameDataBase = header.frameDataStart;

            WriteHeader();
        }

        /// <summary>
        /// Starts a stream file on <paramref name="stream"/> whose frame count is known only once every frame is written.
        /// </summary>
        /// <param name="stream">A writable stream, positioned at the file's start. <see cref="Finish"/> writes all of the file.</param>
        /// <param name="frameData">A writable, readable, seekable scratch stream, empty and positioned at its start, which holds the frames until <see cref="Finish"/>.</param>
        /// <param name="header">
        /// Every header field but the frame count and the frame table. The writer fills <see cref="FrameVideoStreamHeader.frameCount"/>,
        /// <see cref="FrameVideoStreamHeader.frameOffsets"/>, <see cref="FrameVideoStreamHeader.frameSizes"/> and <see cref="FrameVideoStreamHeader.frameDataStart"/>.
        /// </param>
        public FrameVideoStreamWriter(Stream stream, Stream frameData, FrameVideoStreamHeader header)
        {
            CheckEmptyBlock(header);

            this.stream = stream;
            this.frameData = frameData;
            this.header = header;
            isFrameCountKnown = false;
            frameDataBase = 0;

            header.version = FrameVideoStreamFormat.Version;
        }

        /// <summary>The number of frames written so far.</summary>
        public int framesWritten => frameOffsets.Count;

        /// <summary>
        /// Writes the next frame: its block map, then its stored blocks.
        /// </summary>
        /// <param name="storedBlocks">One flag per block, true for a stored block.</param>
        /// <param name="storedBlockData">Holds the compressed stored blocks, in block order and back to back, one per true flag.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        public void WriteFrame(bool[] storedBlocks, byte[] storedBlockData, int offset)
        {
            if (storedBlocks.Length != header.blockCount)
                throw new ArgumentException($"A frame has {header.blockCount} blocks, but got {storedBlocks.Length} flags.", nameof(storedBlocks));

            FrameVideoBlockMap.GetRuns(storedBlocks, runs);
            WriteFrame(runs, storedBlockData, offset);
        }

        /// <summary>
        /// Writes the next frame: its block map, then its stored blocks.
        /// </summary>
        /// <param name="blockRuns">The frame's block map as run lengths, as <see cref="FrameVideoBlockMap.GetRuns"/> makes them: empty first.</param>
        /// <param name="storedBlockData">Holds the compressed stored blocks, in block order and back to back, one per stored block.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        public void WriteFrame(List<int> blockRuns, byte[] storedBlockData, int offset)
        {
            int blockCount = header.blockCount;

            bool isTooManyFrames = isFrameCountKnown && framesWritten >= header.frameCount;
            if (isTooManyFrames)
                throw new InvalidOperationException($"The stream was started for {header.frameCount} frames, and all of them are written.");

            long runBlocks = 0;
            int storedCount = 0;
            for (int i = 0; i < blockRuns.Count; i++)
            {
                runBlocks += blockRuns[i];

                // Runs alternate empty and stored, starting with an empty one.
                if (i % 2 == 1)
                    storedCount += blockRuns[i];
            }

            if (runBlocks != blockCount)
                throw new ArgumentException($"A frame has {blockCount} blocks, but its runs add up to {runBlocks}.", nameof(blockRuns));

            int storedBytes = storedCount * header.blockSize;
            if (offset + storedBytes > storedBlockData.Length)
                throw new ArgumentException($"The frame stores {storedCount} blocks, {storedBytes} bytes, past the end of the block data.", nameof(storedBlockData));

            long frameStart = frameData.Position;
            int size = FrameVideoBlockMap.WriteRuns(blockRuns, frameData);
            frameData.Write(storedBlockData, offset, storedBytes);
            size += storedBytes;

            frameOffsets.Add(frameStart - frameDataBase);
            frameSizes.Add(size);
        }

        /// <summary>
        /// Fills in the frame table once every frame is written, and leaves the stream at its end.
        /// </summary>
        public void Finish()
        {
            if (isFrameCountKnown)
            {
                if (framesWritten != header.frameCount)
                    throw new InvalidOperationException($"The stream was started for {header.frameCount} frames, but {framesWritten} were written.");

                long end = stream.Position;

                frameOffsets.CopyTo(header.frameOffsets);
                frameSizes.CopyTo(header.frameSizes);
                stream.Position = 0;
                WriteHeader();

                stream.Position = end;
                stream.Flush();
                return;
            }

            if (framesWritten == 0)
                throw new InvalidOperationException("A stream needs at least one frame, but none were written.");

            header.frameCount = framesWritten;
            header.frameOffsets = frameOffsets.ToArray();
            header.frameSizes = frameSizes.ToArray();
            header.frameDataStart = FrameVideoStreamFormat.HeaderSize(header);
            WriteHeader();

            frameData.Position = 0;
            frameData.CopyTo(stream);
            stream.Flush();
        }

        static void CheckEmptyBlock(FrameVideoStreamHeader header)
        {
            bool hasEmptyBlock = header.emptyBlock != null && header.emptyBlock.Length == header.blockSize;
            if (!hasEmptyBlock)
                throw new ArgumentException($"The header's empty block must hold exactly {header.blockSize} bytes.", nameof(header));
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
