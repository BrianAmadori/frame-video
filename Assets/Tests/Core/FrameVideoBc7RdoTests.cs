using System;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// The BC7 rate-distortion pass. The tests use solid mode 6 blocks: both endpoints equal and every index 0, so all 16 pixels decode to
    /// endpoint 0, whose channels are (value7 &lt;&lt; 1) | P. An opaque block has a7 = 127 and P = 1, so alpha is 255 and red is 2 x r7 + 1,
    /// and green and blue at g7 = b7 = 0 decode to 1. A clear block has a7 = 0 and P = 0, so alpha is 0 and red is 2 x r7.
    /// The pass picks the least of 32 x error + lambda x half bytes, lambda in sixteenths: 32 half bytes for a block's own bytes,
    /// 1 to copy the block just before, 4 to copy one further back. At alpha 255 premultiplying changes nothing, so an opaque error is the plain one.
    /// </summary>
    public unsafe class FrameVideoBc7RdoTests
    {
        const int Opaque = 255;

        [Test]
        public void Apply_LambdaZero_LeavesEveryByteEvenWhenAnEarlierBlockIsCloser()
        {
            // Block 1's pixels are red 139, but its own bytes decode to 135 (r7 67): error 16 x 4^2 = 256. Block 0 decodes to 141 (r7 70): error 16 x 2^2 = 64.
            // The cost alone would copy block 0 even at lambda 0 (32 x 64 < 32 x 256), so only the early return keeps the bytes.
            byte[] blocks = Concat(OpaqueRed(70), OpaqueRed(67));
            byte[] pixels = Concat(Pixels(141, 1, 1, Opaque), Pixels(139, 1, 1, Opaque));
            byte[] before = (byte[])blocks.Clone();

            Assert.AreEqual(0, Apply(blocks, pixels, 0));
            CollectionAssert.AreEqual(before, blocks);

            // At lambda 1, copying block 0 costs 32 x 64 + 1 = 2,049 against 32 x 256 + 32 = 8,224 for its own bytes.
            Assert.AreEqual(1, Apply(blocks, pixels, 1));
            CollectionAssert.AreEqual(Concat(OpaqueRed(70), OpaqueRed(70)), blocks);
        }

        [TestCase(264, false)]
        [TestCase(265, true)]
        public void Apply_CopiesTheBlockBefore_OnlyWhenLambdaPaysForTheError(int lambda, bool copies)
        {
            // Block 1's own bytes decode to its pixels exactly, red 141: error 0, cost 32 x lambda. Block 0 decodes to red 137 (r7 68): error 16 x 4^2 = 256,
            // so copying it costs 32 x 256 + lambda. The copy wins when 8,192 + lambda < 32 x lambda, so when lambda > 8,192 / 31 = 264.3.
            byte[] blocks = Concat(OpaqueRed(68), OpaqueRed(70));
            byte[] pixels = Concat(Pixels(137, 1, 1, Opaque), Pixels(141, 1, 1, Opaque));

            Assert.AreEqual(copies ? 1 : 0, Apply(blocks, pixels, lambda));
            CollectionAssert.AreEqual(copies ? OpaqueRed(68) : OpaqueRed(70), Slice(blocks, 1));
        }

        [TestCase(63, true)]
        [TestCase(64, false)]
        public void Apply_CopiesABlockOnlyWithinTheWindowOf64(int fillers, bool copies)
        {
            // A source block decoding to red 141, then fillers that decode to opaque blue (1, 1, 255), far from the target, then the target:
            // pixels red 141, own bytes red 137, error 256. Copying the source costs 0 + 4 x 16 = 64 against 32 x 256 + 32 x 16 = 8,704.
            // With 63 fillers the source is 64 blocks back, inside the window. With 64 it is 65 back, outside it.
            byte[] filler = Solid(0, 0, 127, 127, 1);
            byte[] blocks = OpaqueRed(70);
            byte[] pixels = Pixels(141, 1, 1, Opaque);
            for (int i = 0; i < fillers; i++)
            {
                blocks = Concat(blocks, filler);
                pixels = Concat(pixels, Pixels(1, 1, 255, Opaque));
            }

            blocks = Concat(blocks, OpaqueRed(68));
            pixels = Concat(pixels, Pixels(141, 1, 1, Opaque));

            Assert.AreEqual(copies ? 1 : 0, Apply(blocks, pixels, 16));
            CollectionAssert.AreEqual(copies ? OpaqueRed(70) : OpaqueRed(68), Slice(blocks, fillers + 1));
        }

        [Test]
        public void Apply_ClearPixels_ColorDoesNotCount()
        {
            // Both blocks are clear. Block 0 decodes to red 200, alpha 0. Block 1's pixels are red 10, alpha 0, and its own bytes decode to exactly that.
            // Premultiplied, every channel of both is 0, so the copy's error is 0 and it costs 0 + 1 against 0 + 32 at lambda 1.
            // A straight error would be 16 x 190^2 = 577,600 and need lambda above 32 x 577,600 / 31 = 596,232.
            byte[] blocks = Concat(Solid(100, 0, 0, 0, 0), Solid(5, 0, 0, 0, 0));
            byte[] pixels = Concat(Pixels(200, 0, 0, 0), Pixels(10, 0, 0, 0));

            Assert.AreEqual(1, Apply(blocks, pixels, 1));
            CollectionAssert.AreEqual(Solid(100, 0, 0, 0, 0), Slice(blocks, 1));
        }

        [Test]
        public void Premultiply_RoundsAndKeepsAlpha()
        {
            // (200 x 128 + 127) / 255 = 25,727 / 255 = 100 and (202 x 128 + 127) / 255 = 25,983 / 255 = 101, so the two pixels' error is 1^2 = 1, not 2^2 = 4.
            // Alpha 255 leaves 77 as it is: (77 x 255 + 127) / 255 = 77. Alpha 0 makes 99 into 0.
            byte[] rgba = new byte[64];
            SetPixel(rgba, 0, 200, 0, 0, 128);
            SetPixel(rgba, 1, 202, 0, 0, 128);
            SetPixel(rgba, 2, 77, 77, 77, 255);
            SetPixel(rgba, 3, 99, 99, 99, 0);
            byte[] result = new byte[64];

            fixed (byte* from = rgba)
            fixed (byte* to = result)
            {
                FrameVideoBc7Rdo.Premultiply(from, to);
            }

            CollectionAssert.AreEqual(new byte[] { 100, 0, 0, 128, 101, 0, 0, 128, 77, 77, 77, 255, 0, 0, 0, 0 }, Slice(result, 0));
        }

        [Test]
        public void Apply_AlphaGuard_OpaqueNeverTakesClear()
        {
            // Block 1's pixels are black at alpha 1, nearly clear, and its own bytes decode to (1, 1, 1, 255). Premultiplied, the target is (0, 0, 0, 1),
            // so its own error is 16 x (3 x 1 + 254^2) = 1,032,304. Block 0 decodes clear, (0, 0, 0, 0), only 16 x 1^2 = 16 away.
            // The cost would copy it at any lambda, but a clear block never stands in for an opaque one.
            byte[] blocks = Concat(Solid(0, 0, 0, 0, 0), Solid(0, 0, 0, 127, 1));
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, 1));
            byte[] before = (byte[])blocks.Clone();

            Assert.AreEqual(0, Apply(blocks, pixels, 1000000));
            CollectionAssert.AreEqual(before, blocks);
        }

        [Test]
        public void Apply_AlphaGuard_ClearNeverTakesOpaque()
        {
            // Block 1's pixels are white at alpha 254, premultiplied (254, 254, 254, 254), and its own bytes decode clear: error 16 x 4 x 254^2 = 4,129,024.
            // Block 0 decodes to opaque white, 16 x 4 x 1^2 = 64 away. The cost would copy it, but an opaque block never fills a clear one.
            byte[] blocks = Concat(Solid(127, 127, 127, 127, 1), Solid(0, 0, 0, 0, 0));
            byte[] pixels = Concat(Pixels(255, 255, 255, 255), Pixels(255, 255, 255, 254));
            byte[] before = (byte[])blocks.Clone();

            Assert.AreEqual(0, Apply(blocks, pixels, 1000000));
            CollectionAssert.AreEqual(before, blocks);
        }

        [Test]
        public void Apply_ReservedBlockInTheWindow_IsNeverTakenEvenByAClearBlock()
        {
            // Block 0 is 16 zero bytes, the reserved mode, which decodes to (0, 0, 0, 0). Block 1 is clear, decodes to (0, 0, 0, 0) too, and its pixels are
            // (0, 0, 0, 0), so the copy's error is 0 and it would cost 1 against 32. The reserved mode is never taken, whatever it decodes to.
            byte[] blocks = Concat(new byte[16], Solid(0, 0, 0, 0, 0));
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, 0));
            byte[] before = (byte[])blocks.Clone();

            Assert.AreEqual(0, Apply(blocks, pixels, 1000));
            CollectionAssert.AreEqual(before, blocks);
        }

        [TestCase(16)]
        [TestCase(256)]
        [TestCase(2048)]
        public void Apply_SyntheticFrame_EveryBlockIsAnEarlierBlocksBytesAndStaysInTheErrorBound(int lambda)
        {
            // Random solid opaque blocks, each pixel within a few levels of its decode. After the pass each block holds its own bytes or those an earlier block
            // in the window holds by then. The cost rule, 32 x error + lambda x half bytes against 32 x own error + 32 x lambda, keeps each block's error
            // at most 31 x lambda / 32 above its own.
            const int count = 400;
            var random = new Random(lambda);
            byte[] blocks = new byte[count * 16];
            byte[] pixels = new byte[count * 64];
            for (int block = 0; block < count; block++)
            {
                int r7 = random.Next(20, 24);
                int g7 = random.Next(40, 43);
                Buffer.BlockCopy(Solid(r7, g7, 0, 127, 1), 0, blocks, block * 16, 16);
                for (int pixel = 0; pixel < 16; pixel++)
                {
                    SetPixel(pixels, block * 16 + pixel, 2 * r7 + 1 + random.Next(-3, 4), 2 * g7 + 1 + random.Next(-3, 4), 1, Opaque);
                }
            }

            byte[] original = (byte[])blocks.Clone();
            Apply(blocks, pixels, lambda);

            for (int block = 0; block < count; block++)
            {
                byte[] bytes = Slice(blocks, block);
                bool isOwn = bytes.AsSpan().SequenceEqual(Slice(original, block));
                bool isEarlier = false;
                for (int from = Math.Max(0, block - FrameVideoBc7Rdo.Window); from < block && !isEarlier; from++)
                {
                    isEarlier = bytes.AsSpan().SequenceEqual(Slice(blocks, from));
                }

                Assert.IsTrue(isOwn || isEarlier, $"block {block}");
                Assert.LessOrEqual(ErrorOf(bytes, pixels, block), ErrorOf(Slice(original, block), pixels, block) + 31 * lambda / 32, $"block {block}");
            }
        }

        [TestCase(-3, 0)]
        [TestCase(0, 0)]
        [TestCase(1, 1)]
        [TestCase(16, 16)]
        [TestCase(31, 31)]
        public void LambdaOf_IsTheStrengthInSixteenths(int strength, int lambda)
        {
            // Every strength is its own step: strength 16 is lambda 1, strength 1 is a sixteenth, and 31 doesn't round down to 16.
            Assert.AreEqual(lambda, FrameVideoBc7Rdo.LambdaOf(strength));
        }

        /// <summary>A mode 6 block whose endpoints are both (r7, g7, b7, a7) with P-bits p, and whose indices are all 0.</summary>
        static byte[] Solid(int r7, int g7, int b7, int a7, int p)
        {
            byte[] block = new byte[16];
            block[0] = 0x40;
            int position = 7;
            foreach (int value in new[] { r7, r7, g7, g7, b7, b7, a7, a7 })
            {
                SetBits(block, ref position, 7, value);
            }

            SetBits(block, ref position, 1, p);
            SetBits(block, ref position, 1, p);
            return block;
        }

        static byte[] OpaqueRed(int r7)
        {
            return Solid(r7, 0, 0, 127, 1);
        }

        static void SetBits(byte[] block, ref int position, int count, int value)
        {
            for (int bit = 0; bit < count; bit++, position++)
            {
                if ((value >> bit & 1) != 0)
                    block[position >> 3] |= (byte)(1 << (position & 7));
            }
        }

        static byte[] Pixels(int red, int green, int blue, int alpha)
        {
            byte[] rgba = new byte[64];
            for (int pixel = 0; pixel < 16; pixel++)
            {
                SetPixel(rgba, pixel, red, green, blue, alpha);
            }

            return rgba;
        }

        static void SetPixel(byte[] rgba, int pixel, int red, int green, int blue, int alpha)
        {
            rgba[pixel * 4] = (byte)red;
            rgba[pixel * 4 + 1] = (byte)green;
            rgba[pixel * 4 + 2] = (byte)blue;
            rgba[pixel * 4 + 3] = (byte)alpha;
        }

        static int ErrorOf(byte[] block, byte[] pixels, int index)
        {
            byte[] decoded = new byte[64];
            byte[] premultiplied = new byte[64];
            byte[] target = new byte[64];
            fixed (byte* blockPointer = block)
            fixed (byte* decodedPointer = decoded)
            fixed (byte* premultipliedPointer = premultiplied)
            fixed (byte* pixelPointer = pixels)
            fixed (byte* targetPointer = target)
            {
                FrameVideoBc7Decoder.Decode(blockPointer, decodedPointer);
                FrameVideoBc7Rdo.Premultiply(decodedPointer, premultipliedPointer);
                FrameVideoBc7Rdo.Premultiply(pixelPointer + index * 64, targetPointer);
                return FrameVideoBc7Rdo.Error(premultipliedPointer, targetPointer);
            }
        }

        static int Apply(byte[] blocks, byte[] pixels, int lambda)
        {
            byte[] scratch = new byte[FrameVideoBc7Rdo.ScratchBytes];
            fixed (byte* blockPointer = blocks)
            fixed (byte* pixelPointer = pixels)
            fixed (byte* scratchPointer = scratch)
            {
                return FrameVideoBc7Rdo.Apply(blockPointer, pixelPointer, blocks.Length / 16, lambda, scratchPointer);
            }
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] result = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, result, 0, a.Length);
            Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
            return result;
        }

        static byte[] Slice(byte[] bytes, int block)
        {
            byte[] slice = new byte[16];
            Buffer.BlockCopy(bytes, block * 16, slice, 0, 16);
            return slice;
        }
    }
}
