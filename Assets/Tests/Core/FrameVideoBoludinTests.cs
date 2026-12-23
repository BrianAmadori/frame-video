using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Brian.FrameVideo;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBoludinTests
    {
        /// <summary>Returns the endpoint table: 0xE0000000 + i at the 1-byte positions, then 0xE1000000 at 2-byte position 0.</summary>
        static uint[] EndpointWords()
        {
            return Enumerable.Range(0, 256).Select(i => 0xE0000000u + (uint)i).Concat(new[] { 0xE1000000u }).ToArray();
        }

        /// <summary>Returns the selector table: 0x50000000 + i at the 1-byte positions, then 0x51000000 at 2-byte position 0.</summary>
        static uint[] SelectorWords()
        {
            return Enumerable.Range(0, 256).Select(i => 0x50000000u + (uint)i).Concat(new[] { 0x51000000u }).ToArray();
        }

        static byte[] Block(uint endpoints, uint selectors)
        {
            return BitConverter.GetBytes(endpoints).Concat(BitConverter.GetBytes(selectors)).ToArray();
        }

        static byte[] WithSlack(params byte[] packed)
        {
            return packed.Concat(new byte[FrameVideoBoludin.Slack]).ToArray();
        }

        // A 4-block frame that stores blocks 0 to 2.
        static readonly byte[] Map = { 0x00, 0x03, 0x01 };
        const int BlockCount = 4;
        const int FrameSize = 3 + 3 * 8;

        static byte[] Decode(byte[] packed, FrameVideoBoludinTables tables)
        {
            byte[] output = new byte[FrameSize];
            int written = FrameVideoBoludin.Decode(packed, packed.Length - FrameVideoBoludin.Slack, output, FrameSize, BlockCount, tables);
            Assert.AreEqual(FrameSize, written);
            return output;
        }

        [Test]
        public void Decode_EachCode_GivesItsWord()
        {
            FrameVideoBoludinTables tables = new FrameVideoBoludinTables(EndpointWords(), SelectorWords());

            // Block 0: position 5, then the word itself. Block 1: a repeat, then 2-byte position 0.
            byte firstCodes = (1 | (3 << 2)) | ((0 | (2 << 2)) << 4);
            // Block 2: the word itself, then a repeat.
            byte secondCodes = 3 | (0 << 2);
            byte[] packed = WithSlack(Map.Concat(new byte[] { firstCodes, secondCodes, 0x05, 0x78, 0x56, 0x34, 0x12, 0x00, 0x00, 0xBE, 0xBA, 0xFE, 0xCA }).ToArray());

            byte[] expected = Map.Concat(Block(0xE0000005, 0x12345678)).Concat(Block(0xE0000005, 0x51000000)).Concat(Block(0xCAFEBABE, 0x51000000)).ToArray();
            CollectionAssert.AreEqual(expected, Decode(packed, tables));
        }

        [Test]
        public void Decode_CodeZeroAtTheFirstBlock_GivesZero()
        {
            FrameVideoBoludinTables tables = new FrameVideoBoludinTables(EndpointWords(), SelectorWords());
            byte[] packed = WithSlack(Map.Concat(new byte[] { 0x00, 0x00 }).ToArray());

            byte[] expected = Map.Concat(new byte[3 * 8]).ToArray();
            CollectionAssert.AreEqual(expected, Decode(packed, tables));
        }

        [Test]
        public void Decode_DataLengthNotMatchingTheCodes_Fails()
        {
            FrameVideoBoludinTables tables = new FrameVideoBoludinTables(EndpointWords(), SelectorWords());
            byte[] output = new byte[FrameSize];

            // The codes ask for 1 byte, but 2 follow.
            byte[] packed = WithSlack(Map.Concat(new byte[] { 0x01, 0x00, 0x05, 0x06 }).ToArray());
            Assert.AreEqual(-1, FrameVideoBoludin.Decode(packed, packed.Length - FrameVideoBoludin.Slack, output, FrameSize, BlockCount, tables));

            // The last code byte asks for data for a fourth block.
            packed = WithSlack(Map.Concat(new byte[] { 0x00, 0x10, 0x05 }).ToArray());
            Assert.AreEqual(-1, FrameVideoBoludin.Decode(packed, packed.Length - FrameVideoBoludin.Slack, output, FrameSize, BlockCount, tables));

            // The packed frame has no spare bytes after it.
            packed = Map.Concat(new byte[] { 0x00, 0x00 }).ToArray();
            Assert.AreEqual(-1, FrameVideoBoludin.Decode(packed, packed.Length, output, FrameSize, BlockCount, tables));
        }

        /// <summary>Returns random frames. Some words are frequent enough for a table, and others are used once.</summary>
        static List<byte[]> MixedFrames(int frameCount, int blockCount, int seed, int blockSize = FrameVideoBoludin.Bc1BlockSize)
        {
            Random random = new Random(seed);
            List<byte[]> frames = new List<byte[]>();

            for (int f = 0; f < frameCount; f++)
            {
                bool[] stored = new bool[blockCount];
                for (int i = 0; i < blockCount; i++)
                {
                    stored[i] = random.Next(5) != 0;
                }

                MemoryStream frame = new MemoryStream();
                FrameVideoBlockMap.Write(stored, frame);
                for (int i = 0; i < blockCount; i++)
                {
                    if (!stored[i])
                        continue;

                    // A BC7 block is two pairs, drawn the same way.
                    for (int pair = 0; pair < blockSize / 8; pair++)
                    {
                        // 600 words, so some fall past the 1-byte positions.
                        uint endpoints = random.Next(8) == 0 ? (uint)random.Next() : 0xE0000000u + (uint)random.Next(600);
                        // One word in four is used once.
                        uint selectors = random.Next(4) == 0 ? (uint)random.Next() : 0x50000000u + (uint)random.Next(40);
                        frame.Write(Block(endpoints, selectors), 0, 8);
                    }
                }

                frames.Add(frame.ToArray());
            }

            return frames;
        }

        [TestCase(FrameVideoBoludin.Bc1BlockSize)]
        [TestCase(FrameVideoBoludin.Bc7BlockSize)]
        public void EncodeThenDecode_GivesEveryFrameBack(int blockSize)
        {
            const int blockCount = 300;
            List<byte[]> frames = MixedFrames(12, blockCount, 7, blockSize);
            List<int> sizes = frames.Select(frame => frame.Length).ToList();
            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sizes, blockCount, blockSize);
            Assert.AreEqual(blockSize / 4, tables.kindCount);

            byte[] packed = null;
            foreach (byte[] frame in frames)
            {
                int size = FrameVideoBoludin.Encode(frame, frame.Length, blockCount, tables, ref packed);
                byte[] source = new byte[size + FrameVideoBoludin.Slack];
                Buffer.BlockCopy(packed, 0, source, 0, size);

                byte[] output = new byte[frame.Length];
                Assert.AreEqual(frame.Length, FrameVideoBoludin.Decode(source, size, output, frame.Length, blockCount, tables));
                CollectionAssert.AreEqual(frame, output);
            }
        }

        [Test]
        public void Encode_AWordOutsideBothTables_StoresTheWordItself()
        {
            const int blockCount = 4;
            uint rare = 0x0BADF00D;

            // The table has every endpoint word but the rare one.
            MemoryStream frame = new MemoryStream();
            FrameVideoBlockMap.Write(new[] { true, true, true, true }, frame);
            foreach (uint endpoints in new[] { 0xE0000001u, rare, 0xE0000001u, 0xE0000002u })
            {
                frame.Write(Block(endpoints, 0x50000000u), 0, 8);
            }

            byte[] bytes = frame.ToArray();
            FrameVideoBoludinTables tables = new FrameVideoBoludinTables(new[] { 0xE0000001u, 0xE0000002u }, new[] { 0x50000000u });

            byte[] packed = null;
            int size = FrameVideoBoludin.Encode(bytes, bytes.Length, blockCount, tables, ref packed);
            int mapLength = bytes.Length - 4 * 8;

            // Endpoint codes 1, 3, 1, 1, and selector codes 1, 0, 0, 0.
            CollectionAssert.AreEqual(new byte[] { 0x5 | (0x3 << 4), 0x1 | (0x1 << 4) }, packed.Skip(mapLength).Take(2).ToArray());
            CollectionAssert.AreEqual(new byte[] { 0x00, 0x00, 0x0D, 0xF0, 0xAD, 0x0B, 0x00, 0x01 }, packed.Skip(mapLength + 2).Take(size - mapLength - 2).ToArray());
        }

        [Test]
        public void Build_WordsUsedOften_GetTheShortestPositions()
        {
            const int blockCount = 6;
            MemoryStream frame = new MemoryStream();
            FrameVideoBlockMap.Write(Enumerable.Repeat(true, blockCount).ToArray(), frame);

            // Endpoint 7 is used three times, 9 twice, 8 once.
            foreach (uint endpoints in new uint[] { 7, 9, 7, 9, 7, 8 })
            {
                frame.Write(Block(endpoints, 1), 0, 8);
            }

            byte[] bytes = frame.ToArray();
            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(new List<byte[]> { bytes }, new List<int> { bytes.Length }, blockCount, FrameVideoBoludin.Bc1BlockSize);

            CollectionAssert.AreEqual(new uint[] { 7, 9, 8 }, tables.words[0]);
            CollectionAssert.AreEqual(new uint[] { 1 }, tables.words[1]);
        }

        /// <summary>
        /// Returns the table of BC7 word kind <paramref name="kind"/>: 0xA0000000 + (kind &lt;&lt; 24) + i,
        /// then 0xB0000000 + kind at 2-byte position 0.
        /// </summary>
        static uint[] Bc7Words(int kind)
        {
            return Enumerable.Range(0, 256).Select(i => 0xA0000000u + ((uint)kind << 24) + (uint)i).Concat(new[] { 0xB0000000u + (uint)kind }).ToArray();
        }

        static FrameVideoBoludinTables Bc7Tables()
        {
            return new FrameVideoBoludinTables(FrameVideoBoludin.Bc7BlockSize, Enumerable.Range(0, 4).Select(Bc7Words).ToArray());
        }

        static byte[] Words(params uint[] words)
        {
            return words.SelectMany(BitConverter.GetBytes).ToArray();
        }

        [Test]
        public void Decode_Bc7_EachCodeAtEachPosition()
        {
            // Blocks 0 and 1 are stored.
            byte[] map = { 0x00, 0x02, 0x02 };
            // From kind 0: position 3, the word itself, 2-byte position 0, a repeat of 0.
            byte firstCodes = 1 | (3 << 2) | (2 << 4) | (0 << 6);
            // Two repeats, position 7, then the word itself.
            byte secondCodes = 0 | (0 << 2) | (1 << 4) | (3 << 6);
            byte[] packed = WithSlack(map.Concat(new byte[] { firstCodes, secondCodes, 0x03, 0x44, 0x33, 0x22, 0x11, 0x00, 0x00, 0x07, 0x88, 0x77, 0x66, 0x55 }).ToArray());

            byte[] expected = map.Concat(Words(0xA0000003, 0x11223344, 0xB0000002, 0)).Concat(Words(0xA0000003, 0x11223344, 0xA2000007, 0x55667788)).ToArray();
            byte[] output = new byte[expected.Length];

            Assert.AreEqual(expected.Length, FrameVideoBoludin.Decode(packed, packed.Length - FrameVideoBoludin.Slack, output, expected.Length, 4, Bc7Tables()));
            CollectionAssert.AreEqual(expected, output);
        }

        [Test]
        public void Decode_Bc7_CodeZeroCarriesEachPositionsOwnWord()
        {
            // Blocks 0 to 2 are stored.
            byte[] map = { 0x00, 0x03, 0x01 };
            // Block 1 changes kinds 0 and 2, and block 2 repeats block 1, not block 0.
            byte[] codes = { 0xFF, 1 | (0 << 2) | (1 << 4) | (0 << 6), 0x00 };
            byte[] data = Words(0x10101010, 0x20202020, 0x30303030, 0x40404040).Concat(new byte[] { 0x05, 0x06 }).ToArray();
            byte[] packed = WithSlack(map.Concat(codes).Concat(data).ToArray());

            byte[] blockOne = Words(0xA0000005, 0x20202020, 0xA2000006, 0x40404040);
            byte[] expected = map.Concat(Words(0x10101010, 0x20202020, 0x30303030, 0x40404040)).Concat(blockOne).Concat(blockOne).ToArray();
            byte[] output = new byte[expected.Length];

            Assert.AreEqual(expected.Length, FrameVideoBoludin.Decode(packed, packed.Length - FrameVideoBoludin.Slack, output, expected.Length, 4, Bc7Tables()));
            CollectionAssert.AreEqual(expected, output);
        }

        [Test]
        public void Encode_Bc7_PicksEachPositionsCodeAgainstItsOwnTable()
        {
            // Kind 1 stores 0xA0000003 as itself, because only kind 0 has it in its table.
            MemoryStream frame = new MemoryStream();
            FrameVideoBlockMap.Write(new[] { true }, frame);
            frame.Write(Words(0xA0000003, 0xA0000003, 0xB0000002, 0xA3000009), 0, 16);
            byte[] bytes = frame.ToArray();
            int mapLength = bytes.Length - 16;

            byte[] packed = null;
            int size = FrameVideoBoludin.Encode(bytes, bytes.Length, 1, Bc7Tables(), ref packed);

            Assert.AreEqual(1 | (3 << 2) | (2 << 4) | (1 << 6), packed[mapLength]);
            CollectionAssert.AreEqual(new byte[] { 0x03, 0x03, 0x00, 0x00, 0xA0, 0x00, 0x00, 0x09 }, packed.Skip(mapLength + 1).Take(size - mapLength - 1).ToArray());
        }

    }
}
