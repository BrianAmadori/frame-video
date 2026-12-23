using System;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Tests the BC7 rate-distortion pass on solid mode 6 blocks. Both endpoints are equal and every index is 0, so all 16 pixels decode to endpoint 0,
    /// whose channels are (value7 &lt;&lt; 1) | P. An opaque block has a7 = 127 and P = 1, so alpha is 255, red is 2 x r7 + 1, and green and blue at 0 decode to 1.
    /// A clear block has a7 = 0 and P = 0, so alpha is 0 and red is 2 x r7.
    /// The pass picks the least of 32 x error + lambda x half bytes, with lambda in sixteenths. A block's own bytes are 32 half bytes,
    /// a copy of the block just before is 1, and a copy further back is 4. Premultiplying changes nothing at alpha 255, so an opaque error is the plain one.
    /// </summary>
    public unsafe class FrameVideoBc7RdoTests
    {
        const int Opaque = 255;

        [Test]
        public void Apply_LambdaZero_LeavesEveryByteEvenWhenAnEarlierBlockIsCloser()
        {
            // Block 1's own bytes are 16 x 4^2 = 256 off its pixels, and block 0's bytes only 16 x 2^2 = 64.
            byte[] blocks = Concat(OpaqueRed(70), OpaqueRed(67));
            byte[] pixels = Concat(Pixels(141, 1, 1, Opaque), Pixels(139, 1, 1, Opaque));
            byte[] before = (byte[])blocks.Clone();

            // Only the early return keeps the bytes, because 32 x 64 < 32 x 256.
            Assert.AreEqual(0, Apply(blocks, pixels, 0));
            CollectionAssert.AreEqual(before, blocks);

            // Copying block 0 costs 32 x 64 + 1 = 2,049 against 8,224.
            Assert.AreEqual(1, Apply(blocks, pixels, 1));
            CollectionAssert.AreEqual(Concat(OpaqueRed(70), OpaqueRed(70)), blocks);
        }

        [TestCase(264, false)]
        [TestCase(265, true)]
        public void Apply_CopiesTheBlockBefore_OnlyWhenLambdaPaysForTheError(int lambda, bool copies)
        {
            // Block 1 decodes exactly, and copying block 0 adds an error of 16 x 4^2 = 256.
            byte[] blocks = Concat(OpaqueRed(68), OpaqueRed(70));
            byte[] pixels = Concat(Pixels(137, 1, 1, Opaque), Pixels(141, 1, 1, Opaque));

            // The copy wins when 32 x 256 + lambda < 32 x lambda, so above lambda 264.3.
            Assert.AreEqual(copies ? 1 : 0, Apply(blocks, pixels, lambda));
            CollectionAssert.AreEqual(copies ? OpaqueRed(68) : OpaqueRed(70), Slice(blocks, 1));
        }

        [TestCase(63, true)]
        [TestCase(64, false)]
        public void Apply_CopiesABlockOnlyWithinTheWindowOf64(int fillers, bool copies)
        {
            // The fillers decode to opaque blue, far from the target.
            byte[] filler = Solid(0, 0, 127, 127, 1);
            byte[] blocks = OpaqueRed(70);
            byte[] pixels = Pixels(141, 1, 1, Opaque);
            for (int i = 0; i < fillers; i++)
            {
                blocks = Concat(blocks, filler);
                pixels = Concat(pixels, Pixels(1, 1, 255, Opaque));
            }

            // The target is 256 off on its own, so copying the source wins easily: 64 against 8,704.
            blocks = Concat(blocks, OpaqueRed(68));
            pixels = Concat(pixels, Pixels(141, 1, 1, Opaque));

            // With 63 fillers the source is 64 blocks back, the last one in the window.
            Assert.AreEqual(copies ? 1 : 0, Apply(blocks, pixels, 16));
            CollectionAssert.AreEqual(copies ? OpaqueRed(70) : OpaqueRed(68), Slice(blocks, fillers + 1));
        }

        [Test]
        public void Apply_ClearPixels_ColorDoesNotCount()
        {
            // Both blocks are clear, so every premultiplied channel is 0 and the copy's error is 0.
            byte[] blocks = Concat(Solid(100, 0, 0, 0, 0), Solid(5, 0, 0, 0, 0));
            byte[] pixels = Concat(Pixels(200, 0, 0, 0), Pixels(10, 0, 0, 0));

            // A straight error of 16 x 190^2 would need lambda above 596,232.
            Assert.AreEqual(1, Apply(blocks, pixels, 1));
            CollectionAssert.AreEqual(Solid(100, 0, 0, 0, 0), Slice(blocks, 1));
        }

        [Test]
        public void Premultiply_RoundsAndKeepsAlpha()
        {
            // 200 and 202 at alpha 128 become 100 and 101, so their error is 1, not 4.
            byte[] rgba = new byte[64];
            SetPixel(rgba, 0, 200, 0, 0, 128);
            SetPixel(rgba, 1, 202, 0, 0, 128);
            // Alpha 255 keeps 77 as it is, and alpha 0 makes 99 into 0.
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
            // Block 1 is nearly clear, so its own opaque decode is 1,032,304 off, and clear block 0 only 16.
            byte[] blocks = Concat(Solid(0, 0, 0, 0, 0), Solid(0, 0, 0, 127, 1));
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, 1));
            byte[] before = (byte[])blocks.Clone();

            // The cost would copy it at any lambda, but a clear block never stands in for an opaque one.
            Assert.AreEqual(0, Apply(blocks, pixels, 1000000));
            CollectionAssert.AreEqual(before, blocks);
        }

        [Test]
        public void Apply_AlphaGuard_ClearNeverTakesOpaque()
        {
            // Block 1's own bytes decode clear, 4,129,024 off, and opaque white block 0 only 64.
            byte[] blocks = Concat(Solid(127, 127, 127, 127, 1), Solid(0, 0, 0, 0, 0));
            byte[] pixels = Concat(Pixels(255, 255, 255, 255), Pixels(255, 255, 255, 254));
            byte[] before = (byte[])blocks.Clone();

            // The cost would copy it, but an opaque block never fills a clear one.
            Assert.AreEqual(0, Apply(blocks, pixels, 1000000));
            CollectionAssert.AreEqual(before, blocks);
        }

        [Test]
        public void Apply_ReservedBlockInTheWindow_IsNeverTakenEvenByAClearBlock()
        {
            // Block 0 is the reserved mode, and clear block 1 decodes to the same pixels.
            byte[] blocks = Concat(new byte[16], Solid(0, 0, 0, 0, 0));
            byte[] pixels = Concat(Pixels(0, 0, 0, 0), Pixels(0, 0, 0, 0));
            byte[] before = (byte[])blocks.Clone();

            // The copy would cost 1 against 32, but the reserved mode is never taken.
            Assert.AreEqual(0, Apply(blocks, pixels, 1000));
            CollectionAssert.AreEqual(before, blocks);
        }

        [TestCase(16)]
        [TestCase(256)]
        [TestCase(2048)]
        public void Apply_SyntheticFrame_EveryBlockIsAnEarlierBlocksBytesAndStaysInTheErrorBound(int lambda)
        {
            // Random solid opaque blocks, each pixel within a few levels of its decode.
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

            // Each block holds its own bytes, or those of an earlier block in the window.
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
                // The cost rule keeps each block's error at most 31 x lambda / 32 above its own.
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

        /// <summary>Returns a mode 6 block whose endpoints are both (r7, g7, b7, a7) with P-bits p, and whose indices are all 0.</summary>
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
