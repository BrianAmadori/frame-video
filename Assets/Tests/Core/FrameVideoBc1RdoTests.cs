using System;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Tests the BC1 rate-distortion pass, mostly on blocks of one solid red.</summary>
    /// <remarks>
    /// In a solid block, color 1 and every selector are 0. Color 0 is a 5-bit red, which widens as r5 &lt;&lt; 3 | r5 &gt;&gt; 2:
    /// 16 is 132, and 17 is 140.
    /// A choice costs 2 x error + lambda x half bytes: 16 for the block's own bytes, 1 to copy the block just before, 4 to copy an older one.
    /// </remarks>
    public unsafe class FrameVideoBc1RdoTests
    {
        const int Opaque = 255;

        [Test]
        public void Decode_FourColorMode_MixesThirdsAndIsOpaque()
        {
            // Color 0 (red) is above color 1 (blue), so the block mixes thirds.
            byte[] block = Block(0xF800, 0x001F, 0xE4E4E4E4);
            byte[] rgba = Decode(block);

            // 0xE4 selects colors 0 to 3 in turn.
            AssertPixel(rgba, 0, 255, 0, 0, Opaque);
            AssertPixel(rgba, 1, 0, 0, 255, Opaque);
            // (2 x 255 + 1) / 3 = 170 red, and (255 + 1) / 3 = 85 blue.
            AssertPixel(rgba, 2, 170, 0, 85, Opaque);
            AssertPixel(rgba, 3, 85, 0, 170, Opaque);
            AssertPixel(rgba, 15, 85, 0, 170, Opaque);
        }

        [Test]
        public void Decode_ThreeColorMode_MixesHalfAndColorThreeIsTransparentBlack()
        {
            // Color 0 isn't above color 1, so color 2 is halfway and color 3 is transparent.
            byte[] block = Block(0x001F, 0xF800, 0xE4E4E4E4);
            byte[] rgba = Decode(block);

            AssertPixel(rgba, 0, 0, 0, 255, Opaque);
            AssertPixel(rgba, 1, 255, 0, 0, Opaque);
            // (255 + 1) / 2 = 128.
            AssertPixel(rgba, 2, 128, 0, 128, Opaque);
            AssertPixel(rgba, 3, 0, 0, 0, 0);
        }

        [Test]
        public void Apply_LambdaZero_LeavesEveryByteEvenWhenAnEarlierBlockIsCloser()
        {
            // The cost alone would copy block 0 at lambda 0. The early return prevents that.
            byte[] blocks = Concat(Red(17), Red(16));
            // Block 1's own bytes err 16 x 6^2 = 576, and block 0's 16 x 2^2 = 64.
            byte[] pixels = Concat(RedPixels(140, Opaque), RedPixels(138, Opaque));
            byte[] before = (byte[])blocks.Clone();

            Assert.AreEqual(0, Apply(blocks, pixels, 0));
            CollectionAssert.AreEqual(before, blocks);

            // The copy costs 2 x 64 + 1 = 129 against 2 x 576 + 16 = 1168.
            Assert.AreEqual(1, Apply(blocks, pixels, 1));
            CollectionAssert.AreEqual(Concat(Red(17), Red(17)), blocks);
        }

        [TestCase(136, false)]
        [TestCase(137, true)]
        public void Apply_CopiesTheBlockBefore_OnlyWhenLambdaPaysForTheError(int lambda, bool copies)
        {
            // Block 1's own bytes cost 16 x lambda, and a copy 2 x 16 x 8^2 + lambda.
            byte[] blocks = Concat(Red(16), Red(17));
            byte[] pixels = Concat(RedPixels(132, Opaque), RedPixels(140, Opaque));

            // So the copy wins above lambda 2048 / 15 = 136.5.
            int changed = Apply(blocks, pixels, lambda);

            byte[] expected = copies ? Concat(Red(16), Red(16)) : Concat(Red(16), Red(17));
            CollectionAssert.AreEqual(expected, blocks);
            Assert.AreEqual(copies ? 1 : 0, changed);
        }

        [TestCase(63, true)]  // block 0 is 64 back
        [TestCase(64, false)] // block 0 is 65 back
        public void Apply_CopiesABlockOnlyWithinTheWindowOf64(int fillers, bool copies)
        {
            // Red 132, then the green fillers, then red 140.
            int count = fillers + 2;
            byte[] blocks = new byte[count * 8];
            byte[] pixels = new byte[count * 64];
            Put(blocks, 0, Red(16));
            Put(pixels, 0, RedPixels(132, Opaque));
            // The last block never takes a filler, which errs 16 x (140^2 + 255^2).
            for (int i = 1; i <= fillers; i++)
            {
                Put(blocks, i * 8, Block(63 << 5, 0, 0));
                Put(pixels, i * 64, Pixels(0, 255, 0, Opaque));
            }

            Put(blocks, (count - 1) * 8, Red(17));
            Put(pixels, (count - 1) * 64, RedPixels(140, Opaque));

            // Copying block 0 costs 2 x 1024 + 4 x 1000 = 6048, under 16 x 1000.
            Apply(blocks, pixels, 1000);

            byte[] last = new byte[8];
            Array.Copy(blocks, (count - 1) * 8, last, 0, 8);
            CollectionAssert.AreEqual(copies ? Red(16) : Red(17), last);
        }

        [Test]
        public void Apply_WithAlpha_OpaqueBlockNeverTakesATransparentBlock()
        {
            // Color 0 isn't above color 1, so selector 3 is transparent black.
            byte[] transparent = Block(0x0000, 0x0001, 0xFFFFFFFF);
            // Selector 0 is opaque in both modes.
            byte[] opaqueBlack = Block(0x0000, 0x0000, 0);
            byte[] blocks = Concat(transparent, opaqueBlack);
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, Opaque));

            // Only alpha differs. A copy needs a lambda above 2 x 16 x 255^2 / 15 = 138,720.
            Assert.AreEqual(0, Apply(blocks, pixels, 100000, true));
            CollectionAssert.AreEqual(Concat(transparent, opaqueBlack), blocks);
        }

        [Test]
        public void Apply_WithAlpha_TransparentBlockNeverTakesAnOpaqueBlock()
        {
            // The mirror of the test above, with the transparent block second.
            byte[] transparent = Block(0x0000, 0x0001, 0xFFFFFFFF);
            byte[] opaqueBlack = Block(0x0000, 0x0000, 0);
            byte[] blocks = Concat(opaqueBlack, transparent);
            byte[] pixels = Concat(Pixels(0, 0, 0, Opaque), Pixels(0, 0, 0, 0));

            Assert.AreEqual(0, Apply(blocks, pixels, 100000, true));
            CollectionAssert.AreEqual(Concat(opaqueBlack, transparent), blocks);
        }

        [Test]
        public void Apply_WithAlpha_TransparentBlockTakesAnotherTransparentBlock()
        {
            // Both blocks decode to transparent black, so a copy has no error and costs less.
            byte[] first = Block(0x0000, 0x0001, 0xFFFFFFFF);
            byte[] second = Block(0x0000, 0x0002, 0xFFFFFFFF);
            byte[] blocks = Concat(first, second);
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, 0));

            Assert.AreEqual(1, Apply(blocks, pixels, 1, true));
            CollectionAssert.AreEqual(Concat(first, first), blocks);
        }

        // Without alpha, a copy wins above lambda 2 x 16 x (8^2 + 4^2 + 8^2) / 15 = 307.2.
        [TestCase(false, 307, false)]
        [TestCase(false, 308, true)]
        // With alpha, the own bytes err 16 x 255^2, so even lambda 1 swaps them.
        [TestCase(true, 1, true)]
        public void Apply_OpaqueNearBlack_SelectorThreeIsWeighedAsTheBlackItShows(bool hasAlpha, int lambda, bool copies)
        {
            // 0x0821 is red 8, green 4 and blue 8.
            byte[] nearBlack = Block(0x0821, 0, 0);
            // Selector 3 is transparent black, which an opaque texture shows as black.
            byte[] selectorThree = Block(0x0000, 0x0001, 0xFFFFFFFF);
            byte[] blocks = Concat(nearBlack, selectorThree);
            byte[] pixels = Concat(Pixels(8, 4, 8, Opaque), Pixels(0, 0, 0, Opaque));

            int changed = Apply(blocks, pixels, lambda, hasAlpha);

            CollectionAssert.AreEqual(Concat(nearBlack, copies ? nearBlack : selectorThree), blocks);
            Assert.AreEqual(copies ? 1 : 0, changed);
        }

        [TestCase(1, false)]
        [TestCase(16, false)]
        [TestCase(128, false)]
        [TestCase(16, true)]
        public void Apply_SyntheticFrame_EveryBlockIsAnEarlierBlocksBytesAndStaysInTheErrorBound(int lambda, bool hasAlpha)
        {
            // Each block must end with its own bytes or an earlier block's, to stay valid BC1.
            const int Count = 300;
            Random random = new Random(lambda);
            byte[] own = new byte[Count * 8];
            byte[] pixels = new byte[Count * 64];
            for (int i = 0; i < Count; i++)
            {
                // A few colors repeat in both BC1 modes, so copies find close blocks.
                int color0 = random.Next(4) * 0x2104 + random.Next(2);
                int color1 = random.Next(4) * 0x0841;
                Put(own, i * 8, Block(color0, color1, (uint)random.Next() << 1 ^ (uint)random.Next()));

                byte[] decoded = Decode(Slice(own, i * 8, 8));
                // The decoded pixel, plus noise of up to 12 per color channel.
                for (int p = 0; p < 64; p++)
                {
                    pixels[i * 64 + p] = p % 4 == 3 ? decoded[p] : (byte)Math.Clamp(decoded[p] + random.Next(-12, 13), 0, 255);
                }
            }

            byte[] blocks = (byte[])own.Clone();
            int changed = Apply(blocks, pixels, lambda, hasAlpha);

            int differing = 0;
            for (int i = 0; i < Count; i++)
            {
                byte[] final = Slice(blocks, i * 8, 8);
                byte[] original = Slice(own, i * 8, 8);
                bool isOwn = Equal(final, original);
                if (!isOwn)
                    differing++;

                // Use the final bytes of the earlier blocks, because a copy takes those.
                bool isEarlier = false;
                for (int from = Math.Max(0, i - 64); from < i && !isOwn && !isEarlier; from++)
                {
                    isEarlier = Equal(final, Slice(blocks, from * 8, 8));
                }

                Assert.IsTrue(isOwn || isEarlier, $"block {i} holds bytes no block within 64 before it holds");

                int newError = Error(Decode(final), Slice(pixels, i * 64, 64), hasAlpha);
                int ownError = Error(Decode(original), Slice(pixels, i * 64, 64), hasAlpha);
                // A copy saves at most 15 x lambda, so twice the error can't grow by more.
                Assert.Less(2 * newError, 2 * ownError + 15 * lambda, $"block {i}");
            }

            Assert.AreEqual(differing, changed);
            Assert.Greater(changed, 0, "the frame should give the pass something to copy");
        }

        [Test]
        public void CopyBlockPixels_TakesEachSlotsFourRowsInOrder()
        {
            // 2 blocks wide, 32 bytes per row, and each byte holds its own index.
            FrameVideoChunk chunk = new FrameVideoChunk { pixels = new byte[256], width = 8, height = 8, blockCount = 4 };
            for (int i = 0; i < 256; i++)
            {
                chunk.pixels[i] = (byte)i;
            }

            byte[] destination = new byte[70];
            FrameVideoBlockPacker.CopyBlockPixels(chunk, 3, 1, destination, 6);

            // Slot 3 is column 1 of block row 1: 4 x 32 + 16 = 144.
            for (int row = 0; row < 4; row++)
            {
                for (int i = 0; i < 16; i++)
                {
                    Assert.AreEqual(144 + row * 32 + i, destination[6 + row * 16 + i], $"row {row}, byte {i}");
                }
            }
        }

        static int Apply(byte[] blocks, byte[] pixels, int lambda, bool hasAlpha = false)
        {
            byte[] scratch = new byte[FrameVideoBc1Rdo.ScratchBytes];
            fixed (byte* blockPointer = blocks)
            fixed (byte* pixelPointer = pixels)
            fixed (byte* scratchPointer = scratch)
            {
                return FrameVideoBc1Rdo.Apply(blockPointer, pixelPointer, blocks.Length / 8, lambda, hasAlpha ? 1 : 0, scratchPointer);
            }
        }

        static byte[] Decode(byte[] block)
        {
            byte[] rgba = new byte[64];
            fixed (byte* blockPointer = block)
            fixed (byte* rgbaPointer = rgba)
            {
                FrameVideoBc1Rdo.Decode(blockPointer, rgbaPointer);
            }

            return rgba;
        }

        static int Error(byte[] a, byte[] b, bool hasAlpha)
        {
            int sum = 0;
            for (int i = 0; i < 64; i++)
            {
                if (!hasAlpha && i % 4 == 3)
                    continue;

                int difference = a[i] - b[i];
                sum += difference * difference;
            }

            return sum;
        }

        static byte[] Block(int color0, int color1, uint selectors)
        {
            return new[]
            {
                (byte)color0, (byte)(color0 >> 8), (byte)color1, (byte)(color1 >> 8),
                (byte)selectors, (byte)(selectors >> 8), (byte)(selectors >> 16), (byte)(selectors >> 24),
            };
        }

        static byte[] Red(int red5)
        {
            return Block(red5 << 11, 0, 0);
        }

        static byte[] RedPixels(int red, int alpha)
        {
            return Pixels(red, 0, 0, alpha);
        }

        static byte[] Pixels(int red, int green, int blue, int alpha)
        {
            byte[] pixels = new byte[64];
            for (int p = 0; p < 16; p++)
            {
                pixels[p * 4] = (byte)red;
                pixels[p * 4 + 1] = (byte)green;
                pixels[p * 4 + 2] = (byte)blue;
                pixels[p * 4 + 3] = (byte)alpha;
            }

            return pixels;
        }

        static void AssertPixel(byte[] rgba, int pixel, int red, int green, int blue, int alpha)
        {
            CollectionAssert.AreEqual(new[] { (byte)red, (byte)green, (byte)blue, (byte)alpha }, Slice(rgba, pixel * 4, 4), $"pixel {pixel}");
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] result = new byte[a.Length + b.Length];
            a.CopyTo(result, 0);
            b.CopyTo(result, a.Length);
            return result;
        }

        static void Put(byte[] destination, int offset, byte[] source)
        {
            source.CopyTo(destination, offset);
        }

        static byte[] Slice(byte[] source, int offset, int count)
        {
            byte[] result = new byte[count];
            Array.Copy(source, offset, result, 0, count);
            return result;
        }

        static bool Equal(byte[] a, byte[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }

            return true;
        }
    }
}
