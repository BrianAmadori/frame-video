using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBlockMapTests
    {
        [Test]
        public void FindStoredBlocks_Opaque_StoresOnlyTheBlockWithAColoredPixel()
        {
            // An 8x8 black frame with pixel (1,1) red: only block 0 (x 0..3, y 0..3) holds content.
            byte[] pixels = MakeFrame(8, 8, 0, 0, 0, 255);
            SetPixel(pixels, 8, 1, 1, 255, 0, 0, 255);
            bool[] stored = new bool[4];

            FrameVideoBlockMap.FindStoredBlocks(pixels, 8, 8, false, 0, stored, 0, 2);

            CollectionAssert.AreEqual(new[] { true, false, false, false }, stored);
        }

        [TestCase(0, new[] { true, false, false, false })]
        [TestCase(8, new[] { false, false, false, false })]
        public void FindStoredBlocks_Opaque_TreatsChannelsAtOrBelowTheThresholdAsBlack(int blackThreshold, bool[] expected)
        {
            // Pixel (1,1) at (5,5,5) is content with threshold 0 and black with threshold 8.
            byte[] pixels = MakeFrame(8, 8, 0, 0, 0, 255);
            SetPixel(pixels, 8, 1, 1, 5, 5, 5, 255);
            bool[] stored = new bool[4];

            FrameVideoBlockMap.FindStoredBlocks(pixels, 8, 8, false, blackThreshold, stored, 0, 2);

            CollectionAssert.AreEqual(expected, stored);
        }

        [Test]
        public void FindStoredBlocks_Alpha_StoresOnlyBlocksWithAPixelAboveAlphaZero()
        {
            // Rows count from the bottom, so pixel (6,5) sits in block row 1, block column 1: block 3.
            byte[] pixels = MakeFrame(8, 8, 0, 0, 0, 0);
            SetPixel(pixels, 8, 6, 5, 0, 0, 0, 10);
            bool[] stored = new bool[4];

            FrameVideoBlockMap.FindStoredBlocks(pixels, 8, 8, true, 0, stored, 0, 2);

            CollectionAssert.AreEqual(new[] { false, false, false, true }, stored);
        }

        [Test]
        public void FindStoredBlocks_Alpha_StoresAnOpaqueBlackPixel()
        {
            // In an alpha video, black with alpha 255 is content: pixel (2,6) puts block 2 in the stream.
            byte[] pixels = MakeFrame(8, 8, 0, 0, 0, 0);
            SetPixel(pixels, 8, 2, 6, 0, 0, 0, 255);
            bool[] stored = new bool[4];

            FrameVideoBlockMap.FindStoredBlocks(pixels, 8, 8, true, 0, stored, 0, 2);

            CollectionAssert.AreEqual(new[] { false, false, true, false }, stored);
        }

        [TestCase(0)]
        [TestCase(127)]
        [TestCase(128)]
        [TestCase(254)]
        public void FindStoredBlocks_Opaque_StoresOnlyAChannelAboveTheThreshold(int blackThreshold)
        {
            // Block 0 holds a pixel whose blue is at the threshold, so it stays black. Block 3 holds one whose blue is one above, so it's stored.
            // Thresholds up to 127 scan 8 bytes at a time, and higher ones one byte at a time: both give the same flags.
            byte[] pixels = MakeFrame(8, 8, 0, 0, 0, 255);
            SetPixel(pixels, 8, 3, 3, 0, 0, (byte)blackThreshold, 255);
            SetPixel(pixels, 8, 7, 7, 0, 0, (byte)(blackThreshold + 1), 255);
            bool[] stored = new bool[4];

            FrameVideoBlockMap.FindStoredBlocks(pixels, 8, 8, false, blackThreshold, stored, 0, 2);

            CollectionAssert.AreEqual(new[] { false, false, false, true }, stored);
        }

        [Test]
        public void FindStoredBlocks_RandomFrames_MatchAPixelByPixelScan()
        {
            // 200 random 32x32 frames, mostly black with a few random bytes anywhere, alpha included, at random thresholds and both modes.
            // Each block is stored exactly when one of its pixels has a channel above the threshold, or, with alpha, a nonzero alpha.
            Random random = new Random(7);

            for (int trial = 0; trial < 200; trial++)
            {
                bool hasAlpha = trial % 2 == 0;
                int blackThreshold = random.Next(0, 256);
                byte[] pixels = new byte[32 * 32 * 4];

                for (int i = 0; i < 40; i++)
                {
                    pixels[random.Next(pixels.Length)] = (byte)random.Next(256);
                }

                bool[] expected = new bool[64];
                for (int pixel = 0; pixel < 32 * 32; pixel++)
                {
                    int block = (pixel / 32 / 4) * 8 + (pixel % 32) / 4;
                    int start = pixel * 4;
                    bool isContent = pixels[start] > blackThreshold || pixels[start + 1] > blackThreshold || pixels[start + 2] > blackThreshold;
                    if (hasAlpha)
                        isContent = pixels[start + 3] != 0;

                    expected[block] |= isContent;
                }

                bool[] stored = new bool[64];
                FrameVideoBlockMap.FindStoredBlocks(pixels, 32, 32, hasAlpha, blackThreshold, stored, 0, 8);

                CollectionAssert.AreEqual(expected, stored, $"trial {trial}, threshold {blackThreshold}, alpha {hasAlpha}");
            }
        }

        [Test]
        public void FindStoredBlocks_OneBlockRow_MarksOnlyThatRowsBlocks()
        {
            // Pixels (1,1) and (6,5) put content in block 0 of block row 0 and block 3 of block row 1. Marking block row 1 alone
            // flags block 3 and leaves block row 0's flags as they were, both false.
            byte[] pixels = MakeFrame(8, 8, 0, 0, 0, 255);
            SetPixel(pixels, 8, 1, 1, 255, 0, 0, 255);
            SetPixel(pixels, 8, 6, 5, 255, 0, 0, 255);
            bool[] stored = new bool[4];

            FrameVideoBlockMap.FindStoredBlocks(pixels, 8, 8, false, 0, stored, 1, 1);

            CollectionAssert.AreEqual(new[] { false, false, false, true }, stored);
        }

        [TestCase(new[] { true, false, true, false }, new[] { 0, 1, 1, 1, 1 })]
        [TestCase(new[] { true, true, true, true }, new[] { 0, 4 })]
        [TestCase(new[] { false, false, false, false }, new[] { 4 })]
        [TestCase(new[] { true, false, false, true }, new[] { 0, 1, 2, 1 })]
        public void GetRuns_AlternatesEmptyAndStoredRunsStartingWithEmpty(bool[] storedBlocks, int[] expectedRuns)
        {
            List<int> runs = new List<int>();

            FrameVideoBlockMap.GetRuns(storedBlocks, runs);

            CollectionAssert.AreEqual(expectedRuns, runs);
        }

        [TestCase(new[] { true, false, true, false }, 5)]
        [TestCase(new[] { true, true, true, true }, 2)]
        [TestCase(new[] { false, false, false, false }, 1)]
        [TestCase(new[] { true, false, false, true }, 4)]
        public void Write_TakesOneBytePerShortRun(bool[] storedBlocks, int expectedSize)
        {
            using (MemoryStream output = new MemoryStream())
            {
                int size = FrameVideoBlockMap.Write(storedBlocks, output);

                Assert.AreEqual(expectedSize, size);
                Assert.AreEqual(expectedSize, output.Length);
            }
        }

        [Test]
        public void Read_ReturnsTheStoredFlagsTheMapWasWrittenFrom()
        {
            bool[] written = { true, false, false, true };
            bool[] read = new bool[4];

            using (MemoryStream output = new MemoryStream())
            {
                FrameVideoBlockMap.Write(written, output);
                byte[] map = output.ToArray();

                int mapEnd = FrameVideoBlockMap.Read(map, map.Length, 4, read);

                Assert.AreEqual(4, mapEnd);
            }

            CollectionAssert.AreEqual(written, read);
        }

        [Test]
        public void Expand_PutsStoredBlocksInPlaceAndTheEmptyBlockEverywhereElse()
        {
            // Stored 1,0,1,0 with blocks A (0x11) and B (0x22) rebuilds to A, E, B, E.
            byte[] blockA = Filled(8, 0x11);
            byte[] blockB = Filled(8, 0x22);
            byte[] emptyBlock = Filled(8, 0x00);
            List<byte> frameData = new List<byte> { 0, 1, 1, 1, 1 };
            frameData.AddRange(blockA);
            frameData.AddRange(blockB);
            byte[] destination = new byte[32];

            FrameVideoBlockMap.Expand(frameData.ToArray(), frameData.Count, 4, emptyBlock, destination);

            List<byte> expected = new List<byte>();
            expected.AddRange(blockA);
            expected.AddRange(emptyBlock);
            expected.AddRange(blockB);
            expected.AddRange(emptyBlock);
            CollectionAssert.AreEqual(expected, destination);
        }

        [Test]
        public void Expand_RejectsAFrameLongerThanItsMapAndStoredBlocks()
        {
            // The map 0,1,3 stores one 8-byte block, so 3 + 8 = 11 bytes, and a 12th byte means the runs don't match the frame.
            List<byte> frameData = new List<byte> { 0, 1, 3 };
            frameData.AddRange(Filled(8, 0x11));
            frameData.Add(0x00);

            Assert.Throws<InvalidDataException>(() => FrameVideoBlockMap.Expand(frameData.ToArray(), frameData.Count, 4, Filled(8, 0x00), new byte[32]));
        }

        [Test]
        public void GetStoredRuns_ListsEachStoredRunWithItsFirstStoredBlock()
        {
            // The map 2,3,1,2 over 8 blocks: 2 empty, 3 stored, 1 empty, 2 stored.
            List<byte> frameData = new List<byte> { 2, 3, 1, 2 };
            frameData.AddRange(Filled(5 * 8, 0x33));
            int[] runs = null;

            int runCount = FrameVideoBlockMap.GetStoredRuns(frameData.ToArray(), frameData.Count, 8, 8, ref runs, out int storedStart);

            Assert.AreEqual(2, runCount);
            Assert.AreEqual(4, storedStart, "the stored blocks start after the 4-byte map");
            CollectionAssert.AreEqual(new[] { 2, 3, 0, 6, 2, 3 }, Head(runs, runCount));
        }

        [Test]
        public void GetStoredRuns_EveryBlockStored_GivesOneRun()
        {
            List<byte> frameData = new List<byte> { 0, 4 };
            frameData.AddRange(Filled(4 * 16, 0x44));
            int[] runs = new int[0];

            int runCount = FrameVideoBlockMap.GetStoredRuns(frameData.ToArray(), frameData.Count, 4, 16, ref runs, out int storedStart);

            Assert.AreEqual(1, runCount);
            Assert.AreEqual(2, storedStart);
            CollectionAssert.AreEqual(new[] { 0, 4, 0 }, Head(runs, runCount));
        }

        [Test]
        public void GetStoredRuns_NoBlockStored_GivesNoRuns()
        {
            byte[] frameData = { 4 };
            int[] runs = null;

            int runCount = FrameVideoBlockMap.GetStoredRuns(frameData, frameData.Length, 4, 8, ref runs, out int storedStart);

            Assert.AreEqual(0, runCount);
            Assert.AreEqual(1, storedStart);
        }

        [Test]
        public void GetStoredRuns_GrowsASmallRunArray()
        {
            // Stored 1,0,1,0,1,0 gives 3 runs, more than an array of one run holds.
            List<byte> frameData = new List<byte> { 0, 1, 1, 1, 1, 1, 1 };
            frameData.AddRange(Filled(3 * 8, 0x55));
            int[] runs = new int[FrameVideoBlockMap.IntsPerRun];

            int runCount = FrameVideoBlockMap.GetStoredRuns(frameData.ToArray(), frameData.Count, 6, 8, ref runs, out _);

            Assert.AreEqual(3, runCount);
            CollectionAssert.AreEqual(new[] { 0, 1, 0, 2, 1, 1, 4, 1, 2 }, Head(runs, runCount));
        }

        [Test]
        public void GetStoredRuns_RejectsStoredBlocksOneByteShort()
        {
            // The map 0,1,3 stores one 8-byte block, but only 7 bytes follow it.
            List<byte> frameData = new List<byte> { 0, 1, 3 };
            frameData.AddRange(Filled(7, 0x11));
            int[] runs = null;

            Assert.Throws<InvalidDataException>(() => FrameVideoBlockMap.GetStoredRuns(frameData.ToArray(), frameData.Count, 4, 8, ref runs, out _));
        }

        [Test]
        public void GetStoredRuns_PlacingEachRunInAnEmptyFrame_MatchesExpand()
        {
            // The GPU path places the stored blocks by their runs. Doing the same on the CPU must rebuild what Expand rebuilds.
            Random random = new Random(7);
            const int BlockCount = 300;
            const int BlockSize = 8;
            byte[] emptyBlock = Filled(BlockSize, 0x00);

            for (int frame = 0; frame < 3; frame++)
            {
                bool[] stored = new bool[BlockCount];
                for (int i = 0; i < BlockCount; i++)
                {
                    stored[i] = random.Next(3) == 0;
                }

                MemoryStream data = new MemoryStream();
                FrameVideoBlockMap.Write(stored, data);
                for (int i = 0; i < BlockCount; i++)
                {
                    if (!stored[i])
                        continue;

                    byte[] block = new byte[BlockSize];
                    random.NextBytes(block);
                    data.Write(block, 0, BlockSize);
                }

                byte[] frameData = data.ToArray();
                byte[] expanded = new byte[BlockCount * BlockSize];
                FrameVideoBlockMap.Expand(frameData, frameData.Length, BlockCount, emptyBlock, expanded);

                int[] runs = null;
                int runCount = FrameVideoBlockMap.GetStoredRuns(frameData, frameData.Length, BlockCount, BlockSize, ref runs, out int storedStart);
                byte[] placed = new byte[BlockCount * BlockSize];

                for (int run = 0; run < runCount; run++)
                {
                    int firstBlock = runs[run * FrameVideoBlockMap.IntsPerRun];
                    int length = runs[run * FrameVideoBlockMap.IntsPerRun + 1];
                    int firstStored = runs[run * FrameVideoBlockMap.IntsPerRun + 2];
                    Buffer.BlockCopy(frameData, storedStart + firstStored * BlockSize, placed, firstBlock * BlockSize, length * BlockSize);
                }

                CollectionAssert.AreEqual(expanded, placed, $"frame {frame}");
            }
        }

        /// <summary>Returns the first <paramref name="runCount"/> runs of <paramref name="runs"/>.</summary>
        static int[] Head(int[] runs, int runCount)
        {
            int[] head = new int[runCount * FrameVideoBlockMap.IntsPerRun];
            Array.Copy(runs, head, head.Length);
            return head;
        }

        static byte[] MakeFrame(int width, int height, byte r, byte g, byte b, byte a)
        {
            byte[] pixels = new byte[width * height * 4];

            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = r;
                pixels[i + 1] = g;
                pixels[i + 2] = b;
                pixels[i + 3] = a;
            }

            return pixels;
        }

        static void SetPixel(byte[] pixels, int width, int x, int y, byte r, byte g, byte b, byte a)
        {
            int pixel = (y * width + x) * 4;
            pixels[pixel] = r;
            pixels[pixel + 1] = g;
            pixels[pixel + 2] = b;
            pixels[pixel + 3] = a;
        }

        static byte[] Filled(int length, byte value)
        {
            byte[] bytes = new byte[length];

            for (int i = 0; i < length; i++)
            {
                bytes[i] = value;
            }

            return bytes;
        }
    }
}
