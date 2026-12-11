using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoStreamFormatTests
    {
        const int Bc1TextureFormat = 10;

        // Version 2 layout of an 8x8 BC1 stream: 11 fixed 32-bit fields (44 bytes), the 8-byte empty block, then 16 bytes per frame.
        const int CompressionPosition = 40;
        const int TableStart = 44 + 8;
        const int TableEntrySize = 16;

        // An 8x8 BC1 video of 3 frames stored as 1111, 0000 and 1001.
        // Unpacked sizes are map bytes + stored blocks x 8: 2 + 32 = 34, 1 + 0 = 1, 4 + 16 = 20.
        static readonly bool[][] ThreeFrames =
        {
            new[] { true, true, true, true },
            new[] { false, false, false, false },
            new[] { true, false, false, true },
        };

        // Frame 0's 34 bytes, 00 04 then 01 x8, 02 x8, 03 x8, 04 x8, as one LZ4 block of 23 bytes:
        // token 33 (3 literals 00 04 01, a match of 3 + 4 = 7 bytes at offset 1), token 13 (literal 02, 7 bytes at offset 1),
        // token 13 (literal 03, 7 bytes at offset 1), token 80 (8 literals of 04). That's 3 + 7 + 1 + 7 + 1 + 7 + 8 = 34 bytes out.
        static readonly byte[] FrameZeroPacked =
        {
            0x33, 0x00, 0x04, 0x01, 0x01, 0x00,
            0x13, 0x02, 0x01, 0x00,
            0x13, 0x03, 0x01, 0x00,
            0x80, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04,
        };

        [Test]
        public void WriteThenRead_GivesBackTheHeaderTableAndFrames()
        {
            // Offsets are 0, 34 and 35. The header and table take 44 + 8 + 3 x 16 = 100 bytes, and the file 100 + 55 = 155.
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
                Assert.AreEqual(100, read.frameDataStart);
                Assert.AreEqual(155, stream.Length);

                AssertFramesExpand(stream, read);
            }
        }

        [Test]
        public void WriteWithPacker_StoresPackedFramesAndReadsThemBack()
        {
            // Frame 0 packs to 23 bytes. Frames 1 and 2 don't pack and stay at 1 and 20, so offsets are 0, 23 and 24, and the file 100 + 44 = 144.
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
                Assert.AreEqual(144, stream.Length);

                AssertFramesExpand(stream, read);
            }
        }

        [Test]
        public void WriteWithPacker_FrameThatDoesntShrink_IsStoredUnpacked()
        {
            // A packer whose output never fits stores every frame unpacked: the same file as no packer but for the compression field.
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
            // The same 3 frames written with no frame count up front give the same bytes, with a frame count of 3.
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
            // An 8x8 frame has 4 blocks, but these runs, 1 empty and 2 stored, cover only 3.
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
            // The header and table take 40 + 8 + 12 = 60 bytes. The one frame is the block map 04: a run of 4 empty blocks.
            using (MemoryStream stream = new MemoryStream(Version1File(1)))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(1, read.version);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionNone, read.compression);
                CollectionAssert.AreEqual(new[] { 1 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 1 }, read.frameSizes);
                Assert.AreEqual(60, read.frameDataStart);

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
            // Frame 0's packed size, 23, sits after its 8-byte offset in the first table entry.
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
            // An 8x8 BC1 frame of 4 blocks takes at most 32 block bytes plus 5 x 5 map bytes, so 58 is too large.
            // Only frame 2's unpacked size changes: its 20 stored bytes still fit the file, and a packed file allows a larger unpacked size.
            byte[] file = WriteThreeFramesToBytes(TablePacker);
            WriteInt(file, TableStart + TableEntrySize * 2 + 12, 58);

            using (MemoryStream stream = new MemoryStream(file))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void UnpackFrame_DamagedPackedFrame_Throws()
        {
            // Frame 0's first token 33 becomes 3F: its match asks for 15 + 19 + 4 = 38 bytes, past the frame's 34.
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

        /// <summary>Reads every frame through <see cref="FrameVideoStreamFormat.UnpackFrame"/> and asserts it expands to the frame written.</summary>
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

        /// <summary>A one-frame 8x8 BC1 file in the version 1 layout, with <paramref name="version"/> written as its version.</summary>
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

        /// <summary>The unpacked bytes of one of <see cref="ThreeFrames"/>: its block map, then its stored blocks.</summary>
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
            // Each stored block of 8 bytes holds frame * 16 + block + 1, back to back.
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
