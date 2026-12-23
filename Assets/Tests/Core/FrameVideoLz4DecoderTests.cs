using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoLz4DecoderTests
    {
        // A block map of 1111 and four identical blocks: 10 + 19 + 5 = 34 bytes.
        static readonly byte[] FourRepeatedBlocks =
        {
            // Token AF: 10 literals, then 15 + 0 + 4 = 19 bytes at offset 8.
            0xAF, 0x00, 0x04, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x08, 0x00, 0x00,
            // Token 50: 5 literals, and the block ends.
            0x50, 0x04, 0x05, 0x06, 0x07, 0x08,
        };

        // One literal AA, 15 + 0 + 4 = 19 bytes at offset 1, then 5 literals.
        static readonly byte[] RunOfAa = { 0x1F, 0xAA, 0x01, 0x00, 0x00, 0x50, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA };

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

            AssertDecodes(FourRepeatedBlocks, expected);
        }

        [Test]
        public void Decode_OverlappingMatchAtOffsetOne_RepeatsTheLastByte()
        {
            AssertDecodes(RunOfAa, Filled(25, 0xAA));
        }

        [Test]
        public void Decode_LiteralLengthOfExactly15_TakesOneExtraZeroByte()
        {
            // Token F0 starts the length at 15, and the extra byte 00 ends it.
            byte[] literals = Counting(15);

            AssertDecodes(Concat(new byte[] { 0xF0, 0x00 }, literals), literals);
        }

        [Test]
        public void Decode_LiteralLengthOf270_ContinuesPast255()
        {
            // 15 from the nibble, 255 that continues, and 0 that ends it.
            byte[] literals = Counting(270);

            AssertDecodes(Concat(new byte[] { 0xF0, 0xFF, 0x00 }, literals), literals);
        }

        [Test]
        public void Decode_ShortSequenceWithAFarMatch_RepeatsTheBytesFromThatFar()
        {
            // The short sequence: under 15 literals, a match under 19 bytes, 18 bytes or more left.
            byte[] first = Counting(20);
            byte[] middle = { 0xB0, 0xB1, 0xB2, 0xB3, 0xB4, 0xB5 };
            byte[] last = Counting(20, 0x60);
            // F0 05: 20 literals, then 4 bytes at offset 20. 62: 6 literals, then 6 bytes at offset 20.
            byte[] block = Concat(new byte[] { 0xF0, 0x05 }, first, new byte[] { 0x14, 0x00, 0x62 }, middle, new byte[] { 0x14, 0x00, 0xF0, 0x05 }, last);

            // The second match starts at position 30, so it copies from position 10.
            byte[] expected = Concat(first, new byte[] { 0x00, 0x01, 0x02, 0x03 }, middle, new byte[] { 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F }, last);

            AssertDecodes(block, expected);
        }

        [Test]
        public void Decode_ShortSequenceWithAMatchAtOffset10_CopiesTheBytesFromThatFar()
        {
            // At offset 10, under 16, the short path copies in 8-byte moves.
            byte[] first = Counting(20);
            byte[] middle = { 0xB0, 0xB1, 0xB2, 0xB3, 0xB4, 0xB5 };
            byte[] last = Counting(20, 0x60);
            byte[] block = Concat(new byte[] { 0xF0, 0x05 }, first, new byte[] { 0x14, 0x00, 0x62 }, middle, new byte[] { 0x0A, 0x00, 0xF0, 0x05 }, last);
            // The match copies from position 20: the first match, then B0 and B1.
            byte[] expected = Concat(first, new byte[] { 0x00, 0x01, 0x02, 0x03 }, middle, new byte[] { 0x00, 0x01, 0x02, 0x03, 0xB0, 0xB1 }, last);

            AssertDecodes(block, expected);
        }

        [Test]
        public void Decode_TruncatedBlock_Fails()
        {
            // The last token asks for 5 literals, and only 4 remain.
            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(FourRepeatedBlocks, FourRepeatedBlocks.Length - 1, new byte[34], 34));
            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(FourRepeatedBlocks, FourRepeatedBlocks.Length - 1, new byte[34 + FrameVideoLz4Decoder.Slack], 34, 34 + FrameVideoLz4Decoder.Slack));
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

            AssertFails(block);
        }

        [Test]
        public void Decode_OffsetBeforeTheOutputsStart_Fails()
        {
            // After 1 literal, an offset of 2 points before the destination.
            byte[] block = { 0x14, 0xAA, 0x02, 0x00, 0x50, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA };

            AssertFails(block);
        }

        [Test]
        public void Decode_BlockEndingWithAMatch_Fails()
        {
            byte[] block = { 0x1F, 0xAA, 0x01, 0x00, 0x00 };

            AssertFails(block);
        }

        [Test]
        public void Decode_RandomBlocks_GiveTheSameBytesWithAndWithoutSlack([Values(1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 40, 300)] int maxOffset)
        {
            // Literal runs of 0 to 300 bytes, and matches of 4 to 300.
            Random random = new Random(1000 + maxOffset);

            // They reach every path: short sequences, every size of move, and offsets of 1 to 7.
            for (int run = 0; run < 300; run++)
            {
                byte[] expected;
                byte[] block = RandomBlock(random, maxOffset, out expected);

                byte[] exact = new byte[expected.Length];
                Assert.AreEqual(expected.Length, FrameVideoLz4Decoder.Decode(block, block.Length, exact, exact.Length), $"run {run}, exact");
                CollectionAssert.AreEqual(expected, exact, $"run {run}, exact");

                byte[] fast = Guarded(expected.Length + FrameVideoLz4Decoder.Slack + 8);
                int capacity = expected.Length + FrameVideoLz4Decoder.Slack;
                Assert.AreEqual(expected.Length, FrameVideoLz4Decoder.Decode(block, block.Length, fast, expected.Length, capacity), $"run {run}, with slack");
                AssertStartsWith(expected, fast, $"run {run}, with slack");
                AssertGuarded(fast, capacity, $"run {run}");
            }
        }

        [Test]
        public void Decode_RandomBytes_NeverWritePastTheDestinationLength()
        {
            Random random = new Random(1234);
            byte[] block = new byte[64];

            for (int run = 0; run < 10000; run++)
            {
                int length = random.Next(1, 65);
                random.NextBytes(block);
                byte[] output = Guarded(64);

                int written = FrameVideoLz4Decoder.Decode(block, length, output, 48);

                Assert.IsTrue(written == -1 || (written >= 0 && written <= 48), $"run {run} returned {written}");
                AssertGuarded(output, 48, $"run {run}");
            }
        }

        [Test]
        public void Decode_RandomBytesWithSlack_NeverWritePastTheCapacity()
        {
            Random random = new Random(4321);
            byte[] block = new byte[96];
            const int Length = 48;
            const int Capacity = Length + FrameVideoLz4Decoder.Slack;

            for (int run = 0; run < 10000; run++)
            {
                int length = random.Next(1, 97);
                random.NextBytes(block);
                byte[] output = Guarded(Capacity + 16);

                int written = FrameVideoLz4Decoder.Decode(block, length, output, Length, Capacity);

                Assert.IsTrue(written == -1 || (written >= 0 && written <= Length), $"run {run} returned {written}");
                AssertGuarded(output, Capacity, $"run {run}");
            }
        }

        /// <summary>
        /// Asserts that <paramref name="block"/> decodes to <paramref name="expected"/>, with and without slack, and leaves the guard bytes alone.
        /// </summary>
        static void AssertDecodes(byte[] block, byte[] expected)
        {
            byte[] exact = Guarded(expected.Length + 8);
            Assert.AreEqual(expected.Length, FrameVideoLz4Decoder.Decode(block, block.Length, exact, expected.Length), "exact");
            AssertStartsWith(expected, exact, "exact");
            AssertGuarded(exact, expected.Length, "exact");

            int capacity = expected.Length + FrameVideoLz4Decoder.Slack;
            byte[] fast = Guarded(capacity + 8);
            Assert.AreEqual(expected.Length, FrameVideoLz4Decoder.Decode(block, block.Length, fast, expected.Length, capacity), "with slack");
            AssertStartsWith(expected, fast, "with slack");
            AssertGuarded(fast, capacity, "with slack");
        }

        static void AssertFails(byte[] block)
        {
            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(block, block.Length, new byte[64], 64), "exact");
            Assert.AreEqual(-1, FrameVideoLz4Decoder.Decode(block, block.Length, new byte[64 + FrameVideoLz4Decoder.Slack], 64, 64 + FrameVideoLz4Decoder.Slack), "with slack");
        }

        /// <summary>Returns a block of random LZ4 sequences, and the bytes that it decodes to in <paramref name="expected"/>.</summary>
        static byte[] RandomBlock(Random random, int maxOffset, out byte[] expected)
        {
            List<byte> block = new List<byte>();
            List<byte> output = new List<byte>();
            int sequences = random.Next(1, 12);

            for (int s = 0; s <= sequences; s++)
            {
                bool isLast = s == sequences;
                int literalLength = random.Next(4) == 0 ? random.Next(15, 301) : random.Next(0, 15);
                if (output.Count == 0 && literalLength == 0)
                    literalLength = 1;

                int matchLength = random.Next(4) == 0 ? random.Next(19, 301) : random.Next(4, 19);
                int tokenMatch = isLast ? 0 : Math.Min(matchLength - 4, 15);
                block.Add((byte)((Math.Min(literalLength, 15) << 4) | tokenMatch));
                WriteExtraLength(block, literalLength - 15);

                for (int i = 0; i < literalLength; i++)
                {
                    // Small values repeat often, like in BC1 blocks.
                    byte literal = (byte)(random.Next(3) == 0 ? random.Next(256) : random.Next(4));
                    block.Add(literal);
                    output.Add(literal);
                }

                if (isLast)
                    break;

                int offset = random.Next(1, Math.Min(maxOffset, output.Count) + 1);
                block.Add((byte)(offset & 0xFF));
                block.Add((byte)(offset >> 8));
                WriteExtraLength(block, matchLength - 4 - 15);

                int start = output.Count - offset;
                for (int i = 0; i < matchLength; i++)
                {
                    output.Add(output[start + i]);
                }
            }

            expected = output.ToArray();
            return block.ToArray();
        }

        /// <summary>Writes the extra length bytes of a nibble of 15. Writes none when <paramref name="rest"/> is below 0.</summary>
        static void WriteExtraLength(List<byte> block, int rest)
        {
            if (rest < 0)
                return;

            while (rest >= 255)
            {
                block.Add(255);
                rest -= 255;
            }

            block.Add((byte)rest);
        }

        static byte[] Guarded(int count)
        {
            return Filled(count, 0xCD);
        }

        static void AssertGuarded(byte[] output, int from, string what)
        {
            for (int i = from; i < output.Length; i++)
            {
                if (output[i] != 0xCD)
                    Assert.Fail($"{what}: the decoder wrote guard byte {i}.");
            }
        }

        static void AssertStartsWith(byte[] expected, byte[] actual, string what)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                if (actual[i] != expected[i])
                    Assert.Fail($"{what}: byte {i} is {actual[i]:X2}, not {expected[i]:X2}.");
            }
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

        static byte[] Counting(int count, int start = 0)
        {
            byte[] bytes = new byte[count];
            for (int i = 0; i < count; i++)
            {
                bytes[i] = (byte)((start + i) % 256);
            }

            return bytes;
        }

        static byte[] Concat(params byte[][] parts)
        {
            int length = 0;
            foreach (byte[] part in parts)
            {
                length += part.Length;
            }

            byte[] bytes = new byte[length];
            int cursor = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, bytes, cursor, part.Length);
                cursor += part.Length;
            }

            return bytes;
        }
    }
}
