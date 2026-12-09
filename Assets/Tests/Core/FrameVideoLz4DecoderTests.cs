using System;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoLz4DecoderTests
    {
        // Token AF: 10 literals and a match nibble of 15. Offset 8, extra length byte 00, so the match is 15 + 0 + 4 = 19 bytes,
        // repeating 01 to 08 from 8 bytes back. Token 50: 5 literals, and the block ends. That's 10 + 19 + 5 = 34 bytes out:
        // a block map of 1111 and four identical 8-byte blocks.
        static readonly byte[] FourRepeatedBlocks =
        {
            0xAF, 0x00, 0x04, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x08, 0x00, 0x00,
            0x50, 0x04, 0x05, 0x06, 0x07, 0x08,
        };

        [Test]
        public void Decode_LiteralsThenARepeat_GivesFourRepeatedBlocks()
        {
            byte[] expected = new byte[34];
            expected[0] = 0x00;
            expected[1] = 0x04;
            for (int i = 2; i < 34; i++)
            {
                expected[i] = (byte)((i - 2) % 8 + 1);
            }

            byte[] output = new byte[34];
            int written = FrameVideoLz4Decoder.Decode(FourRepeatedBlocks, FourRepeatedBlocks.Length, output, output.Length);

            Assert.AreEqual(34, written);
            CollectionAssert.AreEqual(expected, output);
        }

        [Test]
        public void Decode_OverlappingMatchAtOffsetOne_RepeatsTheLastByte()
        {
            // One literal AA, a match at offset 1 of 15 + 0 + 4 = 19 bytes, then 5 literals: 25 bytes of AA.
            byte[] block = { 0x1F, 0xAA, 0x01, 0x00, 0x00, 0x50, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA };
            byte[] output = new byte[25];

            int written = FrameVideoLz4Decoder.Decode(block, block.Length, output, output.Length);

            Assert.AreEqual(25, written);
            CollectionAssert.AreEqual(Filled(25, 0xAA), output);
        }

        [Test]
        public void Decode_LiteralLengthOfExactly15_TakesOneExtraZeroByte()
        {
            // F0 is 15 literals and no match. The extra length byte 00 ends the length at 15.
            byte[] literals = Counting(15);
            byte[] block = Concat(new byte[] { 0xF0, 0x00 }, literals);
            byte[] output = new byte[15];

            int written = FrameVideoLz4Decoder.Decode(block, block.Length, output, output.Length);

            Assert.AreEqual(15, written);
            CollectionAssert.AreEqual(literals, output);
        }

        [Test]
        public void Decode_LiteralLengthOf270_ContinuesPast255()
        {
            // 15 from the nibble, plus 255, which continues, plus 0, which ends: 270.
            byte[] literals = Counting(270);
            byte[] block = Concat(new byte[] { 0xF0, 0xFF, 0x00 }, literals);
            byte[] output = new byte[270];

            int written = FrameVideoLz4Decoder.Decode(block, block.Length, output, output.Length);

            Assert.AreEqual(270, written);
            CollectionAssert.AreEqual(literals, output);
        }

        [Test]
        public void Decode_TruncatedBlock_Fails()
        {
            // The last token asks for 5 literals, and only 4 remain.
            byte[] output = new byte[34];

            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(FourRepeatedBlocks, FourRepeatedBlocks.Length - 1, output, output.Length));
        }

        [Test]
        public void Decode_DestinationOneByteShort_FailsWithoutWritingPastIt()
        {
            byte[] output = new byte[34];
            output[33] = 0xCD;

            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(FourRepeatedBlocks, FourRepeatedBlocks.Length, output, 33));
            Assert.AreEqual(0xCD, output[33]);
        }

        [Test]
        public void Decode_OffsetZero_Fails()
        {
            byte[] block = { 0x14, 0xAA, 0x00, 0x00, 0x50, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA };

            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(block, block.Length, new byte[64], 64));
        }

        [Test]
        public void Decode_OffsetBeforeTheOutputsStart_Fails()
        {
            // After 1 literal, an offset of 2 points before the destination.
            byte[] block = { 0x14, 0xAA, 0x02, 0x00, 0x50, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA };

            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(block, block.Length, new byte[64], 64));
        }

        [Test]
        public void Decode_BlockEndingWithAMatch_Fails()
        {
            byte[] block = { 0x1F, 0xAA, 0x01, 0x00, 0x00 };

            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(block, block.Length, new byte[64], 64));
        }

        [Test]
        public void Decode_RandomBytes_NeverWritePastTheDestinationLength()
        {
            Random random = new Random(1234);
            byte[] block = new byte[64];
            byte[] output = new byte[64];

            for (int run = 0; run < 10000; run++)
            {
                int length = random.Next(1, 65);
                random.NextBytes(block);

                for (int i = 0; i < output.Length; i++)
                {
                    output[i] = 0xCD;
                }

                int written = FrameVideoLz4Decoder.Decode(block, length, output, 48);

                Assert.IsTrue(written == -1 || (written >= 0 && written <= 48), $"run {run} returned {written}");
                for (int i = 48; i < 64; i++)
                {
                    Assert.AreEqual(0xCD, output[i], $"run {run} wrote byte {i}");
                }
            }
        }

        [Test]
        public void Decode_WithSlack_GivesTheSameBytesAsCopyingExactly()
        {
            // Token F4: 15 + 255 + 0 = 270 literals, and a match of 4 + 4 = 8 bytes at offset 8, which repeats bytes 262 to 269.
            // Token F0 with extra 05: 15 + 5 = 20 final literals. 24 bytes follow the first literals, so they take the 16-byte steps.
            byte[] firstLiterals = Counting(270);
            byte[] lastLiterals = new byte[20];
            for (int i = 0; i < 20; i++)
            {
                lastLiterals[i] = (byte)(0xA0 + i);
            }

            byte[] block = Concat(Concat(Concat(new byte[] { 0xF4, 0xFF, 0x00 }, firstLiterals), new byte[] { 0x08, 0x00, 0xF0, 0x05 }), lastLiterals);
            byte[] expected = Concat(Concat(firstLiterals, new byte[] { 6, 7, 8, 9, 10, 11, 12, 13 }), lastLiterals);

            byte[][] blocks = { block, FourRepeatedBlocks, new byte[] { 0x1F, 0xAA, 0x01, 0x00, 0x00, 0x50, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA } };
            int[] sizes = { 298, 34, 25 };

            for (int b = 0; b < blocks.Length; b++)
            {
                byte[] exact = new byte[sizes[b]];
                Assert.AreEqual(sizes[b], FrameVideoLz4Decoder.Decode(blocks[b], blocks[b].Length, exact, sizes[b]), $"block {b}, exact");

                // Capacity is the frame plus Slack, and 8 guard bytes follow it.
                byte[] fast = new byte[sizes[b] + FrameVideoLz4Decoder.Slack + 8];
                for (int i = 0; i < fast.Length; i++)
                {
                    fast[i] = 0xCD;
                }

                Assert.AreEqual(sizes[b], FrameVideoLz4Decoder.Decode(blocks[b], blocks[b].Length, fast, sizes[b], sizes[b] + FrameVideoLz4Decoder.Slack), $"block {b}, with slack");

                for (int i = 0; i < sizes[b]; i++)
                {
                    Assert.AreEqual(exact[i], fast[i], $"block {b}, byte {i}");
                }

                for (int i = sizes[b] + FrameVideoLz4Decoder.Slack; i < fast.Length; i++)
                {
                    Assert.AreEqual(0xCD, fast[i], $"block {b} wrote guard byte {i}");
                }
            }

            CollectionAssert.AreEqual(expected, Slice(DecodeWithSlack(block, 298), 298));
        }

        [Test]
        public void Decode_RandomBytesWithSlack_NeverWritePastTheCapacity()
        {
            Random random = new Random(4321);
            byte[] block = new byte[64];
            const int Length = 48;
            const int Capacity = Length + FrameVideoLz4Decoder.Slack;
            byte[] output = new byte[Capacity + 16];

            for (int run = 0; run < 10000; run++)
            {
                int length = random.Next(1, 65);
                random.NextBytes(block);

                for (int i = 0; i < output.Length; i++)
                {
                    output[i] = 0xCD;
                }

                int written = FrameVideoLz4Decoder.Decode(block, length, output, Length, Capacity);

                Assert.IsTrue(written == -1 || (written >= 0 && written <= Length), $"run {run} returned {written}");
                for (int i = Capacity; i < output.Length; i++)
                {
                    Assert.AreEqual(0xCD, output[i], $"run {run} wrote byte {i}");
                }
            }
        }

        static byte[] DecodeWithSlack(byte[] block, int size)
        {
            byte[] output = new byte[size + FrameVideoLz4Decoder.Slack];
            Assert.AreEqual(size, FrameVideoLz4Decoder.Decode(block, block.Length, output, size, output.Length));
            return output;
        }

        static byte[] Slice(byte[] bytes, int count)
        {
            byte[] slice = new byte[count];
            Buffer.BlockCopy(bytes, 0, slice, 0, count);
            return slice;
        }

        static byte[] Filled(int count, byte value)
        {
            byte[] bytes = new byte[count];
            for (int i = 0; i < count; i++)
            {
                bytes[i] = value;
            }

            return bytes;
        }

        static byte[] Counting(int count)
        {
            byte[] bytes = new byte[count];
            for (int i = 0; i < count; i++)
            {
                bytes[i] = (byte)(i % 256);
            }

            return bytes;
        }

        static byte[] Concat(byte[] first, byte[] second)
        {
            byte[] bytes = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, bytes, 0, first.Length);
            Buffer.BlockCopy(second, 0, bytes, first.Length, second.Length);
            return bytes;
        }
    }
}
