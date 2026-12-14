using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Checks that the header the writer sizes is the header it writes, for every shape of stream the bake writes:
    /// BC1 and BC7, unpacked, LZ4 and Boludin, with and without motion. The writer places the frames at the size it computes,
    /// and a reader finds them where the bytes it reads end, so the two must agree, or every frame offset is off.
    /// </summary>
    public class FrameVideoHeaderLayoutTests
    {
        const int Bc1TextureFormat = 10;
        const int Bc7TextureFormat = 25;

        public enum Packing
        {
            None,
            Lz4,
            Boludin,
        }

        static IEnumerable<TestCaseData> Shapes()
        {
            foreach (bool isBc7 in new[] { false, true })
            foreach (Packing packing in new[] { Packing.None, Packing.Lz4, Packing.Boludin })
            foreach (bool hasMotion in new[] { false, true })
            foreach (bool isFrameCountKnown in new[] { false, true })
            {
                yield return new TestCaseData(isBc7, packing, hasMotion, isFrameCountKnown);
            }
        }

        [TestCaseSource(nameof(Shapes))]
        public void WrittenHeader_EndsWhereTheWriterPlacedTheFrames_AndEveryFrameReadsBack(bool isBc7, Packing packing, bool hasMotion, bool isFrameCountKnown)
        {
            // A 16x8 frame has 8 blocks. Frames store different blocks, and frame 2 repeats frame 1, so the stream holds a held frame too.
            const int FrameCount = 4;
            int blockSize = isBc7 ? 16 : 8;
            bool[][] stored =
            {
                new[] { true, true, false, false, true, true, true, true },
                new[] { false, true, false, true, false, false, false, false },
                new[] { false, true, false, true, false, false, false, false },
                new[] { true, true, true, true, true, true, true, true },
            };

            byte[][] blocks = new byte[FrameCount][];
            for (int frame = 0; frame < FrameCount; frame++)
            {
                // Blocks that repeat inside a frame give LZ4 and Boludin something to pack. Frame 2 copies frame 1's bytes.
                int source = frame == 2 ? 1 : frame;
                blocks[frame] = new byte[8 * blockSize];
                for (int i = 0; i < blocks[frame].Length; i++)
                {
                    blocks[frame][i] = (byte)((i % blockSize) * 7 + source * 3);
                }
            }

            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                width = 16,
                height = 8,
                contentWidth = 15,
                contentHeight = 7,
                frameCount = FrameCount,
                framesPerSecond = 15,
                textureFormat = isBc7 ? Bc7TextureFormat : Bc1TextureFormat,
                blockSize = blockSize,
                emptyBlock = new byte[blockSize],
            };

            if (hasMotion)
            {
                header.motionFlags = FrameVideoStreamFormat.MotionFlagHasMotion;
                header.motionInterval = 2;
                header.motionSourceFrameCount = 2 * FrameCount - 1;
                header.motionBlockSize = 8;
                header.motionSearchRange = 16;
            }

            FrameVideoFramePacker packer = packing == Packing.None ? null : (FrameVideoFramePacker)PackLz4;

            using (MemoryStream written = new MemoryStream())
            using (MemoryStream frameData = new MemoryStream())
            {
                FrameVideoStreamWriter writer = isFrameCountKnown
                    ? new FrameVideoStreamWriter(written, header, packer)
                    : new FrameVideoStreamWriter(written, frameData, header, packer);

                for (int frame = 0; frame < FrameCount; frame++)
                {
                    writer.WriteFrame(stored[frame], blocks[frame], 0);
                }

                // A 16x8 frame has a 2x1 grid of 8 px motion blocks: x, y and one byte of bits, 5 bytes. One field is empty.
                if (hasMotion)
                    writer.SetMotionFields(new List<byte[]> { new byte[] { 1, 2, 3, 4, 1 }, new byte[0], new byte[] { 0xFF, 0, 0, 1, 3 } });

                writer.Finish();

                MemoryStream file = written;
                FrameVideoStreamHeader sized = header;

                if (packing == Packing.Boludin)
                {
                    using (MemoryStream scratch = new MemoryStream())
                    {
                        FrameVideoBoludinPacker boludin = FrameVideoBoludinPacker.Pack(written, scratch, 1);
                        file = new MemoryStream();
                        boludin.Write(file);
                        sized = boludin.header;
                    }
                }

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(file);

                Assert.AreEqual(sized.frameDataStart, read.frameDataStart, "The header the writer sized ends somewhere other than where the reader finds the frames.");
                Assert.AreEqual(hasMotion ? 5 : 3, read.version);
                Assert.AreEqual(packing == Packing.Boludin ? FrameVideoStreamFormat.CompressionBoludin
                    : packing == Packing.Lz4 ? FrameVideoStreamFormat.CompressionLz4 : FrameVideoStreamFormat.CompressionNone, read.compression);
                Assert.AreEqual(read.frameOffsets[1], read.frameOffsets[2], "Frame 2 repeats frame 1, so it shares its bytes.");

                byte[] packed = new byte[read.packedBufferSize];
                byte[] unpacked = new byte[read.largestFrameSize + FrameVideoLz4Decoder.Slack];
                byte[] expanded = new byte[read.expandedFrameSize];

                for (int frame = 0; frame < FrameCount; frame++)
                {
                    int packedSize = FrameVideoStreamFormat.ReadFrame(file, read, frame, packed);
                    int size = FrameVideoStreamFormat.UnpackFrame(read, frame, packed, packedSize, unpacked);
                    FrameVideoBlockMap.Expand(unpacked, size, read.blockCount, read.emptyBlock, expanded);

                    int next = 0;
                    for (int block = 0; block < 8; block++)
                    {
                        byte[] expected = new byte[blockSize];
                        if (stored[frame][block])
                            Array.Copy(blocks[frame], next++ * blockSize, expected, 0, blockSize);

                        byte[] actual = new byte[blockSize];
                        Array.Copy(expanded, block * blockSize, actual, 0, blockSize);
                        CollectionAssert.AreEqual(expected, actual, $"Frame {frame}, block {block}");
                    }
                }

                if (hasMotion)
                {
                    byte[] fieldPacked = new byte[read.motionFieldSize];
                    byte[] field = new byte[read.motionFieldSize + FrameVideoLz4Decoder.Slack];
                    Assert.IsTrue(FrameVideoStreamFormat.ReadMotionField(file, read, 0, fieldPacked, field));
                    CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 1 }, Take(field, 5));
                    Assert.IsFalse(FrameVideoStreamFormat.ReadMotionField(file, read, 1, fieldPacked, field));
                    Assert.IsTrue(FrameVideoStreamFormat.ReadMotionField(file, read, 2, fieldPacked, field));
                    CollectionAssert.AreEqual(new byte[] { 0xFF, 0, 0, 1, 3 }, Take(field, 5));
                }
            }
        }

        static int PackLz4(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            return FrameVideoLz4HcEncoder.Encode(source, sourceLength, destination, destinationLength, FrameVideoLz4HcEncoder.MinLevel, new byte[FrameVideoLz4HcEncoder.StateSize]);
        }

        static byte[] Take(byte[] bytes, int count)
        {
            byte[] taken = new byte[count];
            Array.Copy(bytes, taken, count);
            return taken;
        }
    }
}
