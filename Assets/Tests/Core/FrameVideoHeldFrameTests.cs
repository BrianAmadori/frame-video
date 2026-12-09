using System;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// A frame that would store the same bytes as the frame just before it shares that frame's bytes in the stream file.
    /// Every test writes 8x8 BC1 frames of 4 blocks. Each stored block's 8 bytes hold dataFrame * 16 + block + 1,
    /// so a frame repeats another only when both pass the same block flags and the same data frame.
    /// </summary>
    public class FrameVideoHeldFrameTests
    {
        const int Bc1TextureFormat = 10;

        // Unpacked sizes are map bytes + stored blocks x 8: 1111 is 2 + 32 = 34, 1001 is 4 + 16 = 20, and 0000 is 1.
        // The header and table take 44 + 8 + 16 per frame: 84 bytes for 2 frames, 100 for 3.
        static readonly bool[] All = { true, true, true, true };
        static readonly bool[] Ends = { true, false, false, true };
        static readonly bool[] None = { false, false, false, false };

        // The 34 bytes of All with data frame 0, 00 04 then 01 x8, 02 x8, 03 x8, 04 x8, as one LZ4 block of 23 bytes.
        // FrameVideoStreamFormatTests explains each token.
        static readonly byte[] FrameZeroPacked =
        {
            0x33, 0x00, 0x04, 0x01, 0x01, 0x00,
            0x13, 0x02, 0x01, 0x00,
            0x13, 0x03, 0x01, 0x00,
            0x80, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04,
        };

        [Test]
        public void WriteThenRead_HeldFrame_SharesTheEarlierFramesBytes()
        {
            // Without the held frame stored once, the file would be 100 + 34 + 34 + 20 = 188 bytes.
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(3));
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(Ends, StoredBlockData(2, Ends), 0);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                CollectionAssert.AreEqual(new long[] { 0, 0, 34 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 34, 34, 20 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 34, 34, 20 }, read.frameSizes);
                Assert.AreEqual(100 + 34 + 20, stream.Length);
                Assert.AreEqual(1, writer.heldFramesWritten);

                AssertFrameExpands(stream, read, 0, All, 0);
                AssertFrameExpands(stream, read, 1, All, 0);
                AssertFrameExpands(stream, read, 2, Ends, 2);
            }
        }

        [Test]
        public void WriteFrame_SameBlockFlagsOtherBlocks_StoresBoth()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(2));
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(All, StoredBlockData(1, All), 0);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                CollectionAssert.AreEqual(new long[] { 0, 34 }, read.frameOffsets);
                Assert.AreEqual(84 + 34 + 34, stream.Length);
                Assert.AreEqual(0, writer.heldFramesWritten);
            }
        }

        [Test]
        public void WriteFrame_RepeatOfAnOlderFrame_StoresItAgain()
        {
            // Only the frame just before counts.
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(3));
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(None, StoredBlockData(1, None), 0);
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                CollectionAssert.AreEqual(new long[] { 0, 34, 35 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 34, 1, 34 }, read.frameSizes);
                Assert.AreEqual(100 + 34 + 1 + 34, stream.Length);
                Assert.AreEqual(0, writer.heldFramesWritten);
            }
        }

        [Test]
        public void WriteFrame_EmptyFramesInARow_ShareOneByte()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(3));
                for (int frame = 0; frame < 3; frame++)
                {
                    writer.WriteFrame(None, StoredBlockData(frame, None), 0);
                }

                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                CollectionAssert.AreEqual(new long[] { 0, 0, 0 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 1, 1, 1 }, read.frameSizes);
                Assert.AreEqual(100 + 1, stream.Length);
                Assert.AreEqual(2, writer.heldFramesWritten);

                for (int frame = 0; frame < 3; frame++)
                {
                    AssertFrameExpands(stream, read, frame, None, 0);
                }
            }
        }

        [Test]
        public void WriteFrame_HeldFrameAtAnotherBufferOffset_IsStillHeld()
        {
            // The baker passes frames from shared chunk buffers, so the same blocks can sit at another offset of another array.
            byte[] blocks = StoredBlockData(0, All);
            byte[] shifted = new byte[48];
            Buffer.BlockCopy(blocks, 0, shifted, 8, blocks.Length);

            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(2));
                writer.WriteFrame(All, blocks, 0);
                writer.WriteFrame(All, shifted, 8);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                CollectionAssert.AreEqual(new long[] { 0, 0 }, read.frameOffsets);
                Assert.AreEqual(1, writer.heldFramesWritten);
            }
        }

        [Test]
        public void WriteWithFrameCountFoundAtTheEnd_HeldFrame_GivesTheSameFileAsAKnownFrameCount([Values(false, true)] bool isPacked)
        {
            FrameVideoFramePacker packer = isPacked ? FrameZeroPacker : (FrameVideoFramePacker)null;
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

                        foreach (FrameVideoStreamWriter writer in new[] { knownWriter, unknownWriter })
                        {
                            writer.WriteFrame(All, StoredBlockData(0, All), 0);
                            writer.WriteFrame(All, StoredBlockData(0, All), 0);
                            writer.WriteFrame(Ends, StoredBlockData(2, Ends), 0);
                            writer.Finish();
                        }

                        long[] expectedOffsets = isPacked ? new long[] { 0, 0, 23 } : new long[] { 0, 0, 34 };
                        Assert.AreEqual(3, unknown.frameCount);
                        CollectionAssert.AreEqual(expectedOffsets, unknown.frameOffsets);
                        CollectionAssert.AreEqual(knownStream.ToArray(), unknownStream.ToArray());
                    }
                }
            }
        }

        [Test]
        public void WriteWithPacker_HeldFrame_SharesThePackedBytes()
        {
            // Without the held frame stored once, the file would be 100 + 23 + 23 + 20 = 166 bytes.
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(3), FrameZeroPacker);
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(Ends, StoredBlockData(2, Ends), 0);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(FrameVideoStreamFormat.CompressionLz4, read.compression);
                CollectionAssert.AreEqual(new long[] { 0, 0, 23 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 23, 23, 20 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 34, 34, 20 }, read.frameSizes);
                Assert.AreEqual(100 + 23 + 20, stream.Length);
                Assert.AreEqual(1, writer.heldFramesWritten);

                AssertFrameExpands(stream, read, 0, All, 0);
                AssertFrameExpands(stream, read, 1, All, 0);
                AssertFrameExpands(stream, read, 2, Ends, 2);
            }
        }

        [Test]
        public void WriteWithPacker_SameFrameStoredPackedThenUnpacked_StoresBoth()
        {
            // The packer packs only its first frame, so the repeat is stored unpacked: other bytes, though the same frame.
            bool hasPacked = false;

            int FirstFrameOnlyPacker(byte[] source, int sourceLength, byte[] destination, int destinationLength)
            {
                if (hasPacked)
                    return 0;

                hasPacked = true;
                return FrameZeroPacker(source, sourceLength, destination, destinationLength);
            }

            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, EightByEightHeader(2), FirstFrameOnlyPacker);
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.WriteFrame(All, StoredBlockData(0, All), 0);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                CollectionAssert.AreEqual(new long[] { 0, 23 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 23, 34 }, read.packedFrameSizes);
                CollectionAssert.AreEqual(new[] { 34, 34 }, read.frameSizes);
                Assert.AreEqual(84 + 23 + 34, stream.Length);
                Assert.AreEqual(0, writer.heldFramesWritten);

                AssertFrameExpands(stream, read, 0, All, 0);
                AssertFrameExpands(stream, read, 1, All, 0);
            }
        }

        /// <summary>Packs the 34 bytes of <see cref="All"/> with data frame 0 to <see cref="FrameZeroPacked"/>, and fails to pack anything else.</summary>
        static int FrameZeroPacker(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            byte[] frameZero = new byte[34];
            frameZero[1] = 4;
            Buffer.BlockCopy(StoredBlockData(0, All), 0, frameZero, 2, 32);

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

        static void AssertFrameExpands(Stream stream, FrameVideoStreamHeader read, int frame, bool[] storedBlocks, int dataFrame)
        {
            byte[] packed = new byte[read.largestPackedFrameSize];
            byte[] frameData = new byte[read.largestFrameSize + FrameVideoLz4Decoder.Slack];
            byte[] expanded = new byte[read.expandedFrameSize];

            int packedSize = FrameVideoStreamFormat.ReadFrame(stream, read, frame, packed);
            int size = FrameVideoStreamFormat.UnpackFrame(read, frame, packed, packedSize, frameData);
            FrameVideoBlockMap.Expand(frameData, size, read.blockCount, read.emptyBlock, expanded);

            byte[] expected = new byte[32];
            for (int i = 0; i < expected.Length; i++)
            {
                int block = i / 8;
                expected[i] = storedBlocks[block] ? (byte)(dataFrame * 16 + block + 1) : read.emptyBlock[i % 8];
            }

            CollectionAssert.AreEqual(expected, expanded, $"frame {frame}");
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

        static byte[] StoredBlockData(int dataFrame, bool[] storedBlocks)
        {
            byte[] bytes = new byte[32];
            int cursor = 0;

            for (int block = 0; block < storedBlocks.Length; block++)
            {
                if (!storedBlocks[block])
                    continue;

                for (int i = 0; i < 8; i++)
                {
                    bytes[cursor++] = (byte)(dataFrame * 16 + block + 1);
                }
            }

            return bytes;
        }
    }
}
