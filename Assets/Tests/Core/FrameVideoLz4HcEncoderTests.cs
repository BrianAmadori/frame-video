using System;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>The port of LZ4 1.9.4's high-compression encoder: block bytes from the LZ4 block format, and round trips through the package's decoder.</summary>
    public class FrameVideoLz4HcEncoderTests
    {
        static int Encode(byte[] source, byte[] destination, int capacity, int level = 9)
        {
            return FrameVideoLz4HcEncoder.Encode(source, source.Length, destination, capacity, level, new byte[FrameVideoLz4HcEncoder.StateSize]);
        }

        [Test]
        public void Encode_InputUnder13Bytes_IsOneLiteralRun()
        {
            // Under LZ4's 13-byte minimum, a block is all literals: token 0x70 (7 literals, no match), then the 7 bytes.
            byte[] source = { 1, 2, 3, 4, 5, 6, 7 };
            byte[] packed = new byte[FrameVideoLz4HcEncoder.CompressBound(source.Length)];

            int size = Encode(source, packed, packed.Length);

            CollectionAssert.AreEqual(new byte[] { 0x70, 1, 2, 3, 4, 5, 6, 7 }, new ArraySegment<byte>(packed, 0, size));
        }

        [Test]
        public void Encode_TwentyZeros_IsOneLiteralOneMatchAndTheLastFiveLiterals()
        {
            // 20 zeros: the first byte is a literal. From byte 1, byte 0 matches at offset 1 up to the 15th byte, where the last 5 bytes must stay literals,
            // so the match is 14 bytes: token 0x1A (1 literal, match length 14 - 4 = 10), literal 0x00, offset 1 little-endian.
            // Then token 0x50 and the 5 last literals. 10 bytes in all.
            byte[] source = new byte[20];
            byte[] packed = new byte[FrameVideoLz4HcEncoder.CompressBound(source.Length)];

            int size = Encode(source, packed, packed.Length);

            CollectionAssert.AreEqual(new byte[] { 0x1A, 0x00, 0x01, 0x00, 0x50, 0, 0, 0, 0, 0 }, new ArraySegment<byte>(packed, 0, size));
        }

        [Test]
        public void Encode_BlockThatDoesntFit_ReturnsZero()
        {
            // The stream writer gives the encoder one byte less than the frame. Noise doesn't shrink, so it doesn't fit.
            byte[] noise = new byte[4096];
            new Random(7).NextBytes(noise);

            Assert.AreEqual(0, Encode(noise, new byte[noise.Length - 1], noise.Length - 1));
        }

        [TestCase(2)]
        [TestCase(10)]
        public void Encode_LevelOutsideTheHashChainLevels_ReturnsZero(int level)
        {
            byte[] source = new byte[100];
            Assert.AreEqual(0, Encode(source, new byte[200], 200, level));
        }

        [TestCase(3)]
        [TestCase(6)]
        [TestCase(9)]
        public void EncodeThenDecode_GivesEveryBlockBack(int level)
        {
            // BC-like words that repeat, runs of one byte and of 2- and 4-byte patterns (which level 9's pattern analysis handles), noise,
            // and a block past the 64 KB match window.
            Random random = new Random(level);
            foreach (byte[] source in Blocks(random))
            {
                byte[] packed = new byte[FrameVideoLz4HcEncoder.CompressBound(source.Length)];
                int size = Encode(source, packed, packed.Length, level);
                Assert.Greater(size, 0);

                byte[] output = new byte[source.Length];
                Assert.AreEqual(source.Length, FrameVideoLz4Decoder.Decode(packed, size, output, output.Length));
                CollectionAssert.AreEqual(source, output);
            }
        }

        [Test]
        public void Encode_SameBlockTwiceWithTheSameState_GivesTheSameBytes()
        {
            // Each call starts from a cleared state, so what an earlier block left in it changes nothing.
            Random random = new Random(1);
            byte[][] blocks = Blocks(random);
            byte[] state = new byte[FrameVideoLz4HcEncoder.StateSize];

            foreach (byte[] source in blocks)
            {
                byte[] first = new byte[FrameVideoLz4HcEncoder.CompressBound(source.Length)];
                byte[] second = new byte[first.Length];
                byte[] other = new byte[FrameVideoLz4HcEncoder.CompressBound(blocks[0].Length)];

                int firstSize = FrameVideoLz4HcEncoder.Encode(source, source.Length, first, first.Length, 9, state);
                FrameVideoLz4HcEncoder.Encode(blocks[0], blocks[0].Length, other, other.Length, 9, state);
                int secondSize = FrameVideoLz4HcEncoder.Encode(source, source.Length, second, second.Length, 9, state);

                Assert.AreEqual(firstSize, secondSize);
                CollectionAssert.AreEqual(new ArraySegment<byte>(first, 0, firstSize), new ArraySegment<byte>(second, 0, secondSize));
            }
        }

        static byte[][] Blocks(Random random)
        {
            byte[] words = new byte[200000];
            for (int i = 0; i < words.Length; i += 4)
            {
                uint word = random.Next(4) == 0 ? (uint)random.Next() : (uint)random.Next(50) * 0x01010101u;
                BitConverter.GetBytes(word).CopyTo(words, i);
            }

            byte[] runs = new byte[5000];
            byte[] pairs = new byte[5000];
            byte[] quads = new byte[90000];
            for (int i = 0; i < runs.Length; i++)
            {
                runs[i] = 7;
                pairs[i] = (byte)(i % 2 == 0 ? 0x12 : 0x34);
            }

            for (int i = 0; i < quads.Length; i++)
            {
                quads[i] = (byte)(0x40 + i % 4);
            }

            // Breaks in the patterns, so pattern runs start and end inside the block.
            runs[2000] = 9;
            pairs[3001] = 0;
            quads[40000] = 0;
            quads[70001] = 0;

            byte[] noise = new byte[3000];
            random.NextBytes(noise);
            return new[] { words, runs, pairs, quads, noise, new byte[13], new byte[70000] };
        }
    }
}
