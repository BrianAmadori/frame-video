using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs <paramref name="sourceLength"/> bytes of one frame from <paramref name="source"/> into the first <paramref name="destinationLength"/>
    /// bytes of <paramref name="destination"/> as one LZ4 block, and returns the packed size, or 0 or less when the block doesn't fit.
    /// </summary>
    public delegate int FrameVideoFramePacker(byte[] source, int sourceLength, byte[] destination, int destinationLength);

    /// <summary>
    /// Writes a frame video stream file, one frame at a time. <see cref="FrameVideoStreamFormat"/> describes the layout and reads it.
    /// </summary>
    /// <remarks>
    /// Create the writer, call <see cref="WriteFrame(bool[], byte[], int)"/> once per frame in order, then call <see cref="Finish"/>.
    /// When the frame count is known up front, the frames go straight into the stream file, which must be seekable,
    /// because <see cref="Finish"/> goes back to fill in the frame table.
    /// When the frame count is known only at the end, as with a video ffmpeg decodes, the frames go into a separate frame data stream,
    /// and <see cref="Finish"/> writes the header and then copies the frames after it.
    /// Given a <see cref="FrameVideoFramePacker"/>, the writer packs each frame with it, and stores a frame unpacked when packing doesn't make it smaller.
    /// To pack frames on several threads, split each write into <see cref="PrepareFrame"/>, <see cref="PackFrame"/> and <see cref="CommitFrame"/>:
    /// prepare and commit the frames in order on one thread, and pack them anywhere in between. The file is the same byte for byte.
    /// A frame that would store the same bytes as the frame just before it, as a held drawing does, stores nothing:
    /// its frame table entry points at the earlier frame's bytes.
    /// The writer leaves every stream open.
    /// </remarks>
    public sealed class FrameVideoStreamWriter
    {
        readonly Stream stream;
        readonly Stream frameData;
        readonly FrameVideoStreamHeader header;
        readonly bool isFrameCountKnown;
        readonly long frameDataBase;
        readonly FrameVideoFramePacker packer;
        readonly List<long> frameOffsets = new List<long>();
        readonly List<int> packedFrameSizes = new List<int>();
        readonly List<int> frameSizes = new List<int>();
        readonly List<int> runs = new List<int>();

        /// <summary>Holds the frame <see cref="WriteFrame(List{int}, byte[], int)"/> writes, before and after it is packed.</summary>
        readonly FrameVideoPendingFrame ownFrame = new FrameVideoPendingFrame();

        /// <summary>Holds the bytes the last frame stored in the file, packed or not, to find a frame that repeats it.</summary>
        byte[] previousStored = new byte[0];

        int previousStoredSize = -1;
        int previousFrameSize = -1;

        /// <summary>
        /// Starts a stream file of <see cref="FrameVideoStreamHeader.frameCount"/> frames on <paramref name="stream"/>.
        /// </summary>
        /// <param name="stream">A writable, seekable stream, positioned at the file's start.</param>
        /// <param name="header">
        /// Every header field but the compression and the frame table. The writer fills <see cref="FrameVideoStreamHeader.compression"/>,
        /// <see cref="FrameVideoStreamHeader.frameOffsets"/>, <see cref="FrameVideoStreamHeader.packedFrameSizes"/>,
        /// <see cref="FrameVideoStreamHeader.frameSizes"/> and <see cref="FrameVideoStreamHeader.frameDataStart"/>.
        /// </param>
        /// <param name="packer">Packs each frame. Null stores every frame unpacked.</param>
        public FrameVideoStreamWriter(Stream stream, FrameVideoStreamHeader header, FrameVideoFramePacker packer = null)
        {
            CheckEmptyBlock(header);

            if (header.frameCount <= 0)
                throw new ArgumentException("A stream needs at least one frame.", nameof(header));

            this.stream = stream;
            this.header = header;
            this.packer = packer;
            frameData = stream;
            isFrameCountKnown = true;

            header.version = FrameVideoStreamFormat.VersionFor(header);
            header.compression = CompressionOf(packer);
            header.motionOffsets = new long[header.motionPairCount];
            header.motionPackedSizes = new int[header.motionPairCount];
            header.frameOffsets = new long[header.frameCount];
            header.packedFrameSizes = new int[header.frameCount];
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
        /// Every header field but the compression, the frame count and the frame table. The writer fills <see cref="FrameVideoStreamHeader.compression"/>,
        /// <see cref="FrameVideoStreamHeader.frameCount"/>, <see cref="FrameVideoStreamHeader.frameOffsets"/>, <see cref="FrameVideoStreamHeader.packedFrameSizes"/>,
        /// <see cref="FrameVideoStreamHeader.frameSizes"/> and <see cref="FrameVideoStreamHeader.frameDataStart"/>.
        /// </param>
        /// <param name="packer">Packs each frame. Null stores every frame unpacked.</param>
        public FrameVideoStreamWriter(Stream stream, Stream frameData, FrameVideoStreamHeader header, FrameVideoFramePacker packer = null)
        {
            CheckEmptyBlock(header);

            this.stream = stream;
            this.frameData = frameData;
            this.header = header;
            this.packer = packer;
            isFrameCountKnown = false;
            frameDataBase = 0;

            header.version = FrameVideoStreamFormat.VersionFor(header);
            header.compression = CompressionOf(packer);
        }

        /// <summary>The motion fields <see cref="SetMotionFields"/> gave, in pair order, or null.</summary>
        IReadOnlyList<byte[]> motionFields;

        /// <summary>
        /// Gives the stream's motion fields, as <see cref="FrameVideoMotionField.Build"/> stores them, one per pair in order:
        /// frame k to frame k + 1 for every frame but the last, then, when the header sets <see cref="FrameVideoStreamFormat.MotionFlagLoopPair"/>,
        /// the last frame to frame 0. Call it before <see cref="Finish"/>, which writes them after the frames, when the header sets
        /// <see cref="FrameVideoStreamFormat.MotionFlagHasMotion"/>. It touches nothing <see cref="CommitFrame"/> does, so frames may still be committing.
        /// </summary>
        public void SetMotionFields(IReadOnlyList<byte[]> fields)
        {
            if (!header.hasMotion)
                throw new InvalidOperationException("The stream was started without motion, so it stores no motion fields.");

            motionFields = fields;
        }

        /// <summary>The number of frames written so far.</summary>
        public int framesWritten => frameOffsets.Count;

        /// <summary>The number of frames written so far that repeated the frame before them, and share its bytes in the file.</summary>
        public int heldFramesWritten { get; private set; }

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
        /// Writes the next frame: its block map, then its stored blocks, packed when the writer has a packer and packing makes the frame smaller.
        /// A frame that would store the same bytes as the frame just before it shares that frame's bytes and writes none.
        /// The same as <see cref="PrepareFrame"/>, <see cref="PackFrame"/> and <see cref="CommitFrame"/> in turn.
        /// </summary>
        /// <param name="blockRuns">The frame's block map as run lengths, as <see cref="FrameVideoBlockMap.GetRuns"/> makes them: empty first.</param>
        /// <param name="storedBlockData">Holds the compressed stored blocks, in block order and back to back, one per stored block.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        public void WriteFrame(List<int> blockRuns, byte[] storedBlockData, int offset)
        {
            PrepareFrame(blockRuns, storedBlockData, offset, ownFrame);
            PackFrame(ownFrame);
            CommitFrame(ownFrame);
        }

        /// <summary>
        /// Copies a frame into <paramref name="frame"/> as the stream stores it unpacked: its block map, then its stored blocks.
        /// <paramref name="blockRuns"/> and <paramref name="storedBlockData"/> are free again once this returns.
        /// Prepare frames in order, and commit each with <see cref="CommitFrame"/> in the same order.
        /// </summary>
        /// <param name="blockRuns">The frame's block map as run lengths, as <see cref="FrameVideoBlockMap.GetRuns"/> makes them: empty first.</param>
        /// <param name="storedBlockData">Holds the compressed stored blocks, in block order and back to back, one per stored block.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        /// <param name="frame">Receives the frame, replacing what it held.</param>
        public void PrepareFrame(List<int> blockRuns, byte[] storedBlockData, int offset, FrameVideoPendingFrame frame)
        {
            int blockCount = header.blockCount;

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

            frame.bytes.SetLength(0);
            int size = FrameVideoBlockMap.WriteRuns(blockRuns, frame.bytes);
            frame.bytes.Write(storedBlockData, offset, storedBytes);
            frame.size = size + storedBytes;
            frame.packedSize = 0;
            frame.storedBlocksStart = size;
            frame.storedBlockCount = storedCount;
        }

        /// <summary>
        /// Packs a prepared frame with the writer's packer, when it has one. Touches only <paramref name="frame"/> and the packer,
        /// so frames may pack on several threads at once when the packer allows it, as the bake's LZ4 encoder does.
        /// </summary>
        public void PackFrame(FrameVideoPendingFrame frame)
        {
            frame.packedSize = 0;
            if (packer == null)
                return;

            int size = frame.size;
            if (frame.packed.Length < size)
                frame.packed = new byte[Math.Max(size, frame.packed.Length * 2)];

            // The packer gets one byte less than the frame, so a frame that wouldn't get smaller fails to fit and is stored unpacked.
            frame.packedSize = packer(frame.bytes.GetBuffer(), size, frame.packed, size - 1);
        }

        /// <summary>
        /// Writes the next frame, prepared with <see cref="PrepareFrame"/> and, when the writer has a packer, packed with <see cref="PackFrame"/>:
        /// packed when packing made it smaller, unpacked otherwise. <paramref name="frame"/> is free again once this returns.
        /// </summary>
        public void CommitFrame(FrameVideoPendingFrame frame)
        {
            bool isTooManyFrames = isFrameCountKnown && framesWritten >= header.frameCount;
            if (isTooManyFrames)
                throw new InvalidOperationException($"The stream was started for {header.frameCount} frames, and all of them are written.");

            int size = frame.size;
            int packedSize = frame.packedSize;
            bool isPacked = packedSize > 0 && packedSize < size;
            byte[] stored = isPacked ? frame.packed : frame.bytes.GetBuffer();
            int storedSize = isPacked ? packedSize : size;

            // The frame sizes must match too, so a frame stored unpacked never shares the bytes of a packed frame that look the same.
            bool isHeld = size == previousFrameSize && storedSize == previousStoredSize && BytesEqual(previousStored, stored, storedSize);
            if (isHeld)
            {
                frameOffsets.Add(frameOffsets[framesWritten - 1]);
                packedFrameSizes.Add(storedSize);
                frameSizes.Add(size);
                heldFramesWritten++;
                return;
            }

            long frameStart = frameData.Position;
            frameData.Write(stored, 0, storedSize);

            frameOffsets.Add(frameStart - frameDataBase);
            packedFrameSizes.Add(storedSize);
            frameSizes.Add(size);

            if (previousStored.Length < storedSize)
                previousStored = new byte[Math.Max(storedSize, previousStored.Length * 2)];

            Buffer.BlockCopy(stored, 0, previousStored, 0, storedSize);
            previousStoredSize = storedSize;
            previousFrameSize = size;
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

                frameOffsets.CopyTo(header.frameOffsets);
                packedFrameSizes.CopyTo(header.packedFrameSizes);
                frameSizes.CopyTo(header.frameSizes);

                // The motion fields follow the last frame.
                header.motionDataStart = stream.Position;
                WriteMotionData();

                long end = stream.Position;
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
            header.packedFrameSizes = packedFrameSizes.ToArray();
            header.frameSizes = frameSizes.ToArray();
            header.motionOffsets = new long[header.motionPairCount];
            header.motionPackedSizes = new int[header.motionPairCount];
            header.frameDataStart = FrameVideoStreamFormat.HeaderSize(header);
            header.motionDataStart = header.frameDataStart + frameData.Length;
            PlaceMotionFields();
            WriteHeader();

            frameData.Position = 0;
            frameData.CopyTo(stream);
            WriteMotionBytes();
            stream.Flush();
        }

        /// <summary>Fills the header's motion table from the fields, back to back from the motion data's start, with no bytes for an empty field.</summary>
        void PlaceMotionFields()
        {
            int pairCount = header.motionPairCount;
            if (pairCount == 0)
                return;

            int givenCount = motionFields != null ? motionFields.Count : 0;
            if (givenCount != pairCount)
                throw new InvalidOperationException($"The stream has {pairCount} motion pairs for its {header.frameCount} frames, but {givenCount} fields were given.");

            int fieldSize = header.motionFieldSize;
            long offset = 0;
            for (int i = 0; i < pairCount; i++)
            {
                int size = motionFields[i].Length;
                if (size > fieldSize)
                    throw new InvalidOperationException($"Motion pair {i}'s field takes {size} bytes, more than its {fieldSize} bytes unpacked.");

                header.motionOffsets[i] = size > 0 ? offset : 0;
                header.motionPackedSizes[i] = size;
                offset += size;
            }
        }

        void WriteMotionBytes()
        {
            for (int i = 0; i < header.motionPairCount; i++)
            {
                stream.Write(motionFields[i], 0, motionFields[i].Length);
            }
        }

        void WriteMotionData()
        {
            PlaceMotionFields();
            WriteMotionBytes();
        }

        static bool BytesEqual(byte[] a, byte[] b, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (a[i] != b[i])
                    return false;
            }

            return true;
        }

        static int CompressionOf(FrameVideoFramePacker packer)
        {
            return packer == null ? FrameVideoStreamFormat.CompressionNone : FrameVideoStreamFormat.CompressionLz4;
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

    /// <summary>
    /// One frame on its way into a stream file, between <see cref="FrameVideoStreamWriter.PrepareFrame"/> and <see cref="FrameVideoStreamWriter.CommitFrame"/>:
    /// its bytes as the stream stores them unpacked, and its packed bytes. Reuse one for frame after frame, so its buffers stop growing.
    /// </summary>
    public sealed class FrameVideoPendingFrame
    {
        /// <summary>The frame unpacked: its block map, then its stored blocks.</summary>
        internal readonly MemoryStream bytes = new MemoryStream();

        /// <summary>The frame's unpacked size.</summary>
        internal int size;

        /// <summary>Holds the packed frame once packed.</summary>
        internal byte[] packed = new byte[0];

        /// <summary>The packed size, or 0 or less when the frame wasn't packed or didn't fit.</summary>
        internal int packedSize;

        /// <summary>
        /// The frame unpacked, from index 0 to <see cref="unpackedSize"/>: its block map, then its stored blocks from <see cref="storedBlocksStart"/>.
        /// A pass may change the stored blocks in place between <see cref="FrameVideoStreamWriter.PrepareFrame"/> and <see cref="FrameVideoStreamWriter.PackFrame"/>.
        /// </summary>
        public byte[] unpacked => bytes.GetBuffer();

        /// <summary>The frame's unpacked size, its block map and stored blocks together.</summary>
        public int unpackedSize => size;

        /// <summary>Where the frame's stored blocks start in <see cref="unpacked"/>.</summary>
        public int storedBlocksStart { get; internal set; }

        /// <summary>The number of blocks the frame stores.</summary>
        public int storedBlockCount { get; internal set; }
    }
}
