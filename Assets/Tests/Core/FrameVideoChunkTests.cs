using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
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

            for (int frame = 0; frame < flags.Length; frame++)
            {
                FrameVideoPackedFrame frameBlocks = packer.AddFrame(new byte[8 * 8 * 4], 8, 8, flags[frame], Compress);
                slicer.AddFrame(flags[frame], frameBlocks.blockCount);
                packed.Add(frameBlocks);
            }

            packer.Flush(Compress);

            for (int frame = 0; frame < flags.Length; frame++)
            {
                Assert.IsTrue(slicer.TryTakeFrame(out bool[] storedBlocks, out byte[] blockData, out int offset), $"frame {frame} is ready");
                Assert.AreSame(flags[frame], storedBlocks);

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
            slicer.AddFrame(new bool[6], 6);

            slicer.AddCompressedChunk(new byte[40], 0, 5);
            Assert.IsFalse(slicer.TryTakeFrame(out _, out _, out _));

            slicer.AddCompressedChunk(new byte[8], 0, 1);
            Assert.IsTrue(slicer.TryTakeFrame(out _, out _, out _));
        }

        [Test]
        public void WritePng_KeepsTheFirstDataRowAsTheImagesTopRow()
        {
            // An 8x4 chunk whose rows are filled with 1, 2, 3 and 4 reads back from the PNG with the same rows in the same order.
            byte[] pixels = new byte[8 * 4 * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = (byte)(i / (8 * 4) + 1);
            }

            byte[] png;
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoChunkFiles.WritePng(stream, pixels, 8, 4);
                png = stream.ToArray();
            }

            byte[] rows = ReadStoredPngRows(png, out int width, out int height);

            Assert.AreEqual(8, width);
            Assert.AreEqual(4, height);
            for (int row = 0; row < 4; row++)
            {
                Assert.AreEqual(0, rows[row * 33], $"row {row} has filter 0");
                Assert.AreEqual(row + 1, rows[row * 33 + 1], $"row {row} holds data row {row}");
            }
        }

        [Test]
        public void DdsBlockDataStart_LegacyDxt1Header_FindsTheTwoBlocksAfterIt()
        {
            // An 8x4 BC1 image is two blocks, 16 bytes, after the 128-byte legacy header.
            byte[] blocks = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
            byte[] file = Dds(8, 4, "DXT1", -1, blocks);

            int start = FrameVideoChunkFiles.DdsBlockDataStart(file, 8, 4, 8);

            Assert.AreEqual(128, start);
            CollectionAssert.AreEqual(blocks, Slice(file, start, 16));
        }

        [Test]
        public void DdsBlockDataStart_Dx10Header_SkipsTheExtensionToo()
        {
            // The same image with the DX10 extension, DXGI format 71 (BC1 UNORM), starts its blocks at 128 + 20 = 148.
            byte[] blocks = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
            byte[] file = Dds(8, 4, "DX10", 71, blocks);

            int start = FrameVideoChunkFiles.DdsBlockDataStart(file, 8, 4, 8);

            Assert.AreEqual(148, start);
            CollectionAssert.AreEqual(blocks, Slice(file, start, 16));
        }

        [Test]
        public void DdsBlockDataStart_WrongSizeOrFormat_Throws()
        {
            byte[] blocks = new byte[16];

            Assert.Throws<InvalidDataException>(() => FrameVideoChunkFiles.DdsBlockDataStart(Dds(8, 4, "DXT1", -1, blocks), 4, 8, 8));
            Assert.Throws<InvalidDataException>(() => FrameVideoChunkFiles.DdsBlockDataStart(Dds(8, 4, "DX10", 98, new byte[32]), 8, 4, 8), "BC7 where BC1 is expected");
            Assert.Throws<InvalidDataException>(() => FrameVideoChunkFiles.DdsBlockDataStart(Dds(8, 4, "DXT1", -1, new byte[8]), 8, 4, 8), "one block short");
        }

        [Test]
        public void Bc7encArguments_Bc1_UsesLevel18WithoutTransparentBlackQuietly()
        {
            Assert.AreEqual("-1 -L18 -b -q -g chunk_0.png chunk_0.dds", Bc7encArguments.Compress("chunk_0.png", "chunk_0.dds", false, FfmpegArguments.CommandLineRules.Windows));
        }

        [Test]
        public void Bc7encArguments_Bc7_UsesLevel4AndQuotesPathsWithSpaces()
        {
            Assert.AreEqual("-u4 -q -g \"My Temp/chunk_0.png\" \"My Temp/chunk_0.dds\"", Bc7encArguments.Compress("My Temp/chunk_0.png", "My Temp/chunk_0.dds", true, FfmpegArguments.CommandLineRules.Windows));
        }

        [Test]
        public void EmptyBlock_Bc1_DecodesToOpaqueBlack()
        {
            byte[] decoded = Bc1.DecodeBlock(FrameVideoBlockMap.EmptyBlock(false), 0);

            for (int pixel = 0; pixel < 16; pixel++)
            {
                CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 255 }, Slice(decoded, pixel * 4, 4), $"pixel {pixel}");
            }
        }

        [Test]
        public void Bc7enc_CompressesAChunkWithItsBlockRowsInOrder()
        {
            // Runs only where FRAMEVIDEO_BC7ENC names a bc7enc_rdo executable, as the workflow that builds it does.
            // An 8x4 chunk holds two blocks. Block 0's rows are red, red, blue, blue from data row 0; block 1 is solid green.
            // After compression, block 0 decodes to red in its first two rows and blue in the last two, so no row flipped.
            string bc7enc = Environment.GetEnvironmentVariable("FRAMEVIDEO_BC7ENC");
            if (string.IsNullOrEmpty(bc7enc))
                Assert.Ignore("FRAMEVIDEO_BC7ENC isn't set.");

            byte[] green = { 0, 255, 0, 255 };

            byte[] RedAboveBlue(int row)
            {
                if (row < 2)
                    return new byte[] { 255, 0, 0, 255 };

                return new byte[] { 0, 0, 255, 255 };
            }

            byte[] pixels = new byte[8 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    byte[] color = green;
                    if (x < 4)
                        color = RedAboveBlue(y);

                    Buffer.BlockCopy(color, 0, pixels, (y * 8 + x) * 4, 4);
                }
            }

            string folder = Path.Combine(Path.GetTempPath(), "FrameVideoBc7encTest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            try
            {
                string png = Path.Combine(folder, "chunk.png");
                string dds = Path.Combine(folder, "chunk.dds");
                using (FileStream stream = File.Create(png))
                {
                    FrameVideoChunkFiles.WritePng(stream, pixels, 8, 4);
                }

                Stopwatch timer = Stopwatch.StartNew();
                ProcessStartInfo startInfo = new ProcessStartInfo(bc7enc, Bc7encArguments.Compress(png, dds, false, FfmpegArguments.HostRules))
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };

                using (Process process = Process.Start(startInfo))
                {
                    string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                    process.WaitForExit();
                    Assert.AreEqual(0, process.ExitCode, output);
                }

                TestContext.Progress.WriteLine($"bc7enc compressed the test chunk in {timer.ElapsedMilliseconds} ms.");

                byte[] file = File.ReadAllBytes(dds);
                int start = FrameVideoChunkFiles.DdsBlockDataStart(file, 8, 4, 8);
                byte[] block0 = Bc1.DecodeBlock(file, start);
                byte[] block1 = Bc1.DecodeBlock(file, start + 8);

                for (int pixel = 0; pixel < 16; pixel++)
                {
                    AssertClose(RedAboveBlue(pixel / 4), Slice(block0, pixel * 4, 4), 8, $"block 0, row {pixel / 4}");
                    AssertClose(green, Slice(block1, pixel * 4, 4), 8, $"block 1, pixel {pixel}");
                }
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        static void AssertClose(byte[] expected, byte[] actual, int tolerance, string what)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                Assert.That(Math.Abs(expected[channel] - actual[channel]) <= tolerance, $"{what}: channel {channel} is {actual[channel]}, not {expected[channel]}");
            }
        }

        static byte[] Dds(int width, int height, string fourCc, int dxgiFormat, byte[] blocks)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                using (BinaryWriter writer = new BinaryWriter(stream))
                {
                    writer.Write(Encoding.ASCII.GetBytes("DDS "));
                    byte[] header = new byte[124];
                    BitConverter.GetBytes(124).CopyTo(header, 0);
                    BitConverter.GetBytes(height).CopyTo(header, 8);
                    BitConverter.GetBytes(width).CopyTo(header, 12);
                    BitConverter.GetBytes(32).CopyTo(header, 72);
                    Encoding.ASCII.GetBytes(fourCc).CopyTo(header, 80);
                    writer.Write(header);

                    if (fourCc == "DX10")
                    {
                        byte[] extension = new byte[20];
                        BitConverter.GetBytes(dxgiFormat).CopyTo(extension, 0);
                        writer.Write(extension);
                    }

                    writer.Write(blocks);
                }

                return stream.ToArray();
            }
        }

        static byte[] Slice(byte[] bytes, int start, int length)
        {
            byte[] slice = new byte[length];
            Buffer.BlockCopy(bytes, start, slice, 0, length);
            return slice;
        }

        /// <summary>Reads the raw rows, each with its filter byte, out of a PNG whose IDAT holds stored deflate blocks.</summary>
        static byte[] ReadStoredPngRows(byte[] png, out int width, out int height)
        {
            width = ReadBigEndian(png, 16);
            height = ReadBigEndian(png, 20);

            int cursor = 8;
            using (MemoryStream rows = new MemoryStream())
            {
                while (cursor < png.Length)
                {
                    int length = ReadBigEndian(png, cursor);
                    string type = Encoding.ASCII.GetString(png, cursor + 4, 4);

                    if (type == "IDAT")
                    {
                        int block = cursor + 8 + 2;
                        bool isLast = false;

                        while (!isLast)
                        {
                            isLast = (png[block] & 1) != 0;
                            int blockLength = png[block + 1] | (png[block + 2] << 8);
                            rows.Write(png, block + 5, blockLength);
                            block += 5 + blockLength;
                        }
                    }

                    cursor += 12 + length;
                }

                return rows.ToArray();
            }
        }

        static int ReadBigEndian(byte[] bytes, int offset)
        {
            return (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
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
