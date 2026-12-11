using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoChunkTests
    {
        [Test]
        public void Packer_FramesOf4And0And2Blocks_SplitTheLastFrameAcrossTwoChunksOf5()
        {
            // Three 8x8 frames store 4, 0 and 2 blocks. A chunk holds 5: frame 0 and the first block of frame 2, then frame 2's second block.
            FrameVideoBlockPacker packer = new FrameVideoBlockPacker(5, 1, () => new byte[5 * 16 * 4]);
            List<FrameVideoChunk> chunks = new List<FrameVideoChunk>();

            FrameVideoPackedFrame frame0 = packer.AddFrame(new byte[8 * 8 * 4], 8, 8, new[] { true, true, true, true }, chunks.Add);
            FrameVideoPackedFrame frame1 = packer.AddFrame(new byte[8 * 8 * 4], 8, 8, new[] { false, false, false, false }, chunks.Add);
            FrameVideoPackedFrame frame2 = packer.AddFrame(new byte[8 * 8 * 4], 8, 8, new[] { true, false, false, true }, chunks.Add);
            packer.Flush(chunks.Add);

            Assert.AreEqual(0, frame0.firstBlock);
            Assert.AreEqual(4, frame0.blockCount);
            Assert.AreEqual(4, frame1.firstBlock);
            Assert.AreEqual(0, frame1.blockCount);
            Assert.AreEqual(4, frame2.firstBlock);
            Assert.AreEqual(2, frame2.blockCount);

            Assert.AreEqual(2, chunks.Count);
            Assert.AreEqual(5, chunks[0].blockCount);
            Assert.AreEqual(1, chunks[1].blockCount);
            Assert.AreEqual(4, chunks[1].height, "the last chunk keeps only its one block row");
        }

        [Test]
        public void Packer_CopiesEachBlockIntoItsSlotWithItsRowsInOrder()
        {
            // A 16x4 frame of 4 blocks stores blocks 1 and 3. In a 2x2-block chunk they land in slots 0 and 1, row 0 first.
            byte[] frame = new byte[16 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    frame[(y * 16 + x) * 4] = (byte)(x / 4 * 10 + y);
                }
            }

            FrameVideoBlockPacker packer = new FrameVideoBlockPacker(2, 2, () => new byte[8 * 8 * 4]);
            FrameVideoChunk chunk = null;
            packer.AddFrame(frame, 16, 4, new[] { false, true, false, true }, full => chunk = full);
            packer.Flush(last => chunk = last);

            Assert.AreEqual(8, chunk.width);
            Assert.AreEqual(4, chunk.height);
            for (int y = 0; y < 4; y++)
            {
                Assert.AreEqual(10 + y, chunk.pixels[(y * 8 + 0) * 4], $"slot 0, row {y} holds block 1's row {y}");
                Assert.AreEqual(30 + y, chunk.pixels[(y * 8 + 4) * 4], $"slot 1, row {y} holds block 3's row {y}");
            }
        }

        [Test]
        public void Packer_StoredBlocksWiderThanAChunkRow_ContinueOnTheNextSlotRow()
        {
            // A 20x4 frame stores all 5 of its blocks. A 3x2-block chunk takes blocks 0..2 in slot row 0, then 3 and 4 in slot row 1.
            byte[] frame = new byte[20 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 20; x++)
                {
                    frame[(y * 20 + x) * 4] = (byte)(x / 4 * 10 + y);
                    frame[(y * 20 + x) * 4 + 1] = (byte)(x % 4);
                }
            }

            FrameVideoBlockPacker packer = new FrameVideoBlockPacker(3, 2, () => new byte[12 * 8 * 4]);
            FrameVideoChunk chunk = null;
            FrameVideoPackedFrame packed = packer.AddFrame(frame, 20, 4, new[] { true, true, true, true, true }, full => chunk = full);
            packer.Flush(last => chunk = last);

            Assert.AreEqual(5, packed.blockCount);
            Assert.AreEqual(5, chunk.blockCount);
            Assert.AreEqual(8, chunk.height);

            for (int block = 0; block < 5; block++)
            {
                int slotX = block % 3;
                int slotY = block / 3;

                for (int y = 0; y < 4; y++)
                {
                    for (int x = 0; x < 4; x++)
                    {
                        int pixel = ((slotY * 4 + y) * 12 + slotX * 4 + x) * 4;
                        Assert.AreEqual(block * 10 + y, chunk.pixels[pixel], $"block {block}, row {y}, column {x}");
                        Assert.AreEqual(x, chunk.pixels[pixel + 1], $"block {block}, row {y}, column {x}");
                    }
                }
            }
        }

        [Test]
        public void Slicer_IdentityCompression_GivesEachFrameBackExactlyTheBlocksItPacked()
        {
            // Each 8x8 frame stores some blocks. "Compressing" turns each packed block into 8 bytes of its global index, so frame f gets
            // back the indices firstBlock .. firstBlock + count - 1, even across the chunk boundary at 5 blocks.
            bool[][] flags =
            {
                new[] { true, true, true, true },
                new[] { false, false, false, false },
                new[] { true, false, false, true },
                new[] { false, true, true, false },
            };

            FrameVideoBlockPacker packer = new FrameVideoBlockPacker(5, 1, () => new byte[5 * 16 * 4]);
            FrameVideoBlockSlicer slicer = new FrameVideoBlockSlicer(8);
            List<FrameVideoPackedFrame> packed = new List<FrameVideoPackedFrame>();
            int compressedBlocks = 0;

            void Compress(FrameVideoChunk chunk)
            {
                byte[] compressed = new byte[chunk.blockCount * 8];
                for (int i = 0; i < compressed.Length; i++)
                {
                    compressed[i] = (byte)(compressedBlocks + i / 8);
                }

                compressedBlocks += chunk.blockCount;
                slicer.AddCompressedChunk(compressed, 0, chunk.blockCount);
            }

            List<List<int>> runs = new List<List<int>>();

            for (int frame = 0; frame < flags.Length; frame++)
            {
                FrameVideoPackedFrame frameBlocks = packer.AddFrame(new byte[8 * 8 * 4], 8, 8, flags[frame], Compress);
                runs.Add(new List<int>());
                FrameVideoBlockMap.GetRuns(flags[frame], runs[frame]);
                slicer.AddFrame(runs[frame], frameBlocks.blockCount);
                packed.Add(frameBlocks);
            }

            packer.Flush(Compress);

            for (int frame = 0; frame < flags.Length; frame++)
            {
                Assert.IsTrue(slicer.TryTakeFrame(out List<int> blockRuns, out byte[] blockData, out int offset), $"frame {frame} is ready");
                Assert.AreSame(runs[frame], blockRuns);

                for (int i = 0; i < packed[frame].blockCount * 8; i++)
                {
                    Assert.AreEqual(packed[frame].firstBlock + i / 8, blockData[offset + i], $"frame {frame}, byte {i}");
                }
            }

            Assert.IsFalse(slicer.TryTakeFrame(out _, out _, out _));
        }

        [Test]
        public void Slicer_FrameWhoseSecondChunkIsntBack_WaitsForIt()
        {
            // Frame 0 stores 6 blocks, which a 5-block chunk can't hold, so only the second chunk makes it ready.
            FrameVideoBlockSlicer slicer = new FrameVideoBlockSlicer(8);
            slicer.AddFrame(new List<int> { 0, 6 }, 6);

            slicer.AddCompressedChunk(new byte[40], 0, 5);
            Assert.IsFalse(slicer.TryTakeFrame(out _, out _, out _));

            slicer.AddCompressedChunk(new byte[8], 0, 1);
            Assert.IsTrue(slicer.TryTakeFrame(out _, out _, out _));
        }

        [Test]
        public void EmptyBlock_Bc1_DecodesToOpaqueBlack()
        {
            byte[] decoded = Bc1.DecodeBlock(FrameVideoBlockFormat.Bc1.EmptyBlock(), 0);

            for (int pixel = 0; pixel < 16; pixel++)
            {
                CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 255 }, Slice(decoded, pixel * 4, 4), $"pixel {pixel}");
            }
        }

        static byte[] Slice(byte[] bytes, int start, int length)
        {
            byte[] slice = new byte[length];
            Buffer.BlockCopy(bytes, start, slice, 0, length);
            return slice;
        }

        /// <summary>Decodes BC1 blocks for tests.</summary>
        static class Bc1
        {
            /// <summary>Returns the 16 RGBA32 pixels of the BC1 block at <paramref name="offset"/>, row 0 first, as the block stores them.</summary>
            public static byte[] DecodeBlock(byte[] data, int offset)
            {
                int color0 = data[offset] | (data[offset + 1] << 8);
                int color1 = data[offset + 2] | (data[offset + 3] << 8);
                uint indices = (uint)(data[offset + 4] | (data[offset + 5] << 8) | (data[offset + 6] << 16) | (data[offset + 7] << 24));

                int[][] palette = new int[4][];
                palette[0] = Expand(color0);
                palette[1] = Expand(color1);

                if (color0 > color1)
                {
                    palette[2] = Mix(palette[0], palette[1], 2, 1, 3);
                    palette[3] = Mix(palette[0], palette[1], 1, 2, 3);
                }
                else
                {
                    palette[2] = Mix(palette[0], palette[1], 1, 1, 2);
                    palette[3] = new[] { 0, 0, 0, 0 };
                }

                byte[] pixels = new byte[64];
                for (int pixel = 0; pixel < 16; pixel++)
                {
                    int[] color = palette[(indices >> (pixel * 2)) & 3];
                    for (int channel = 0; channel < 4; channel++)
                    {
                        pixels[pixel * 4 + channel] = (byte)color[channel];
                    }
                }

                return pixels;
            }

            static int[] Expand(int rgb565)
            {
                int red = (rgb565 >> 11) & 31;
                int green = (rgb565 >> 5) & 63;
                int blue = rgb565 & 31;
                return new[] { (red << 3) | (red >> 2), (green << 2) | (green >> 4), (blue << 3) | (blue >> 2), 255 };
            }

            static int[] Mix(int[] colorA, int[] colorB, int weightA, int weightB, int total)
            {
                int[] mixed = new int[4];
                for (int channel = 0; channel < 3; channel++)
                {
                    mixed[channel] = (colorA[channel] * weightA + colorB[channel] * weightB) / total;
                }

                mixed[3] = 255;
                return mixed;
            }
        }
    }
}
