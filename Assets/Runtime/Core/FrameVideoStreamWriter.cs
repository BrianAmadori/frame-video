using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>Packs a frame into one LZ4 block. Returns the packed size, or 0 or less when the block doesn't fit.</summary>
    /// <remarks>
    /// The frame is the first <paramref name="sourceLength"/> bytes of <paramref name="source"/>.
    /// Must write only the first <paramref name="destinationLength"/> bytes of <paramref name="destination"/>.
    /// </remarks>
    public delegate int FrameVideoFramePacker(byte[] source, int sourceLength, byte[] destination, int destinationLength);

    /// <summary>Writes a stream file, one frame at a time, in the layout of <see cref="FrameVideoStreamFormat"/>.</summary>
    /// <remarks>
    /// Call <see cref="WriteFrame(bool[], byte[], int)"/> once per frame in order, then <see cref="Finish"/>. The writer leaves every stream open.
    /// When the frame count is known up front, the frames go straight into the stream file.
    /// The file must be seekable, because <see cref="Finish"/> goes back to fill in the frame table.
    /// When it's only known at the end (like when ffmpeg decodes a video), they wait in a separate frame data stream until <see cref="Finish"/>.
    /// A frame is stored unpacked when packing doesn't make it smaller. A held frame shares the bytes of the frame before it.
    /// To pack frames on several threads, split each write into <see cref="PrepareFrame"/>, <see cref="PackFrame"/> and <see cref="CommitFrame"/>.
    /// Prepare and commit the frames in order on one thread, and pack them on any thread in between. The file is the same byte for byte.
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

        /// <summary>Holds the frame that <see cref="WriteFrame(List{int}, byte[], int)"/> writes, before and after it is packed.</summary>
        readonly FrameVideoPendingFrame ownFrame = new FrameVideoPendingFrame();

        /// <summary>The bytes of the last stored frame, packed or not, to find held frames.</summary>
        byte[] previousStored = new byte[0];

        int previousStoredSize = -1;
        int previousFrameSize = -1;

        /// <summary>Starts a stream file of <see cref="FrameVideoStreamHeader.frameCount"/> frames on <paramref name="stream"/>.</summary>
        /// <param name="stream">A writable, seekable stream, positioned at the file's start.</param>
        /// <param name="header">
        /// Every field except the version, the compression, the frame and motion tables, and the data offsets, which the writer sets.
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

        /// <summary>Starts a stream file whose frame count is only known at the end.</summary>
        /// <param name="stream">A writable stream, positioned at the file's start. <see cref="Finish"/> writes the whole file to it.</param>
        /// <param name="frameData">An empty, writable, readable and seekable stream that holds the frames until <see cref="Finish"/>.</param>
        /// <param name="header">
        /// Every field except the version, the compression, the frame count, the frame and motion tables, and the data offsets, which the writer sets.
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

        /// <summary>The motion fields in pair order, or null before <see cref="SetMotionFields"/>.</summary>
        IReadOnlyList<byte[]> motionFields;

        /// <summary>Sets the motion fields, one per motion pair in order, as <see cref="FrameVideoMotionField.Build"/> stores them.</summary>
        /// <remarks>
        /// The header must have <see cref="FrameVideoStreamFormat.MotionFlagHasMotion"/>.
        /// Call this and set <see cref="FrameVideoStreamHeader.motionSourceFrameCount"/> before <see cref="Finish"/>.
        /// Frames can still be committing on another thread, because <see cref="CommitFrame"/> doesn't use the motion fields.
        /// </remarks>
        public void SetMotionFields(IReadOnlyList<byte[]> fields)
        {
            if (!header.hasMotion)
                throw new InvalidOperationException("The stream was started without motion, so it stores no motion fields.");

            motionFields = fields;
        }

        /// <summary>The number of frames written so far.</summary>
        public int framesWritten => frameOffsets.Count;

        /// <summary>The number of held frames written so far.</summary>
        public int heldFramesWritten { get; private set; }

        /// <summary>Writes the next frame: its block map, then its stored blocks.</summary>
        /// <param name="storedBlocks">One flag per block, true for a stored block.</param>
        /// <param name="storedBlockData">The compressed stored blocks, back to back in block order.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        public void WriteFrame(bool[] storedBlocks, byte[] storedBlockData, int offset)
        {
            if (storedBlocks.Length != header.blockCount)
                throw new ArgumentException($"A frame has {header.blockCount} blocks, but got {storedBlocks.Length} flags.", nameof(storedBlocks));

            FrameVideoBlockMap.GetRuns(storedBlocks, runs);
            WriteFrame(runs, storedBlockData, offset);
        }

        /// <summary>
        /// Writes the next frame, like <see cref="PrepareFrame"/>, <see cref="PackFrame"/> and <see cref="CommitFrame"/> in turn.
        /// </summary>
        /// <param name="blockRuns">The run lengths from <see cref="FrameVideoBlockMap.GetRuns"/>, starting with an empty run.</param>
        /// <param name="storedBlockData">The compressed stored blocks, back to back in block order.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        public void WriteFrame(List<int> blockRuns, byte[] storedBlockData, int offset)
        {
            PrepareFrame(blockRuns, storedBlockData, offset, ownFrame);
            PackFrame(ownFrame);
            CommitFrame(ownFrame);
        }

        /// <summary>Copies a frame into <paramref name="frame"/>, unpacked: its block map, then its stored blocks.</summary>
        /// <remarks>
        /// Commit the frames in the order they were prepared.
        /// The caller can reuse <paramref name="blockRuns"/> and <paramref name="storedBlockData"/> once this returns.
        /// </remarks>
        /// <param name="blockRuns">The run lengths from <see cref="FrameVideoBlockMap.GetRuns"/>, starting with an empty run.</param>
        /// <param name="storedBlockData">The compressed stored blocks, back to back in block order.</param>
        /// <param name="offset">Where the frame's first stored block starts in <paramref name="storedBlockData"/>.</param>
        /// <param name="frame">Receives the frame, which replaces its old content.</param>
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

        /// <summary>Packs a prepared frame, when the writer has a packer.</summary>
        /// <remarks>
        /// Touches only <paramref name="frame"/> and the packer, so several threads can pack different frames at once if the packer allows it.
        /// </remarks>
        public void PackFrame(FrameVideoPendingFrame frame)
        {
            frame.packedSize = 0;
            if (packer == null)
                return;

            int size = frame.size;
            if (frame.packed.Length < size)
                frame.packed = new byte[Math.Max(size, frame.packed.Length * 2)];

            // One byte less, so a frame that doesn't shrink won't fit.
            frame.packedSize = packer(frame.bytes.GetBuffer(), size, frame.packed, size - 1);
        }

        /// <summary>Writes a prepared frame as the next one, packed when that is smaller.</summary>
        /// <remarks>
        /// Call <see cref="PackFrame"/> first when the writer has a packer. The caller can reuse <paramref name="frame"/> once this returns.
        /// </remarks>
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

            // Compare the frame sizes too, because packed and unpacked bytes can look the same.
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

        /// <summary>Completes the file after the last frame, and leaves the stream at its end.</summary>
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

        /// <summary>Fills in the header's motion table. An empty field takes no bytes.</summary>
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
    /// Holds one frame between <see cref="FrameVideoStreamWriter.PrepareFrame"/> and <see cref="FrameVideoStreamWriter.CommitFrame"/>.
    /// Reuse it for many frames, so its buffers stop growing.
    /// </summary>
    public sealed class FrameVideoPendingFrame
    {
        /// <summary>The unpacked frame: its block map, then its stored blocks.</summary>
        internal readonly MemoryStream bytes = new MemoryStream();

        /// <summary>The frame's unpacked size.</summary>
        internal int size;

        /// <summary>The packed frame, up to <see cref="packedSize"/>.</summary>
        internal byte[] packed = new byte[0];

        /// <summary>The packed size, or 0 or less when the frame wasn't packed or didn't fit.</summary>
        internal int packedSize;

        /// <summary>
        /// The unpacked frame, up to <see cref="unpackedSize"/>: its block map, then its stored blocks from <see cref="storedBlocksStart"/>.
        /// </summary>
        /// <remarks>
        /// A block pass can change the stored blocks in place, after <see cref="FrameVideoStreamWriter.PrepareFrame"/>
        /// and before <see cref="FrameVideoStreamWriter.PackFrame"/>.
        /// </remarks>
        public byte[] unpacked => bytes.GetBuffer();

        /// <summary>The frame's unpacked size in bytes: its block map plus its stored blocks.</summary>
        public int unpackedSize => size;

        /// <summary>Where the frame's stored blocks start in <see cref="unpacked"/>.</summary>
        public int storedBlocksStart { get; internal set; }

        /// <summary>How many stored blocks the frame has.</summary>
        public int storedBlockCount { get; internal set; }
    }
}
