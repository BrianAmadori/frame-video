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
                    writer.WriteFrame(storedBlocks[frame], CompressedFrame(frame));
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

        static byte[] CompressedFrame(int frame)
        {
            byte[] bytes = new byte[32];

            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = BlockByte(frame, i / 8);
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
                    bytes[i] = BlockByte(frame, block);
                else
                    bytes[i] = emptyBlock[i % 8];
            }

            return bytes;
        }

        static byte BlockByte(int frame, int block)
        {
            return (byte)(frame * 16 + block + 1);
        }
    }
}
