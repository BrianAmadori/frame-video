using System;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// The BC1 rate-distortion pass. Most tests use solid blocks: color 0 = red r5 in 5:6:5 (r5 &lt;&lt; 11), color 1 = 0, every selector 0,
    /// so all 16 pixels decode to red r5 &lt;&lt; 3 | r5 &gt;&gt; 2, opaque. r5 16 is red 132, r5 17 is red 140.
    /// The pass picks the least of 2 x error + lambda x half bytes: 16 for a block's own bytes, 1 to copy the block just before, 4 to copy one further back.
    /// </summary>
    public unsafe class FrameVideoBc1RdoTests
    {
        const int Opaque = 255;

        [Test]
        public void Decode_FourColorMode_MixesThirdsAndIsOpaque()
        {
            // Color 0 = 0xF800 (red 255) is above color 1 = 0x001F (blue 255). Selectors 0, 1, 2, 3 repeat: 0b11100100 per 4 pixels.
            // Color 2 = (2 x 255 + 0 + 1) / 3 = 170 red and (0 + 255 + 1) / 3 = 85 blue. Color 3 is the mirror: 85 red, 170 blue.
            byte[] block = Block(0xF800, 0x001F, 0xE4E4E4E4);
            byte[] rgba = Decode(block);

            AssertPixel(rgba, 0, 255, 0, 0, Opaque);
            AssertPixel(rgba, 1, 0, 0, 255, Opaque);
            AssertPixel(rgba, 2, 170, 0, 85, Opaque);
            AssertPixel(rgba, 3, 85, 0, 170, Opaque);
            AssertPixel(rgba, 15, 85, 0, 170, Opaque);
        }

        [Test]
        public void Decode_ThreeColorMode_MixesHalfAndColorThreeIsTransparentBlack()
        {
            // Color 0 = 0x001F is not above color 1 = 0xF800, so color 2 = (255 + 0 + 1) / 2 = 128 for red and blue, and color 3 is 0, 0, 0, 0.
            byte[] block = Block(0x001F, 0xF800, 0xE4E4E4E4);
            byte[] rgba = Decode(block);

            AssertPixel(rgba, 0, 0, 0, 255, Opaque);
            AssertPixel(rgba, 1, 255, 0, 0, Opaque);
            AssertPixel(rgba, 2, 128, 0, 128, Opaque);
            AssertPixel(rgba, 3, 0, 0, 0, 0);
        }

        [Test]
        public void Apply_LambdaZero_LeavesEveryByteEvenWhenAnEarlierBlockIsCloser()
        {
            // Block 1's pixels are red 138, but its own bytes decode to 132: error 16 x 6^2 = 576. Block 0's bytes decode to 140: error 16 x 2^2 = 64.
            // The cost alone would copy block 0 even at lambda 0 (2 x 64 + 0 < 2 x 576 + 0), so only the early return keeps the bytes.
            byte[] blocks = Concat(Red(17), Red(16));
            byte[] pixels = Concat(RedPixels(140, Opaque), RedPixels(138, Opaque));
            byte[] before = (byte[])blocks.Clone();

            Assert.AreEqual(0, Apply(blocks, pixels, 0));
            CollectionAssert.AreEqual(before, blocks);

            // At lambda 1, copying block 0 costs 2 x 64 + 1 = 129 against 2 x 576 + 16 = 1168 for its own bytes.
            Assert.AreEqual(1, Apply(blocks, pixels, 1));
            CollectionAssert.AreEqual(Concat(Red(17), Red(17)), blocks);
        }

        [TestCase(136, false)]
        [TestCase(137, true)]
        public void Apply_CopiesTheBlockBefore_OnlyWhenLambdaPaysForTheError(int lambda, bool copies)
        {
            // Block 1 is red 140 and its own bytes are exact: cost 0 + 16 x lambda. Copying block 0 (red 132) errs 16 x 8^2 = 1024: cost 2048 + lambda.
            // The copy wins when 2048 + lambda < 16 x lambda, so above lambda 2048 / 15 = 136.5.
            byte[] blocks = Concat(Red(16), Red(17));
            byte[] pixels = Concat(RedPixels(132, Opaque), RedPixels(140, Opaque));

            int changed = Apply(blocks, pixels, lambda);

            byte[] expected = copies ? Concat(Red(16), Red(16)) : Concat(Red(16), Red(17));
            CollectionAssert.AreEqual(expected, blocks);
            Assert.AreEqual(copies ? 1 : 0, changed);
        }

        [TestCase(63, true)]
        [TestCase(64, false)]
        public void Apply_CopiesABlockOnlyWithinTheWindowOf64(int fillers, bool copies)
        {
            // Block 0 is red 132. Green fillers follow, then a red 140 block, 1 + fillers blocks after block 0.
            // With 63 fillers block 0 is 64 back, inside the window: copying it costs 2 x 1024 + 4 x 1000 = 6048, under 16 x 1000 for its own bytes.
            // With 64 it's 65 back. A green filler errs 16 x (140^2 + 255^2) per pixel set, far too much, so the block keeps its bytes.
            int count = fillers + 2;
            byte[] blocks = new byte[count * 8];
            byte[] pixels = new byte[count * 64];
            Put(blocks, 0, Red(16));
            Put(pixels, 0, RedPixels(132, Opaque));
            for (int i = 1; i <= fillers; i++)
            {
                Put(blocks, i * 8, Block(63 << 5, 0, 0));
                Put(pixels, i * 64, Pixels(0, 255, 0, Opaque));
            }

            Put(blocks, (count - 1) * 8, Red(17));
            Put(pixels, (count - 1) * 64, RedPixels(140, Opaque));

            Apply(blocks, pixels, 1000);

            byte[] last = new byte[8];
            Array.Copy(blocks, (count - 1) * 8, last, 0, 8);
            CollectionAssert.AreEqual(copies ? Red(16) : Red(17), last);
        }

        [Test]
        public void Apply_WithAlpha_OpaqueBlockNeverTakesATransparentBlock()
        {
            // Block 0 is in 3-color mode (color 0 = 0 is not above color 1 = 1) with every selector 3: transparent black, as are its pixels.
            // Block 1's pixels are opaque black, and its own bytes (both colors 0, selectors 0) decode to opaque black: error 0.
            // Red, green and blue match, so only alpha tells them apart: copying errs 16 x 255^2 = 1,040,400, and would need lambda above 2 x 1,040,400 / 15.
            byte[] transparent = Block(0x0000, 0x0001, 0xFFFFFFFF);
            byte[] opaqueBlack = Block(0x0000, 0x0000, 0);
            byte[] blocks = Concat(transparent, opaqueBlack);
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, Opaque));

            Assert.AreEqual(0, Apply(blocks, pixels, 100000, true));
            CollectionAssert.AreEqual(Concat(transparent, opaqueBlack), blocks);
        }

        [Test]
        public void Apply_WithAlpha_TransparentBlockNeverTakesAnOpaqueBlock()
        {
            // The mirror of the test above: the opaque block comes first, and the transparent block after it keeps its own bytes.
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
            // Two different 3-color blocks that both decode to transparent black: error 0 either way, and a copy costs 1 half byte against 16.
            byte[] first = Block(0x0000, 0x0001, 0xFFFFFFFF);
            byte[] second = Block(0x0000, 0x0002, 0xFFFFFFFF);
            byte[] blocks = Concat(first, second);
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, 0));

            Assert.AreEqual(1, Apply(blocks, pixels, 1, true));
            CollectionAssert.AreEqual(Concat(first, first), blocks);
        }

        [TestCase(false, 307, false)]
        [TestCase(false, 308, true)]
        [TestCase(true, 1, true)]
        public void Apply_OpaqueNearBlack_SelectorThreeIsWeighedAsTheBlackItShows(bool hasAlpha, int lambda, bool copies)
        {
            // An opaque frame of near-black blocks. Block 0 is red 8, green 4, blue 8 (5:6:5 0x0821, selectors 0), its pixels the same.
            // Block 1's pixels are opaque black, and its own bytes are in 3-color mode with every selector 3: transparent black, black on an opaque texture.
            // Opaque video, alpha left out: its own bytes err 0, and copying block 0 errs 16 x (8^2 + 4^2 + 8^2) = 2,304.
            // The copy wins only when 2 x 2,304 + lambda < 16 x lambda, above lambda 4,608 / 15 = 307.2, for its color alone.
            // With alpha, its own bytes would err 16 x 255^2 = 1,040,400, so even lambda 1 would swap it, for its alpha alone.
            byte[] nearBlack = Block(0x0821, 0, 0);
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
            // Random BC1 blocks in both modes, each pixel its block's decode plus noise of up to 12 per channel, alpha left as decoded.
            // A block keeps its own bytes, or takes the bytes a block up to 64 before it holds once the pass is done with it, so the frame stays valid BC1.
            // A block changes only when 2 x new error + lambda x 1 or 4 < 2 x own error + lambda x 16, so its error grows by less than 15 / 2 x lambda.
            const int Count = 300;
            Random random = new Random(lambda);
            byte[] own = new byte[Count * 8];
            byte[] pixels = new byte[Count * 64];
            for (int i = 0; i < Count; i++)
            {
                // A few colors repeat, so copies find close blocks.
                int color0 = random.Next(4) * 0x2104 + random.Next(2);
                int color1 = random.Next(4) * 0x0841;
                Put(own, i * 8, Block(color0, color1, (uint)random.Next() << 1 ^ (uint)random.Next()));

                byte[] decoded = Decode(Slice(own, i * 8, 8));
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

                bool isEarlier = false;
                for (int from = Math.Max(0, i - 64); from < i && !isOwn && !isEarlier; from++)
                {
                    isEarlier = Equal(final, Slice(blocks, from * 8, 8));
                }

                Assert.IsTrue(isOwn || isEarlier, $"block {i} holds bytes no block within 64 before it holds");

                int newError = Error(Decode(final), Slice(pixels, i * 64, 64), hasAlpha);
                int ownError = Error(Decode(original), Slice(pixels, i * 64, 64), hasAlpha);
                Assert.Less(2 * newError, 2 * ownError + 15 * lambda, $"block {i}");
            }

            Assert.AreEqual(differing, changed);
            Assert.Greater(changed, 0, "the frame should give the pass something to copy");
        }

        [Test]
        public void CopyBlockPixels_TakesEachSlotsFourRowsInOrder()
        {
            // An 8x8 chunk is 2 blocks wide, 32 bytes a row, and each pixel byte holds its own index. Slot 3 is column 1 of block row 1:
            // its rows start at 1 x 4 x 32 + 1 x 16 = 144, then 176, 208 and 240, 16 bytes each.
            FrameVideoChunk chunk = new FrameVideoChunk { pixels = new byte[256], width = 8, height = 8, blockCount = 4 };
            for (int i = 0; i < 256; i++)
            {
                chunk.pixels[i] = (byte)i;
            }

            byte[] destination = new byte[70];
            FrameVideoBlockPacker.CopyBlockPixels(chunk, 3, 1, destination, 6);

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
