using System;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Reads the stream file that holds a frame video's baked frames. <see cref="FrameVideoStreamWriter"/> writes it.
    /// </summary>
    /// <remarks>
    /// The layout is little-endian. It starts with the magic "FVST", then the format version, width, height, content width, content height
    /// and frame count (32-bit integers), frames per second (a 32-bit float), and texture format, block size and compression (32-bit integers).
    /// Then come the empty block's bytes, the word tables (Boludin compression only), the frame table and each frame's data.
    /// A frame table entry holds a 64-bit offset, the 32-bit size that the frame takes in the file, and its 32-bit size unpacked.
    /// A frame's data, unpacked, is its block map and then its stored blocks.
    /// With LZ4 compression, a frame's data is one LZ4 block, or the unpacked data when packing didn't make it smaller.
    /// With Boludin compression, a frame's data is one <see cref="FrameVideoBoludin"/> frame, or the unpacked data when packing didn't make it smaller.
    /// The word tables are a reserved flags field (always 0), then a word count and the words for each word kind, all 32-bit.
    /// The block size sets the word kinds: two for an 8-byte block (endpoint words, then selector words in BC1), and four for a 16-byte block.
    /// Version 1 has no compression field and no unpacked size, and its frames are stored unpacked. Version 2 has no Boludin compression.
    /// Version 5 adds motion. After the word tables come the motion flags, interval, block size, search range and decoded frame count
    /// (32-bit integers), and the 64-bit offset of the motion data in the file.
    /// After the frame table comes the motion table, with a 64-bit offset from the start of the motion data and a 32-bit size per pair.
    /// After the last frame come the motion fields. A field unpacked has the layout of <see cref="FrameVideoMotion.PackField"/>.
    /// The file stores a field as one LZ4 block, unpacked when packing didn't make it smaller, or as 0 bytes when every block crossfades.
    /// A stream without motion is written as version 3, so its bytes don't change. Version 4 was an unreleased motion layout
    /// without the decoded frame count, and this code doesn't read it.
    /// </remarks>
    public static class FrameVideoStreamFormat
    {
        /// <summary>The first four bytes of every stream file, "FVST" read as a little-endian integer.</summary>
        public const int Magic = 0x54535646;

        /// <summary>The stream format version this code writes.</summary>
        public const int Version = 5;

        /// <summary>
        /// An unreleased motion layout, without the decoded frame count. <see cref="ReadHeader"/> rejects it and asks for a reimport.
        /// </summary>
        const int UnreleasedMotionVersion = 4;

        /// <summary>
        /// The version that a stream without motion is written as. Version 5 only adds motion, so older code can still read such a stream.
        /// </summary>
        public const int VersionWithoutMotion = 3;

        /// <summary>
        /// A <see cref="FrameVideoStreamHeader.motionFlags"/> bit, set when the stream stores a motion field for each pair of neighboring frames.
        /// </summary>
        public const int MotionFlagHasMotion = 1;

        /// <summary>The oldest stream format version this code still reads. Version 1 has no compression field and 12-byte table entries.</summary>
        public const int OldestReadVersion = 1;

        /// <summary>A <see cref="FrameVideoStreamHeader.compression"/> value: every frame is stored unpacked.</summary>
        public const int CompressionNone = 0;

        /// <summary>A <see cref="FrameVideoStreamHeader.compression"/> value: a frame is one LZ4 block, or stored unpacked when packing didn't make it smaller.</summary>
        public const int CompressionLz4 = 1;

        /// <summary>A <see cref="FrameVideoStreamHeader.compression"/> value from version 3: a frame is one <see cref="FrameVideoBoludin"/> frame.</summary>
        /// <remarks>
        /// A frame is stored unpacked when packing didn't make it smaller. It works for 8-byte and 16-byte blocks.
        /// </remarks>
        public const int CompressionBoludin = 2;

        /// <summary>The extension of a stream file.</summary>
        public const string FileExtension = ".fvstream";

        /// <summary>The numeric value of Unity's <c>TextureFormat.DXT1</c>, the BC1 format.</summary>
        public const int Bc1TextureFormat = 10;

        /// <summary>The numeric value of Unity's <c>TextureFormat.BC7</c>.</summary>
        public const int Bc7TextureFormat = 25;

        /// <summary>The numeric value of Unity's <c>TextureFormat.ETC2_RGB</c>.</summary>
        public const int Etc2RgbTextureFormat = 45;

        /// <summary>The numeric value of Unity's <c>TextureFormat.ETC2_RGBA8</c>.</summary>
        public const int Etc2RgbaTextureFormat = 47;

        /// <summary>The numeric value of Unity's <c>TextureFormat.ASTC_4x4</c>. ASTC 5x5, 6x6 and 8x8 follow it as 49 to 51.</summary>
        public const int Astc4x4TextureFormat = 48;


        /// <summary>Reads the header and the frame table from the start of <paramref name="stream"/>.</summary>
        /// <remarks>
        /// Throws <see cref="InvalidDataException"/> when the file isn't a stream that this code reads, or is damaged.
        /// </remarks>
        public static FrameVideoStreamHeader ReadHeader(Stream stream)
        {
            stream.Position = 0;

            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                int magic = reader.ReadInt32();
                if (magic != Magic)
                    throw new InvalidDataException("The file isn't a frame video stream.");

                FrameVideoStreamHeader header = new FrameVideoStreamHeader();
                header.version = reader.ReadInt32();

                if (header.version == UnreleasedMotionVersion)
                    throw new InvalidDataException($"The stream has format version {header.version}, an unreleased motion format from before the stream recorded its decoded frames. Reimport the video file.");

                bool isReadableVersion = header.version >= OldestReadVersion && header.version <= Version;
                if (!isReadableVersion)
                    throw new InvalidDataException($"The stream has format version {header.version}, but this code reads versions {OldestReadVersion} to {Version}. Reimport the video file.");

                header.width = reader.ReadInt32();
                header.height = reader.ReadInt32();
                header.contentWidth = reader.ReadInt32();
                header.contentHeight = reader.ReadInt32();
                header.frameCount = reader.ReadInt32();
                header.framesPerSecond = reader.ReadSingle();
                header.textureFormat = reader.ReadInt32();
                header.blockSize = reader.ReadInt32();
                header.compression = header.version >= 2 ? reader.ReadInt32() : CompressionNone;

                bool isBlockAligned = header.width > 0 && header.height > 0 && header.width % FrameVideoBlockMap.BlockPixels == 0 && header.height % FrameVideoBlockMap.BlockPixels == 0;
                if (!isBlockAligned)
                    throw new InvalidDataException($"The stream's frame size {header.width}x{header.height} isn't a positive multiple of {FrameVideoBlockMap.BlockPixels}.");

                bool hasKnownBlockSize = header.blockSize == BlockSizeOf(header.textureFormat);
                if (!hasKnownBlockSize)
                    throw new InvalidDataException($"The stream's texture format {header.textureFormat} doesn't match its block size {header.blockSize}.");

                bool isBoludin = header.compression == CompressionBoludin;
                bool hasKnownCompression = header.compression == CompressionNone || header.compression == CompressionLz4 || (isBoludin && header.version >= 3);
                if (!hasKnownCompression)
                    throw new InvalidDataException($"The stream's compression {header.compression} isn't one this code reads in version {header.version}.");


                header.emptyBlock = reader.ReadBytes(header.blockSize);

                if (isBoludin)
                    header.boludinTables = ReadBoludinTables(reader, stream.Length - stream.Position, header.blockSize);

                if (header.version >= 5)
                    ReadMotionFields(reader, header);

                bool fitsFrameTable = header.frameCount > 0 && HeaderSize(header) <= stream.Length;
                if (!fitsFrameTable)
                    throw new InvalidDataException($"The stream's frame count {header.frameCount} doesn't fit its {stream.Length}-byte file.");
                header.frameOffsets = new long[header.frameCount];
                header.packedFrameSizes = new int[header.frameCount];
                header.frameSizes = new int[header.frameCount];

                for (int i = 0; i < header.frameCount; i++)
                {
                    header.frameOffsets[i] = reader.ReadInt64();
                    header.packedFrameSizes[i] = reader.ReadInt32();
                    header.frameSizes[i] = header.version >= 2 ? reader.ReadInt32() : header.packedFrameSizes[i];
                }

                ReadMotionTable(reader, header, stream.Length);

                header.frameDataStart = stream.Position;
                long frameDataLength = stream.Length - header.frameDataStart;

                // A block map takes at most 5 bytes per run, and a frame has at most one more run than blocks.
                long largestPossibleFrameSize = (long)header.expandedFrameSize + 5L * (header.blockCount + 1);

                for (int i = 0; i < header.frameCount; i++)
                {
                    long offset = header.frameOffsets[i];
                    int packedSize = header.packedFrameSizes[i];
                    int frameSize = header.frameSizes[i];

                    bool fitsFile = offset >= 0 && packedSize > 0 && offset + packedSize <= frameDataLength;
                    if (!fitsFile)
                        throw new InvalidDataException($"Frame {i}'s table entry (offset {offset}, size {packedSize}) falls outside the file.");

                    // A damaged size must not make a reader allocate gigabytes.
                    bool hasPossibleSize = frameSize <= largestPossibleFrameSize;
                    if (!hasPossibleSize)
                        throw new InvalidDataException($"Frame {i}'s size {frameSize} is larger than a frame of {header.blockCount} blocks can be.");

                    bool hasMatchingSizes = header.compression == CompressionNone ? packedSize == frameSize : packedSize <= frameSize;
                    if (!hasMatchingSizes)
                        throw new InvalidDataException($"Frame {i} takes {packedSize} bytes in the file but {frameSize} unpacked, which compression {header.compression} doesn't allow.");
                }

                return header;
            }
        }

        static void ReadMotionFields(BinaryReader reader, FrameVideoStreamHeader header)
        {
            header.motionFlags = reader.ReadInt32();
            header.motionInterval = reader.ReadInt32();
            header.motionBlockSize = reader.ReadInt32();
            header.motionSearchRange = reader.ReadInt32();
            header.motionSourceFrameCount = reader.ReadInt32();
            header.motionDataStart = reader.ReadInt64();

            bool hasKnownFlags = (header.motionFlags & ~MotionFlagHasMotion) == 0;
            if (!hasKnownFlags)
                throw new InvalidDataException($"The stream sets motion flags {header.motionFlags}, which this code doesn't read. Reimport the video file.");

            if (!header.hasMotion)
                return;

            bool hasKnownSettings = header.motionInterval >= FrameVideoMotion.MinInterval && header.motionInterval <= FrameVideoMotion.MaxInterval
                                    && FrameVideoMotion.IsBlockSize(header.motionBlockSize);
            if (!hasKnownSettings)
                throw new InvalidDataException($"The stream's motion interval {header.motionInterval} or block size {header.motionBlockSize} isn't one this code reads.");

            bool hasMatchingFrames = FrameVideoTiming.MotionStoredFrameCount(header.motionSourceFrameCount, header.motionInterval) == header.frameCount;
            if (!hasMatchingFrames)
                throw new InvalidDataException($"The stream stores {header.frameCount} frames, which doesn't match {header.motionSourceFrameCount} decoded frames at interval {header.motionInterval}.");
        }

        static void ReadMotionTable(BinaryReader reader, FrameVideoStreamHeader header, long fileLength)
        {
            int pairCount = header.motionPairCount;
            header.motionOffsets = new long[pairCount];
            header.motionPackedSizes = new int[pairCount];

            for (int i = 0; i < pairCount; i++)
            {
                header.motionOffsets[i] = reader.ReadInt64();
                header.motionPackedSizes[i] = reader.ReadInt32();
            }

            header.frameDataStart = reader.BaseStream.Position;

            int fieldSize = header.motionFieldSize;
            for (int i = 0; i < pairCount; i++)
            {
                long offset = header.motionOffsets[i];
                int size = header.motionPackedSizes[i];
                bool fits = size == 0 || (offset >= 0 && size > 0 && size <= fieldSize && header.motionDataStart >= header.frameDataStart
                                          && header.motionDataStart + offset + size <= fileLength);
                if (!fits)
                    throw new InvalidDataException($"Motion pair {i}'s table entry (offset {offset}, size {size}) falls outside the file or a field.");
            }
        }

        /// <summary>
        /// Reads and unpacks the field of motion pair <paramref name="pair"/> into <paramref name="field"/>.
        /// Returns false, with <paramref name="field"/> cleared, when the field is empty.
        /// </summary>
        /// <remarks>
        /// An empty field means every block crossfades. Pair k runs from frame k to frame k + 1.
        /// Reads through <paramref name="stream"/> like <see cref="ReadFrame"/>, and throws <see cref="InvalidDataException"/> when the field is damaged.
        /// </remarks>
        /// <param name="stream">The open stream file.</param>
        /// <param name="header">The header <see cref="ReadHeader"/> returned for that file.</param>
        /// <param name="pair">The pair to read, below <see cref="FrameVideoStreamHeader.motionPairCount"/>.</param>
        /// <param name="packed">Scratch for the stored bytes. Must hold <see cref="FrameVideoStreamHeader.motionFieldSize"/> bytes.</param>
        /// <param name="field">
        /// Receives the field unpacked. Must hold <see cref="FrameVideoStreamHeader.motionFieldSize"/> bytes,
        /// and <see cref="FrameVideoLz4Decoder.Slack"/> more lets the decoder copy in whole moves.
        /// </param>
        public static bool ReadMotionField(Stream stream, FrameVideoStreamHeader header, int pair, byte[] packed, byte[] field)
        {
            bool isInStream = pair >= 0 && pair < header.motionPairCount;
            if (!isInStream)
                throw new ArgumentOutOfRangeException(nameof(pair), pair, $"The stream has {header.motionPairCount} motion pairs.");

            int fieldSize = header.motionFieldSize;
            int size = header.motionPackedSizes[pair];
            if (size == 0)
            {
                Array.Clear(field, 0, fieldSize);
                return false;
            }

            stream.Position = header.motionDataStart + header.motionOffsets[pair];
            int read = 0;
            while (read < size)
            {
                int count = stream.Read(packed, read, size - read);
                if (count == 0)
                    throw new EndOfStreamException($"The stream ends inside motion pair {pair}.");

                read += count;
            }

            if (size == fieldSize)
            {
                Buffer.BlockCopy(packed, 0, field, 0, fieldSize);
                return true;
            }

            int written = FrameVideoLz4Decoder.Decode(packed, size, field, fieldSize, field.Length);
            if (written != fieldSize)
                throw new InvalidDataException($"Motion pair {pair}'s packed field unpacks to {written} bytes instead of {fieldSize}.");

            return true;
        }

        /// <summary>Returns the version that a stream with <paramref name="header"/>'s contents is written as: 5 with motion, 3 without.</summary>
        public static int VersionFor(FrameVideoStreamHeader header)
        {
            return header.hasMotion ? Version : VersionWithoutMotion;
        }

        /// <summary>Reads a Boludin stream's word tables, which must fit the <paramref name="remaining"/> bytes of the file.</summary>
        static FrameVideoBoludinTables ReadBoludinTables(BinaryReader reader, long remaining, int blockSize)
        {
            // Only a newer or damaged writer sets this reserved field.
            int flags = reader.ReadInt32();
            remaining -= sizeof(int);
            if (flags != 0)
                throw new InvalidDataException($"The stream's word tables set flags {flags}, which this code doesn't read. Reimport the video file.");

            // 8 or 16 bytes per block give 2 or 4 word kinds.
            uint[][] words = new uint[blockSize >> 2][];
            for (int kind = 0; kind < words.Length; kind++)
            {
                words[kind] = ReadWords(reader, ref remaining);
            }

            try
            {
                return new FrameVideoBoludinTables(blockSize, words);
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"The stream's word tables are damaged: {exception.Message}");
            }
        }

        static uint[] ReadWords(BinaryReader reader, ref long remaining)
        {
            int count = reader.ReadInt32();
            remaining -= sizeof(int);

            // A damaged count must not make a reader allocate gigabytes.
            bool fits = count >= 0 && count <= FrameVideoBoludinTables.MaxStoredWords && 4L * count <= remaining;
            if (!fits)
                throw new InvalidDataException($"The stream's word table holds {count} words, which doesn't fit the table or the file.");

            uint[] words = new uint[count];
            for (int i = 0; i < count; i++)
            {
                words[i] = reader.ReadUInt32();
            }

            remaining -= 4L * count;
            return words;
        }

        /// <summary>
        /// Returns the size in bytes of one compressed 4x4 block in <paramref name="textureFormat"/>, or 0 for a format a stream can't hold.
        /// </summary>
        /// <param name="textureFormat">The numeric value of Unity's <c>TextureFormat</c>.</param>
        public static int BlockSizeOf(int textureFormat)
        {
            return FrameVideoBlockFormat.TryOf(textureFormat, out FrameVideoBlockFormat format) ? format.blockBytes : 0;
        }

        /// <summary>Reads one frame's data, as the file stores it, into <paramref name="destination"/> and returns its size.</summary>
        /// <remarks>
        /// Pass the result to <see cref="UnpackFrame"/>, then to <see cref="FrameVideoBlockMap.Expand"/> to rebuild the full frame.
        /// </remarks>
        /// <param name="stream">The open stream file.</param>
        /// <param name="header">The header <see cref="ReadHeader"/> returned for that file.</param>
        /// <param name="frame">The index of the frame to read.</param>
        /// <param name="destination">Receives the frame's stored data. Must hold <see cref="FrameVideoStreamHeader.packedBufferSize"/> bytes.</param>
        public static int ReadFrame(Stream stream, FrameVideoStreamHeader header, int frame, byte[] destination)
        {
            bool isInStream = frame >= 0 && frame < header.frameCount;
            if (!isInStream)
            {
                throw new ArgumentOutOfRangeException(nameof(frame), frame, $"The stream has {header.frameCount} frames.");
            }

            int size = header.packedFrameSizes[frame];
            stream.Position = header.frameDataStart + header.frameOffsets[frame];

            int read = 0;

            while (read < size)
            {
                int count = stream.Read(destination, read, size - read);
                if (count == 0)
                    throw new EndOfStreamException($"The stream ends inside frame {frame}.");

                read += count;
            }

            return size;
        }

        /// <summary>Unpacks frame <paramref name="frame"/>'s stored data into <paramref name="frameData"/> and returns the frame's size.</summary>
        /// <remarks>
        /// The stored data is what <see cref="ReadFrame"/> returned, and the size is the block map plus the stored blocks.
        /// A frame that the file stores unpacked is copied as it is. Throws <see cref="InvalidDataException"/> when the packed data is damaged.
        /// </remarks>
        /// <param name="header">The header <see cref="ReadHeader"/> returned for the file.</param>
        /// <param name="frame">The index of the frame.</param>
        /// <param name="packed">The frame's stored data, in a buffer of <see cref="FrameVideoStreamHeader.packedBufferSize"/> bytes.</param>
        /// <param name="packedSize">The size <see cref="ReadFrame"/> returned.</param>
        /// <param name="frameData">
        /// Receives the frame's data. Must hold <see cref="FrameVideoStreamHeader.largestFrameSize"/> bytes. Holding <see cref="FrameVideoLz4Decoder.Slack"/>
        /// more lets the decoder copy in whole moves, and leaves the bytes past the frame undefined.
        /// </param>
        public static int UnpackFrame(FrameVideoStreamHeader header, int frame, byte[] packed, int packedSize, byte[] frameData)
        {
            return UnpackFrame(header, frame, packed, packedSize, frameData, FrameVideoFrameDecoder.Managed);
        }

        /// <summary>
        /// Unpacks a frame like <see cref="UnpackFrame(FrameVideoStreamHeader, int, byte[], int, byte[])"/>, through <paramref name="decoder"/>.
        /// </summary>
        /// <remarks>
        /// Every compression's checks run here, so they are the same for every decoder.
        /// When <paramref name="packed"/> is <paramref name="frameData"/> itself, as for a stream without compression,
        /// a frame that the file stores unpacked is already in place.
        /// </remarks>
        public static unsafe int UnpackFrame(FrameVideoStreamHeader header, int frame, byte[] packed, int packedSize, byte[] frameData, FrameVideoFrameDecoder decoder)
        {
            int frameSize = header.frameSizes[frame];

            bool isStoredUnpacked = packedSize == frameSize;
            if (isStoredUnpacked)
            {
                if (packed != frameData)
                    Buffer.BlockCopy(packed, 0, frameData, 0, frameSize);

                return frameSize;
            }

            bool fitsArrays = packedSize > 0 && packedSize <= packed.Length && frameSize <= frameData.Length;
            if (!fitsArrays)
                throw new InvalidDataException($"Frame {frame}'s packed data ({packedSize} bytes) or its unpacked size ({frameSize} bytes) doesn't fit its buffer.");

            int written;
            if (header.compression == CompressionBoludin)
            {
                bool hasSlack = (long)packedSize + FrameVideoBoludin.Slack <= packed.Length;
                if (!hasSlack)
                    throw new InvalidDataException($"Frame {frame}'s buffer holds {packed.Length} bytes, too few for its {packedSize} bytes and the decoder's {FrameVideoBoludin.Slack} spare bytes.");

                fixed (byte* from = packed)
                fixed (byte* to = frameData)
                fixed (uint* table = header.boludinTables.table)
                {
                    written = decoder.DecodeBoludin(from, packedSize, to, frameSize, header.blockCount, header.blockSize, table);
                }
            }
            else
            {
                fixed (byte* from = packed)
                fixed (byte* to = frameData)
                {
                    written = decoder.DecodeLz4(from, packedSize, to, frameSize, frameData.Length);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"Frame {frame}'s packed data unpacks to {written} bytes instead of {frameSize}.");

            return frameSize;
        }

        /// <summary>
        /// Writes the header and the frame table to <paramref name="writer"/> at its current position, in the current format version.
        /// </summary>
        internal static void WriteHeader(BinaryWriter writer, FrameVideoStreamHeader header)
        {
            WriteHeaderFields(writer, header, true);

            for (int i = 0; i < header.frameCount; i++)
            {
                writer.Write(header.frameOffsets[i]);
                writer.Write(header.packedFrameSizes[i]);
                writer.Write(header.frameSizes[i]);
            }

            for (int i = 0; i < header.motionPairCount; i++)
            {
                writer.Write(header.motionOffsets[i]);
                writer.Write(header.motionPackedSizes[i]);
            }
        }

        /// <summary>The bytes of one frame table entry from version 2: a 64-bit offset, the 32-bit size in the file and the 32-bit size unpacked.</summary>
        const int FrameEntrySize = sizeof(long) + 2 * sizeof(int);

        /// <summary>The bytes of one motion table entry: a 64-bit offset and a 32-bit size.</summary>
        const int MotionEntrySize = sizeof(long) + sizeof(int);

        /// <summary>Writes everything before the frame table.</summary>
        /// <remarks>
        /// That is the fixed fields, the empty block, a Boludin stream's word tables and, from version 5, the motion fields.
        /// <see cref="HeaderSize"/> measures what this writes, so the two can't disagree.
        /// </remarks>
        /// <param name="includesWords">
        /// False to leave out a Boludin stream's words (up to 65,792 per word kind) while measuring. <see cref="FrameVideoBoludinTables.storedSize"/>
        /// counts them instead, and a layout test checks every header shape that the writer writes against it.
        /// </param>
        static void WriteHeaderFields(BinaryWriter writer, FrameVideoStreamHeader header, bool includesWords)
        {
            writer.Write(Magic);
            writer.Write(header.version);
            writer.Write(header.width);
            writer.Write(header.height);
            writer.Write(header.contentWidth);
            writer.Write(header.contentHeight);
            writer.Write(header.frameCount);
            writer.Write(header.framesPerSecond);
            writer.Write(header.textureFormat);
            writer.Write(header.blockSize);
            writer.Write(header.compression);
            writer.Write(header.emptyBlock);

            if (header.compression == CompressionBoludin && includesWords)
            {
                writer.Write(0); // The reserved flags field.
                for (int kind = 0; kind < header.boludinTables.kindCount; kind++)
                {
                    WriteWords(writer, header.boludinTables.words[kind]);
                }
            }

            if (header.version >= 5)
            {
                writer.Write(header.motionFlags);
                writer.Write(header.motionInterval);
                writer.Write(header.motionBlockSize);
                writer.Write(header.motionSearchRange);
                writer.Write(header.motionSourceFrameCount);
                writer.Write(header.motionDataStart);
            }
        }

        static void WriteWords(BinaryWriter writer, uint[] words)
        {
            writer.Write(words.Length);
            for (int i = 0; i < words.Length; i++)
            {
                writer.Write(words[i]);
            }
        }

        /// <summary>Returns the size in bytes of the header and the frame table, in the header's format version.</summary>
        /// <remarks>
        /// From version 2, it measures what <see cref="WriteHeader"/> writes instead of working it out, so a new field there is counted here.
        /// </remarks>
        internal static long HeaderSize(FrameVideoStreamHeader header)
        {
            // Version 1 has no compression field and 12-byte table entries.
            if (header.version < 2)
                return 10 * sizeof(int) + header.blockSize + (long)header.frameCount * (sizeof(long) + sizeof(int));

            long fieldsSize;
            using (CountingStream counter = new CountingStream())
            using (BinaryWriter writer = new BinaryWriter(counter, Encoding.UTF8, true))
            {
                WriteHeaderFields(writer, header, false);
                writer.Flush();
                fieldsSize = counter.Length;
            }

            // Count the words without writing them, which would slow every stream open.
            long wordsSize = header.compression == CompressionBoludin ? header.boludinTables.storedSize : 0;
            return fieldsSize + wordsSize + (long)header.frameCount * FrameEntrySize + (long)header.motionPairCount * MotionEntrySize;
        }

        /// <summary>A stream that only counts the bytes written to it, to measure a header without building it.</summary>
        sealed class CountingStream : Stream
        {
            long length;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => length;

            public override long Position
            {
                get => length;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                length += count;
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
