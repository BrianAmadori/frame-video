using System;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Writes a chunk as the PNG file <c>bc7enc_rdo</c> reads, and reads back the blocks of the DDS file it writes.
    /// </summary>
    /// <remarks>
    /// The PNG's first row is the chunk's first data row, with no flip. bc7enc_rdo compresses rows from the image's top, so block k of the DDS
    /// holds slot k of the chunk, with its rows in the same order as Unity's raw texture data.
    /// </remarks>
    public static class FrameVideoChunkFiles
    {
        const int DdsMagicSize = 4;
        const int DdsHeaderSize = 124;
        const int Dx10HeaderSize = 20;
        const int MaxStoredBlockSize = 65535;

        /// <summary>The DXGI format numbers bc7enc_rdo may write for BC1 and BC7, in UNORM and sRGB forms.</summary>
        const int DxgiBc1 = 71;
        const int DxgiBc1Srgb = 72;
        const int DxgiBc7 = 98;
        const int DxgiBc7Srgb = 99;

        static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        static readonly uint[] CrcTable = MakeCrcTable();

        /// <summary>
        /// Writes the first <paramref name="height"/> rows of <paramref name="pixels"/>, RGBA32, as an 8-bit RGBA PNG with stored, uncompressed data.
        /// </summary>
        public static void WritePng(Stream output, byte[] pixels, int width, int height)
        {
            output.Write(PngSignature, 0, PngSignature.Length);

            byte[] header = new byte[13];
            WriteBigEndian(header, 0, (uint)width);
            WriteBigEndian(header, 4, (uint)height);
            header[8] = 8;
            header[9] = 6;
            WriteChunk(output, "IHDR", header, header.Length);

            // Each row starts with filter type 0, and the rows go into deflate's stored blocks, which need no compression.
            int rowBytes = width * 4;
            int rawSize = (rowBytes + 1) * height;
            int blockCount = Math.Max(1, (rawSize + MaxStoredBlockSize - 1) / MaxStoredBlockSize);
            byte[] data = new byte[2 + rawSize + blockCount * 5 + 4];
            int cursor = 0;

            data[cursor++] = 0x78;
            data[cursor++] = 0x01;

            byte[] raw = new byte[rawSize];
            for (int row = 0; row < height; row++)
            {
                Buffer.BlockCopy(pixels, row * rowBytes, raw, row * (rowBytes + 1) + 1, rowBytes);
            }

            for (int block = 0; block < blockCount; block++)
            {
                int blockStart = block * MaxStoredBlockSize;
                int blockLength = Math.Min(MaxStoredBlockSize, rawSize - blockStart);
                // Bit 0 marks the final block. The block type bits, 00, mean stored.
                byte blockHeader = 0;
                if (block == blockCount - 1)
                    blockHeader = 1;

                data[cursor++] = blockHeader;
                data[cursor++] = (byte)blockLength;
                data[cursor++] = (byte)(blockLength >> 8);
                data[cursor++] = (byte)~blockLength;
                data[cursor++] = (byte)(~blockLength >> 8);
                Buffer.BlockCopy(raw, blockStart, data, cursor, blockLength);
                cursor += blockLength;
            }

            WriteBigEndian(data, cursor, Adler32(raw));
            cursor += 4;

            WriteChunk(output, "IDAT", data, cursor);
            WriteChunk(output, "IEND", Array.Empty<byte>(), 0);
        }

        /// <summary>
        /// Returns where the compressed blocks start in a DDS file of a <paramref name="width"/> x <paramref name="height"/> BC1 or BC7 image,
        /// after checking its size, format and length. Throws <see cref="InvalidDataException"/> when the file isn't that image.
        /// Reads both header forms: the legacy one with the DXT1 FourCC, and the one with the DX10 extension.
        /// </summary>
        /// <param name="file">The whole DDS file.</param>
        /// <param name="width">The image's width in pixels, a multiple of 4.</param>
        /// <param name="height">The image's height in pixels, a multiple of 4.</param>
        /// <param name="blockSize">8 for BC1, 16 for BC7.</param>
        public static int DdsBlockDataStart(byte[] file, int width, int height, int blockSize)
        {
            bool hasHeader = file.Length >= DdsMagicSize + DdsHeaderSize && Encoding.ASCII.GetString(file, 0, 4) == "DDS ";
            if (!hasHeader)
                throw new InvalidDataException("The compressor's output isn't a DDS file.");

            int fileHeight = ReadLittleEndian(file, 12);
            int fileWidth = ReadLittleEndian(file, 16);
            bool isSameSize = fileWidth == width && fileHeight == height;
            if (!isSameSize)
                throw new InvalidDataException($"The DDS file is {fileWidth}x{fileHeight}, not {width}x{height}.");

            string fourCc = Encoding.ASCII.GetString(file, 84, 4);
            int dataStart = DdsMagicSize + DdsHeaderSize;
            int format;

            if (fourCc == "DX10")
            {
                if (file.Length < dataStart + Dx10HeaderSize)
                    throw new InvalidDataException("The DDS file ends inside its DX10 header.");

                format = ReadLittleEndian(file, dataStart);
                dataStart += Dx10HeaderSize;
            }
            else if (fourCc == "DXT1")
            {
                format = DxgiBc1;
            }
            else
            {
                throw new InvalidDataException($"The DDS file holds {fourCc.TrimEnd('\0')}, not BC1 or BC7.");
            }

            bool isBc1 = format == DxgiBc1 || format == DxgiBc1Srgb;
            bool isBc7 = format == DxgiBc7 || format == DxgiBc7Srgb;
            bool isExpectedFormat = (blockSize == 8 && isBc1) || (blockSize == 16 && isBc7);
            if (!isExpectedFormat)
                throw new InvalidDataException($"The DDS file holds DXGI format {format}, not the format of {blockSize}-byte blocks.");

            int dataSize = FrameVideoBlockMap.BlockCount(width, height) * blockSize;
            if (file.Length < dataStart + dataSize)
                throw new InvalidDataException($"The DDS file holds {file.Length - dataStart} bytes of blocks, not {dataSize}.");

            return dataStart;
        }

        static void WriteChunk(Stream output, string type, byte[] data, int length)
        {
            byte[] lengthBytes = new byte[4];
            WriteBigEndian(lengthBytes, 0, (uint)length);
            output.Write(lengthBytes, 0, 4);

            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            output.Write(typeBytes, 0, 4);
            output.Write(data, 0, length);

            uint crc = UpdateCrc(0xFFFFFFFF, typeBytes, typeBytes.Length);
            crc = UpdateCrc(crc, data, length) ^ 0xFFFFFFFF;

            byte[] crcBytes = new byte[4];
            WriteBigEndian(crcBytes, 0, crc);
            output.Write(crcBytes, 0, 4);
        }

        static uint UpdateCrc(uint crc, byte[] bytes, int length)
        {
            for (int i = 0; i < length; i++)
            {
                crc = CrcTable[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
            }

            return crc;
        }

        static uint[] MakeCrcTable()
        {
            uint[] table = new uint[256];

            for (uint n = 0; n < 256; n++)
            {
                uint value = n;
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((value & 1) != 0)
                        value = 0xEDB88320 ^ (value >> 1);
                    else
                        value >>= 1;
                }

                table[n] = value;
            }

            return table;
        }

        static uint Adler32(byte[] bytes)
        {
            const uint Modulus = 65521;
            uint low = 1;
            uint high = 0;

            for (int i = 0; i < bytes.Length; i++)
            {
                low = (low + bytes[i]) % Modulus;
                high = (high + low) % Modulus;
            }

            return (high << 16) | low;
        }

        static void WriteBigEndian(byte[] bytes, int offset, uint value)
        {
            bytes[offset] = (byte)(value >> 24);
            bytes[offset + 1] = (byte)(value >> 16);
            bytes[offset + 2] = (byte)(value >> 8);
            bytes[offset + 3] = (byte)value;
        }

        static int ReadLittleEndian(byte[] bytes, int offset)
        {
            return bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24);
        }
    }
}
