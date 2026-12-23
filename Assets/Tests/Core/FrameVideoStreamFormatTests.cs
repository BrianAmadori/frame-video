using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoStreamFormatTests
    {
        const int Bc1TextureFormat = 10;

        // The last of the 11 fixed 32-bit fields.
        const int CompressionPosition = 40;
        // After the fixed fields (44 bytes) and BC1's empty block (8).
        const int TableStart = 44 + 8;
        // Per frame: an 8-byte offset, its packed size and its unpacked size.
        const int TableEntrySize = 16;

        // Unpacked, a frame takes its map and 8 bytes per stored block.
        static readonly bool[][] ThreeFrames =
        {
            new[] { true, true, true, true },     // 2 + 32 = 34
            new[] { false, false, false, false }, // 1 + 0 = 1
            new[] { true, false, false, true },   // 4 + 16 = 20
        };

        // Frame 0's 34 bytes, as an LZ4 block of 23.
        static readonly byte[] FrameZeroPacked =
        {
            0x33, 0x00, 0x04, 0x01, 0x01, 0x00,                   // 3 literals, then 3 + 4 = 7 bytes at offset 1
            0x13, 0x02, 0x01, 0x00,                               // 1 literal, then 7 bytes at offset 1
            0x13, 0x03, 0x01, 0x00,                               // 1 literal, then 7 bytes at offset 1
            0x80, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, // 8 literals
        };

        [Test]
        public void WriteThenRead_GivesBackTheHeaderTableAndFrames()
        {
            byte[] emptyBlock = new byte[8];
            FrameVideoStreamHeader written = new FrameVideoStreamHeader
            {
                width = 8,
                height = 8,
                contentWidth = 7,
                contentHeight = 6,
                frameCount = 3,
                framesPerSecond = 30,
                textureFormat = Bc1TextureFormat,
                blockSize = 8,
                emptyBlock = emptyBlock,
            };

            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, written);
                WriteThreeFrames(writer);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(FrameVideoStreamFormat.VersionWithoutMotion, read.version);
                Assert.AreEqual(8, read.width);
                Assert.AreEqual(8, read.height);
                Assert.AreEqual(7, read.contentWidth);
                Assert.AreEqual(6, read.contentHeight);
                Assert.AreEqual(3, read.frameCount);
                Assert.AreEqual(30f, read.framesPerSecond);
                Assert.AreEqual(Bc1TextureFormat, read.textureFormat);
                Assert.AreEqual(8, read.blockSize);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionNone, read.compression);
                CollectionAssert.AreEqual(emptyBlock, read.emptyBlock);
                CollectionAssert.AreEqual(new long[] { 0, 34, 35 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 34, 1, 20 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 34, 1, 20 }, read.frameSizes);
                Assert.AreEqual(100, read.frameDataStart); // 44 + 8 + 3 x 16
                Assert.AreEqual(155, stream.Length);       // 100 + 34 + 1 + 20

                AssertFramesExpand(stream, read);
            }
        }

        [Test]
        public void WriteWithPacker_StoresPackedFramesAndReadsThemBack()
        {
            // Only frame 0 packs, to 23 bytes.
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(3), TablePacker);
                WriteThreeFrames(writer);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(FrameVideoStreamFormat.CompressionLz4, read.compression);
                CollectionAssert.AreEqual(new long[] { 0, 23, 24 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 23, 1, 20 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 34, 1, 20 }, read.frameSizes);
                Assert.AreEqual(144, stream.Length); // 100 + 23 + 1 + 20

                AssertFramesExpand(stream, read);
            }
        }

        [Test]
        public void WriteWithPacker_FrameThatDoesntShrink_IsStoredUnpacked()
        {
            // A packer that never helps changes only the compression field.
            byte[] withoutPacker = WriteThreeFramesToBytes(null);
            byte[] withPacker = WriteThreeFramesToBytes((source, sourceLength, destination, destinationLength) => sourceLength);

            Assert.AreEqual(FrameVideoStreamFormat.CompressionNone, BitConverter.ToInt32(withoutPacker, CompressionPosition));
            Assert.AreEqual(FrameVideoStreamFormat.CompressionLz4, BitConverter.ToInt32(withPacker, CompressionPosition));

            withPacker[CompressionPosition] = (byte)FrameVideoStreamFormat.CompressionNone;
            CollectionAssert.AreEqual(withoutPacker, withPacker);
        }

        [Test]
        public void WriteWithFrameCountFoundAtTheEnd_GivesTheSameFileAsAKnownFrameCount([Values(false, true)] bool isPacked)
        {
            // The writer must count 3 frames, and write the same bytes.
            FrameVideoFramePacker packer = isPacked ? TablePacker : (FrameVideoFramePacker)null;
            FrameVideoStreamHeader known = EightByEightHeader(3);
            FrameVideoStreamHeader unknown = EightByEightHeader(0);

            using (MemoryStream knownStream = new MemoryStream())
            {
                using (MemoryStream unknownStream = new MemoryStream())
                {
                    using (MemoryStream frameData = new MemoryStream())
                    {
                        FrameVideoStreamWriter knownWriter = new FrameVideoStreamWriter(knownStream, known, packer);
                        FrameVideoStreamWriter unknownWriter = new FrameVideoStreamWriter(unknownStream, frameData, unknown, packer);

                        WriteThreeFrames(knownWriter);
                        WriteThreeFrames(unknownWriter);
                        knownWriter.Finish();
                        unknownWriter.Finish();

                        long[] expectedOffsets = isPacked ? new long[] { 0, 23, 24 } : new long[] { 0, 34, 35 };
                        Assert.AreEqual(3, unknown.frameCount);
                        CollectionAssert.AreEqual(expectedOffsets, unknown.frameOffsets);
                        CollectionAssert.AreEqual(knownStream.ToArray(), unknownStream.ToArray());
                    }
                }
            }
        }

        [Test]
        public void WriteFrame_RunsThatDontCoverTheFrame_Throws()
        {
            // 1 empty and 2 stored blocks cover only 3 of the 4.
            FrameVideoStreamHeader header = EightByEightHeader(0);

            using (MemoryStream stream = new MemoryStream())
            {
                using (MemoryStream frameData = new MemoryStream())
                {
                    FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, frameData, header);
                    Assert.Throws<ArgumentException>(() => writer.WriteFrame(new List<int> { 1, 2 }, new byte[16], 0));
                }
            }
        }

        [Test]
        public void ReadHeader_Version1File_ReadsAsUnpacked()
        {
            // The frame is the block map 04: 4 empty blocks.
            using (MemoryStream stream = new MemoryStream(Version1File(1)))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(1, read.version);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionNone, read.compression);
                CollectionAssert.AreEqual(new[] { 1 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 1 }, read.frameSizes);
                Assert.AreEqual(60, read.frameDataStart); // 40 + 8 + 12

                byte[] packed = new byte[read.largestPackedFrameSize];
                byte[] frameData = new byte[read.largestFrameSize];
                byte[] expanded = new byte[read.expandedFrameSize];
                int packedSize = FrameVideoStreamFormat.ReadFrame(stream, read, 0, packed);
                int size = FrameVideoStreamFormat.UnpackFrame(read, 0, packed, packedSize, frameData);
                FrameVideoBlockMap.Expand(frameData, size, read.blockCount, read.emptyBlock, expanded);

                CollectionAssert.AreEqual(new byte[32], expanded);
            }
        }

        [Test]
        public void ReadHeader_NewerVersionFile_ThrowsAndSaysToReimport()
        {
            int newerVersion = FrameVideoStreamFormat.Version + 1;
            using (MemoryStream stream = new MemoryStream(Version1File(newerVersion)))
            {
                InvalidDataException exception = Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
                StringAssert.Contains($"version {newerVersion}", exception.Message);
                StringAssert.Contains("Reimport the video file", exception.Message);
            }
        }

        [Test]
        public void ReadHeader_PackedSizeLargerThanFrameSize_Throws()
        {
            // 35 is more than the frame's 34 unpacked bytes.
            byte[] file = WriteThreeFramesToBytes(TablePacker);
            WriteInt(file, TableStart + 8, 35);

            using (MemoryStream stream = new MemoryStream(file))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void ReadHeader_UnknownCompression_Throws()
        {
            byte[] file = WriteThreeFramesToBytes(TablePacker);
            WriteInt(file, CompressionPosition, 2);

            using (MemoryStream stream = new MemoryStream(file))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void ReadHeader_FrameSizeLargerThanAFrameCanBe_Throws()
        {
            // In a packed file, only the size limit can reject a larger unpacked size.
            byte[] file = WriteThreeFramesToBytes(TablePacker);
            // A frame takes at most 32 bytes of blocks and 5 x 5 bytes of map.
            WriteInt(file, TableStart + TableEntrySize * 2 + 12, 58);

            using (MemoryStream stream = new MemoryStream(file))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void UnpackFrame_DamagedPackedFrame_Throws()
        {
            // Token 3F asks for 15 + 19 + 4 = 38 bytes, past the frame's 34.
            byte[] file = WriteThreeFramesToBytes(TablePacker);
            file[100] = 0x3F;

            using (MemoryStream stream = new MemoryStream(file))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);
                byte[] packed = new byte[read.largestPackedFrameSize];
                byte[] frameData = new byte[read.largestFrameSize + FrameVideoLz4Decoder.Slack];
                int packedSize = FrameVideoStreamFormat.ReadFrame(stream, read, 0, packed);

                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.UnpackFrame(read, 0, packed, packedSize, frameData));
            }
        }

        /// <summary>Packs frame 0's 34 bytes to <see cref="FrameZeroPacked"/>, and fails to pack anything else.</summary>
        internal static int TablePacker(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            byte[] frameZero = FrameBytes(0);
            bool isFrameZero = sourceLength == frameZero.Length;
            for (int i = 0; isFrameZero && i < sourceLength; i++)
            {
                isFrameZero = source[i] == frameZero[i];
            }

            if (!isFrameZero || destinationLength < FrameZeroPacked.Length)
                return 0;

            Buffer.BlockCopy(FrameZeroPacked, 0, destination, 0, FrameZeroPacked.Length);
            return FrameZeroPacked.Length;
        }

        static void WriteThreeFrames(FrameVideoStreamWriter writer)
        {
            for (int frame = 0; frame < 3; frame++)
            {
                writer.WriteFrame(ThreeFrames[frame], StoredBlockData(frame, ThreeFrames[frame]), 0);
            }
        }

        internal static byte[] WriteThreeFramesToBytes(FrameVideoFramePacker packer)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(3), packer);
                WriteThreeFrames(writer);
                writer.Finish();
                return stream.ToArray();
            }
        }

        /// <summary>Asserts that every frame of the stream expands to the one that was written.</summary>
        internal static void AssertFramesExpand(Stream stream, FrameVideoStreamHeader read)
        {
            byte[] packed = new byte[read.largestPackedFrameSize];
            byte[] frameData = new byte[read.largestFrameSize + FrameVideoLz4Decoder.Slack];
            byte[] expanded = new byte[read.expandedFrameSize];

            for (int frame = 0; frame < 3; frame++)
            {
                int packedSize = FrameVideoStreamFormat.ReadFrame(stream, read, frame, packed);
                int size = FrameVideoStreamFormat.UnpackFrame(read, frame, packed, packedSize, frameData);
                FrameVideoBlockMap.Expand(frameData, size, read.blockCount, read.emptyBlock, expanded);

                CollectionAssert.AreEqual(ExpectedExpandedFrame(frame, ThreeFrames[frame], read.emptyBlock), expanded, $"frame {frame}");
            }
        }

        /// <summary>Returns a one-frame 8x8 BC1 file in the version 1 layout, with <paramref name="version"/> as its version.</summary>
        static byte[] Version1File(int version)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                using (BinaryWriter writer = new BinaryWriter(stream))
                {
                    writer.Write(FrameVideoStreamFormat.Magic);
                    writer.Write(version);
                    writer.Write(8);
                    writer.Write(8);
                    writer.Write(8);
                    writer.Write(8);
                    writer.Write(1);
                    writer.Write(30f);
                    writer.Write(Bc1TextureFormat);
                    writer.Write(8);
                    writer.Write(new byte[8]);
                    writer.Write(0L);
                    writer.Write(1);
                    writer.Write((byte)0x04);
                }

                return stream.ToArray();
            }
        }

        static void WriteInt(byte[] bytes, int position, int value)
        {
            byte[] valueBytes = BitConverter.GetBytes(value);
            Buffer.BlockCopy(valueBytes, 0, bytes, position, 4);
        }

        static FrameVideoStreamHeader EightByEightHeader(int frameCount)
        {
            return new FrameVideoStreamHeader
            {
                width = 8,
                height = 8,
                contentWidth = 8,
                contentHeight = 8,
                frameCount = frameCount,
                framesPerSecond = 30,
                textureFormat = Bc1TextureFormat,
                blockSize = 8,
                emptyBlock = new byte[8],
            };
        }

        /// <summary>Returns a frame's unpacked bytes: its block map, then its stored blocks.</summary>
        static byte[] FrameBytes(int frame)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoBlockMap.Write(ThreeFrames[frame], stream);
                int storedCount = 0;
                foreach (bool isStored in ThreeFrames[frame])
                {
                    if (isStored)
                        storedCount++;
                }

                stream.Write(StoredBlockData(frame, ThreeFrames[frame]), 0, storedCount * 8);
                return stream.ToArray();
            }
        }

        static byte[] StoredBlockData(int frame, bool[] storedBlocks)
        {
            // A stored block's bytes are all frame * 16 + block + 1.
            byte[] bytes = new byte[32];
            int cursor = 0;

            for (int block = 0; block < storedBlocks.Length; block++)
            {
                if (!storedBlocks[block])
                    continue;

                for (int i = 0; i < 8; i++)
                {
                    bytes[cursor++] = (byte)(frame * 16 + block + 1);
                }
            }

            return bytes;
        }

        static byte[] ExpectedExpandedFrame(int frame, bool[] storedBlocks, byte[] emptyBlock)
        {
            byte[] bytes = new byte[32];

            for (int i = 0; i < bytes.Length; i++)
            {
                int block = i / 8;

                if (storedBlocks[block])
                    bytes[i] = (byte)(frame * 16 + block + 1);
                else
                    bytes[i] = emptyBlock[i % 8];
            }

            return bytes;
        }
    }
}
