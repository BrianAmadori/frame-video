using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoStreamFormatTests
    {
        const int Bc1TextureFormat = 10;

        [Test]
        public void WriteThenRead_GivesBackTheHeaderTableAndFrames()
        {
            // An 8x8 BC1 video of 3 frames stored as 1111, 0000 and 1001.
            // Sizes are map bytes + stored blocks x 8: 2 + 32 = 34, 1 + 0 = 1, 4 + 16 = 20, so offsets are 0, 34, 35.
            byte[] emptyBlock = new byte[8];
            bool[][] storedBlocks =
            {
                new[] { true, true, true, true },
                new[] { false, false, false, false },
                new[] { true, false, false, true },
            };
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

                for (int frame = 0; frame < 3; frame++)
                {
                    writer.WriteFrame(storedBlocks[frame], StoredBlockData(frame, storedBlocks[frame]), 0);
                }

                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(FrameVideoStreamFormat.Version, read.version);
                Assert.AreEqual(8, read.width);
                Assert.AreEqual(8, read.height);
                Assert.AreEqual(7, read.contentWidth);
                Assert.AreEqual(6, read.contentHeight);
                Assert.AreEqual(3, read.frameCount);
                Assert.AreEqual(30f, read.framesPerSecond);
                Assert.AreEqual(Bc1TextureFormat, read.textureFormat);
                Assert.AreEqual(8, read.blockSize);
                CollectionAssert.AreEqual(emptyBlock, read.emptyBlock);
                CollectionAssert.AreEqual(new long[] { 0, 34, 35 }, read.frameOffsets);
                CollectionAssert.AreEqual(new[] { 34, 1, 20 }, read.frameSizes);

                byte[] frameData = new byte[read.largestFrameSize];
                byte[] expanded = new byte[read.expandedFrameSize];

                for (int frame = 0; frame < 3; frame++)
                {
                    int size = FrameVideoStreamFormat.ReadFrame(stream, read, frame, frameData);
                    FrameVideoBlockMap.Expand(frameData, size, read.blockCount, read.emptyBlock, expanded);

                    CollectionAssert.AreEqual(ExpectedExpandedFrame(frame, storedBlocks[frame], emptyBlock), expanded, $"frame {frame}");
                }
            }
        }

        [Test]
        public void WriteWithFrameCountFoundAtTheEnd_GivesTheSameFileAsAKnownFrameCount()
        {
            // The same 3 frames (1111, 0000, 1001) written with no frame count up front give the same bytes, with a frame count of 3.
            bool[][] storedBlocks =
            {
                new[] { true, true, true, true },
                new[] { false, false, false, false },
                new[] { true, false, false, true },
            };
            FrameVideoStreamHeader known = EightByEightHeader();
            known.frameCount = 3;
            FrameVideoStreamHeader unknown = EightByEightHeader();

            using (MemoryStream knownStream = new MemoryStream())
            {
                using (MemoryStream unknownStream = new MemoryStream())
                {
                    using (MemoryStream frameData = new MemoryStream())
                    {
                        FrameVideoStreamWriter knownWriter = new FrameVideoStreamWriter(knownStream, known);
                        FrameVideoStreamWriter unknownWriter = new FrameVideoStreamWriter(unknownStream, frameData, unknown);

                        for (int frame = 0; frame < 3; frame++)
                        {
                            knownWriter.WriteFrame(storedBlocks[frame], StoredBlockData(frame, storedBlocks[frame]), 0);
                            unknownWriter.WriteFrame(storedBlocks[frame], StoredBlockData(frame, storedBlocks[frame]), 0);
                        }

                        knownWriter.Finish();
                        unknownWriter.Finish();

                        Assert.AreEqual(3, unknown.frameCount);
                        CollectionAssert.AreEqual(new long[] { 0, 34, 35 }, unknown.frameOffsets);
                        CollectionAssert.AreEqual(knownStream.ToArray(), unknownStream.ToArray());
                    }
                }
            }
        }

        [Test]
        public void WriteFrame_RunsThatDontCoverTheFrame_Throws()
        {
            // An 8x8 frame has 4 blocks, but these runs, 1 empty and 2 stored, cover only 3.
            FrameVideoStreamHeader header = EightByEightHeader();

            using (MemoryStream stream = new MemoryStream())
            {
                using (MemoryStream frameData = new MemoryStream())
                {
                    FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, frameData, header);
                    Assert.Throws<System.ArgumentException>(() => writer.WriteFrame(new List<int> { 1, 2 }, new byte[16], 0));
                }
            }
        }

        static FrameVideoStreamHeader EightByEightHeader()
        {
            return new FrameVideoStreamHeader
            {
                width = 8,
                height = 8,
                contentWidth = 8,
                contentHeight = 8,
                framesPerSecond = 30,
                textureFormat = Bc1TextureFormat,
                blockSize = 8,
                emptyBlock = new byte[8],
            };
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
