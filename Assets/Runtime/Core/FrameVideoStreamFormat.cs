using System;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Reads the stream file that holds a frame video's baked frames. <see cref="FrameVideoStreamWriter"/> writes it.
    /// </summary>
    /// <remarks>
    /// Layout, little-endian: the magic "FVST", the format version, width, height, content width, content height,
    /// frame count (all 32-bit integers), frames per second (32-bit float), texture format, block size (32-bit integers),
    /// the empty block's bytes, then the frame table (one 64-bit offset and one 32-bit size per frame),
    /// then each frame's data (its block map, then its stored blocks).
    /// </remarks>
    public static class FrameVideoStreamFormat
    {
        /// <summary>The first four bytes of every stream file, "FVST" read as a little-endian integer.</summary>
        public const int Magic = 0x54535646;

        /// <summary>The stream format version this code writes and reads.</summary>
        public const int Version = 1;

        /// <summary>The extension of a stream file.</summary>
        public const string FileExtension = ".fvstream";

        /// <summary>The numeric value of Unity's <c>TextureFormat.DXT1</c>, the BC1 format.</summary>
        public const int Bc1TextureFormat = 10;

        /// <summary>The numeric value of Unity's <c>TextureFormat.BC7</c>.</summary>
        public const int Bc7TextureFormat = 25;

        const int TableEntrySize = sizeof(long) + sizeof(int);

        /// <summary>
        /// Reads the header and the frame table from the start of <paramref name="stream"/>.
        /// </summary>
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

                if (header.version != Version)
                    throw new InvalidDataException($"The stream has format version {header.version}, but this code reads version {Version}. Bake the frame video again.");

                header.width = reader.ReadInt32();
                header.height = reader.ReadInt32();
                header.contentWidth = reader.ReadInt32();
                header.contentHeight = reader.ReadInt32();
                header.frameCount = reader.ReadInt32();
                header.framesPerSecond = reader.ReadSingle();
                header.textureFormat = reader.ReadInt32();
                header.blockSize = reader.ReadInt32();

                bool isBlockAligned = header.width > 0 && header.height > 0 && header.width % FrameVideoBlockMap.BlockPixels == 0 && header.height % FrameVideoBlockMap.BlockPixels == 0;
                if (!isBlockAligned)
                    throw new InvalidDataException($"The stream's frame size {header.width}x{header.height} isn't a positive multiple of {FrameVideoBlockMap.BlockPixels}.");

                bool hasKnownBlockSize = header.blockSize == BlockSizeOf(header.textureFormat);
                if (!hasKnownBlockSize)
                    throw new InvalidDataException($"The stream's texture format {header.textureFormat} doesn't match its block size {header.blockSize}.");

                bool fitsFrameTable = header.frameCount > 0 && HeaderSize(header) <= stream.Length;
                if (!fitsFrameTable)
                    throw new InvalidDataException($"The stream's frame count {header.frameCount} doesn't fit its {stream.Length}-byte file.");

                header.emptyBlock = reader.ReadBytes(header.blockSize);
                header.frameOffsets = new long[header.frameCount];
                header.frameSizes = new int[header.frameCount];

                for (int i = 0; i < header.frameCount; i++)
                {
                    header.frameOffsets[i] = reader.ReadInt64();
                    header.frameSizes[i] = reader.ReadInt32();
                }

                header.frameDataStart = stream.Position;
                long frameDataLength = stream.Length - header.frameDataStart;

                for (int i = 0; i < header.frameCount; i++)
                {
                    long offset = header.frameOffsets[i];
                    int size = header.frameSizes[i];
                    bool fitsFile = offset >= 0 && size > 0 && offset + size <= frameDataLength;

                    if (!fitsFile)
                        throw new InvalidDataException($"Frame {i}'s table entry (offset {offset}, size {size}) falls outside the file.");
                }

                return header;
            }
        }

        /// <summary>
        /// Returns the size in bytes of one compressed 4x4 block in <paramref name="textureFormat"/>, or 0 for a format a stream can't hold.
        /// </summary>
        /// <param name="textureFormat">The numeric value of Unity's <c>TextureFormat</c>.</param>
        public static int BlockSizeOf(int textureFormat)
        {
            if (textureFormat == Bc1TextureFormat)
                return 8;

            if (textureFormat == Bc7TextureFormat)
                return 16;

            return 0;
        }

        /// <summary>
        /// Reads one frame's data (its block map, then its stored blocks) into <paramref name="destination"/> and returns its size.
        /// Pass the result to <see cref="FrameVideoBlockMap.Expand"/> to rebuild the full frame.
        /// </summary>
        /// <param name="stream">The open stream file.</param>
        /// <param name="header">The header <see cref="ReadHeader"/> returned for that file.</param>
        /// <param name="frame">The index of the frame to read.</param>
        /// <param name="destination">Receives the frame's data. Must hold <see cref="FrameVideoStreamHeader.largestFrameSize"/> bytes.</param>
        public static int ReadFrame(Stream stream, FrameVideoStreamHeader header, int frame, byte[] destination)
        {
            bool isInStream = frame >= 0 && frame < header.frameCount;
            if (!isInStream)
            {
                throw new ArgumentOutOfRangeException(nameof(frame), frame, $"The stream has {header.frameCount} frames.");
            }

            int size = header.frameSizes[frame];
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

        /// <summary>
        /// Writes the header and the frame table to <paramref name="writer"/> at its current position.
        /// </summary>
        internal static void WriteHeader(BinaryWriter writer, FrameVideoStreamHeader header)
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
            writer.Write(header.emptyBlock);

            for (int i = 0; i < header.frameCount; i++)
            {
                writer.Write(header.frameOffsets[i]);
                writer.Write(header.frameSizes[i]);
            }
        }

        /// <summary>
        /// Returns the size in bytes of the header and the frame table for <paramref name="header"/>.
        /// </summary>
        internal static long HeaderSize(FrameVideoStreamHeader header)
        {
            const int FixedFieldsSize = 10 * sizeof(int);
            return FixedFieldsSize + header.blockSize + (long)header.frameCount * TableEntrySize;
        }
    }
}
