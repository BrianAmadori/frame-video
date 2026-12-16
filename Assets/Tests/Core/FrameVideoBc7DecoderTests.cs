using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// The BC7 decoder. Mode 6 is worked out by hand: one subset, 7-bit endpoints with one P-bit per endpoint, and 4-bit indices.
    /// Bits count from bit 0 of byte 0. Bits 0 to 6 hold the mode (byte 0 is 0x40), then R0, R1, G0, G1, B0, B1, A0, A1 at 7 bits each from bit 7,
    /// P0 at bit 63 and P1 at bit 64, pixel 0's 3-bit index at bits 65 to 67, and pixels 1 to 15 at 4 bits each from bit 68.
    /// An endpoint channel is (value7 &lt;&lt; 1) | P, which is already 8 bits.
    /// </summary>
    public unsafe class FrameVideoBc7DecoderTests
    {
        [Test]
        public void Decode_Mode6_PBitsOnly()
        {
            // Every 7-bit field is 0, and P0 (the top bit of byte 7) and P1 (the low bit of byte 8) are 1, so every channel is (0 << 1) | 1 = 1.
            byte[] block = Bytes(0x40, 0, 0, 0, 0, 0, 0, 0x80, 0x01, 0, 0, 0, 0, 0, 0, 0);

            Assert.IsTrue(Decode(block, out byte[] rgba));
            for (int pixel = 0; pixel < 16; pixel++)
            {
                AssertPixel(rgba, pixel, 1, 1, 1, 1);
            }
        }

        [Test]
        public void Decode_Mode6_RedEndpoint()
        {
            // Bits 7 to 20 are set, so R0 = R1 = 127, and every other field is 0, P-bits included. Red is (127 << 1) | 0 = 254.
            byte[] block = Bytes(0xC0, 0xFF, 0x1F, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

            Assert.IsTrue(Decode(block, out byte[] rgba));
            for (int pixel = 0; pixel < 16; pixel++)
            {
                AssertPixel(rgba, pixel, 254, 0, 0, 0);
            }
        }

        [Test]
        public void Decode_Mode6_Interpolates()
        {
            // R0 = 0 and R1 = 127 (bits 14 to 20), so red runs from 0 to 254. Pixel 1's index is 8 (bit 71, the top bit of byte 8), whose weight is 34.
            // Pixel 0 has index 0: ((64 - 0) x 0 + 0 x 254 + 32) >> 6 = 0. Pixel 1: (30 x 0 + 34 x 254 + 32) >> 6 = 8668 >> 6 = 135.
            byte[] block = Bytes(0x40, 0xC0, 0x1F, 0, 0, 0, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0);

            Assert.IsTrue(Decode(block, out byte[] rgba));
            AssertPixel(rgba, 0, 0, 0, 0, 0);
            AssertPixel(rgba, 1, 135, 0, 0, 0);
            for (int pixel = 2; pixel < 16; pixel++)
            {
                AssertPixel(rgba, pixel, 0, 0, 0, 0);
            }
        }

        [Test]
        public void Decode_EmptyBlock_IsTransparentBlack()
        {
            // The block the bake writes for unstored blocks: mode 6 with every endpoint, P-bit and index 0, so every channel is (0 << 1) | 0 = 0.
            byte[] block = FrameVideoBlockFormat.Bc7.EmptyBlock();

            Assert.IsTrue(Decode(block, out byte[] rgba));
            for (int pixel = 0; pixel < 16; pixel++)
            {
                AssertPixel(rgba, pixel, 0, 0, 0, 0);
            }
        }

        [Test]
        public void Decode_ReservedMode_ReturnsFalseAndTransparentBlack()
        {
            // A first byte of 0 has no mode bit, so it names the reserved mode 8. The output starts filled, to show the decoder clears it.
            byte[] block = new byte[16];
            byte[] rgba = new byte[64];
            for (int i = 0; i < rgba.Length; i++)
            {
                rgba[i] = 0xAB;
            }

            fixed (byte* blockPointer = block)
            fixed (byte* rgbaPointer = rgba)
            {
                Assert.IsFalse(FrameVideoBc7Decoder.Decode(blockPointer, rgbaPointer));
            }

            for (int pixel = 0; pixel < 16; pixel++)
            {
                AssertPixel(rgba, pixel, 0, 0, 0, 0);
            }
        }

        /// <summary>
        /// 1,024 pseudo-random blocks per mode, so every partition, rotation and index selection occurs. The checksums come from Pillow 12.2's
        /// independent BC7 decoder over the same blocks. The editor test checks the same thing against Unity's own decode.
        /// </summary>
        [TestCase(0, 0x3d763486u)]
        [TestCase(1, 0x3ab6170fu)]
        [TestCase(2, 0xd07b8528u)]
        [TestCase(3, 0xc773b68eu)]
        [TestCase(4, 0x09b7646fu)]
        [TestCase(5, 0x60c787d9u)]
        [TestCase(6, 0x91f1ff3fu)]
        [TestCase(7, 0xd1753609u)]
        public void Decode_RandomBlocks_MatchAReferenceDecoder(int mode, uint expectedChecksum)
        {
            const int BlocksPerMode = 1024;
            byte[] blocks = RandomBlocks(BlocksPerMode)[mode];
            byte[] rgba = new byte[BlocksPerMode * FrameVideoBc7Decoder.BlockPixelBytes];
            fixed (byte* blockPointer = blocks)
            fixed (byte* rgbaPointer = rgba)
            {
                for (int block = 0; block < BlocksPerMode; block++)
                {
                    Assert.IsTrue(FrameVideoBc7Decoder.Decode(blockPointer + block * FrameVideoBc7Decoder.BlockBytes, rgbaPointer + block * FrameVideoBc7Decoder.BlockPixelBytes));
                }
            }

            Assert.AreEqual(expectedChecksum, Fnv1a(rgba));
        }

        /// <summary>
        /// Pseudo-random blocks for each mode 0 to 7: four xorshift32 words per block, little-endian, from the seed 0x9E3779B9, mode by mode.
        /// Byte 0 keeps its random high bits above the mode's bit and clears the bits below it.
        /// </summary>
        public static byte[][] RandomBlocks(int blocksPerMode)
        {
            uint state = 0x9E3779B9u;
            byte[][] modes = new byte[8][];
            for (int mode = 0; mode < 8; mode++)
            {
                byte[] blocks = new byte[blocksPerMode * 16];
                for (int i = 0; i < blocks.Length; i += 4)
                {
                    state ^= state << 13;
                    state ^= state >> 17;
                    state ^= state << 5;
                    blocks[i] = (byte)state;
                    blocks[i + 1] = (byte)(state >> 8);
                    blocks[i + 2] = (byte)(state >> 16);
                    blocks[i + 3] = (byte)(state >> 24);
                }

                for (int i = 0; i < blocks.Length; i += 16)
                {
                    blocks[i] = (byte)(blocks[i] & ~((2 << mode) - 1) | 1 << mode);
                }

                modes[mode] = blocks;
            }

            return modes;
        }

        static uint Fnv1a(byte[] bytes)
        {
            uint hash = 0x811C9DC5u;
            foreach (byte value in bytes)
            {
                hash = (hash ^ value) * 0x01000193u;
            }

            return hash;
        }

        static byte[] Bytes(params int[] values)
        {
            byte[] bytes = new byte[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                bytes[i] = (byte)values[i];
            }

            return bytes;
        }

        static bool Decode(byte[] block, out byte[] rgba)
        {
            rgba = new byte[FrameVideoBc7Decoder.BlockPixelBytes];
            fixed (byte* blockPointer = block)
            fixed (byte* rgbaPointer = rgba)
            {
                return FrameVideoBc7Decoder.Decode(blockPointer, rgbaPointer);
            }
        }

        static void AssertPixel(byte[] rgba, int pixel, int red, int green, int blue, int alpha)
        {
            int offset = pixel * 4;
            Assert.AreEqual(new[] { red, green, blue, alpha }, new int[] { rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3] }, $"pixel {pixel}");
        }
    }
}
