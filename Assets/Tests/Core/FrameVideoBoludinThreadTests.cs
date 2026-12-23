using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Tests that Boludin gives the same tables and stream file on any number of threads.</summary>
    public class FrameVideoBoludinThreadTests
    {
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(7)]
        public void Build_Bc1OnAnyThreadCount_GivesTheTablesTheRulesGive(int threadCount)
        {
            const int blockCount = 4096;
            // About 480,000 uses of 120,000 words per kind, so many words tie.
            List<byte[]> frames = Frames(155, blockCount, FrameVideoBoludin.Bc1BlockSize, 120000, 3);
            List<int> sizes = frames.Select(frame => frame.Length).ToList();

            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sizes, blockCount, FrameVideoBoludin.Bc1BlockSize, threadCount);

            for (int kind = 0; kind < 2; kind++)
            {
                CollectionAssert.AreEqual(PlainTableByTheRules(frames, blockCount, FrameVideoBoludin.Bc1BlockSize, kind), tables.words[kind], $"kind {kind}");
            }

            // More words than that have 3 uses, so the cut falls among tied words.
            Assert.AreEqual(256 + 65536, tables.words[0].Length);
        }

        [TestCase(1)]
        [TestCase(3)]
        [TestCase(8)]
        public void Build_Bc7OnAnyThreadCount_GivesTheTablesTheRulesGive(int threadCount)
        {
            const int blockCount = 1024;
            List<byte[]> frames = Frames(13, blockCount, FrameVideoBoludin.Bc7BlockSize, 700, 5);
            List<int> sizes = frames.Select(frame => frame.Length).ToList();

            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sizes, blockCount, FrameVideoBoludin.Bc7BlockSize, threadCount);

            for (int kind = 0; kind < 4; kind++)
            {
                CollectionAssert.AreEqual(PlainTableByTheRules(frames, blockCount, FrameVideoBoludin.Bc7BlockSize, kind), tables.words[kind], $"kind {kind}");
            }
        }

        [TestCase(FrameVideoBoludin.Bc1BlockSize)]
        [TestCase(FrameVideoBoludin.Bc7BlockSize)]
        public void Pack_OnAnyThreadCount_WritesTheSameStreamAndPacksAHeldFrameOnce(int blockSize)
        {
            const int blockCount = 512;
            // 7 frames don't split evenly on 2, 3 or 4 threads.
            List<byte[]> frames = Frames(7, blockCount, blockSize, 400, 21);
            // A held frame shares the bytes of the one before.
            frames[4] = frames[3];
            byte[] source = StreamSharingFrame3(frames, blockCount, blockSize);

            byte[] oneThread = Pack(source, 1);
            foreach (int threadCount in new[] { 2, 3, 4, 0 })
            {
                CollectionAssert.AreEqual(oneThread, Pack(source, threadCount), $"{threadCount} threads");
            }

            using (MemoryStream stream = new MemoryStream(oneThread))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, header.compression);
                Assert.AreEqual(header.frameOffsets[3], header.frameOffsets[4]);
                Assert.AreEqual(6, header.frameOffsets.Distinct().Count());

                byte[] packed = new byte[header.packedBufferSize];
                byte[] frameData = new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack];
                for (int i = 0; i < 7; i++)
                {
                    int packedSize = FrameVideoStreamFormat.ReadFrame(stream, header, i, packed);
                    int size = FrameVideoStreamFormat.UnpackFrame(header, i, packed, packedSize, frameData);
                    CollectionAssert.AreEqual(frames[i], frameData.Take(size).ToArray(), $"frame {i}");
                }
            }
        }

        [Test]
        public void Pack_WithKernelsPassedIn_RunsThemAndWritesTheSameStream()
        {
            // The bake passes Burst kernels. These count their calls and run the managed loops.
            const int blockCount = 512;
            // On one thread, over 2,048 distinct words pass half the 4,096 slots, so the table grows.
            List<byte[]> frames = Frames(7, blockCount, FrameVideoBoludin.Bc7BlockSize, 100000, 33);
            byte[] source = StreamSharingFrame3(frames, blockCount, FrameVideoBoludin.Bc7BlockSize);
            int[] calls = new int[4];
            FrameVideoBoludinKernels counting = CountingKernels(calls);

            byte[] managed = Pack(source, 3);
            byte[] passedIn;
            using (MemoryStream input = new MemoryStream(source))
            using (MemoryStream scratch = new MemoryStream())
            using (MemoryStream output = new MemoryStream())
            {
                FrameVideoBoludinPacker.Pack(input, scratch, 1, counting).Write(output);
                passedIn = output.ToArray();
            }

            CollectionAssert.AreEqual(managed, passedIn);
            Assert.Greater(calls[0], 0, "split uses");
            Assert.Greater(calls[1], 0, "add words");
            Assert.Greater(calls[2], 0, "rehash");
            Assert.Greater(calls[3], 0, "encode words");
        }

        static unsafe FrameVideoBoludinKernels CountingKernels(int[] calls)
        {
            FrameVideoBoludinKernels managed = FrameVideoBoludinKernels.Managed;
            return new FrameVideoBoludinKernels(
                (frame, start, frameSize, blockSize, partCount, uses, partStarts, cursors) =>
                {
                    System.Threading.Interlocked.Increment(ref calls[0]);
                    return managed.splitUses(frame, start, frameSize, blockSize, partCount, uses, partStarts, cursors);
                },
                (words, count, tableWords, tableCounts, capacity, used) =>
                {
                    System.Threading.Interlocked.Increment(ref calls[1]);
                    return managed.addWords(words, count, tableWords, tableCounts, capacity, used);
                },
                (oldWords, oldCounts, oldCapacity, newWords, newCounts, newCapacity) =>
                {
                    System.Threading.Interlocked.Increment(ref calls[2]);
                    managed.rehash(oldWords, oldCounts, oldCapacity, newWords, newCounts, newCapacity);
                },
                (words, storedCount, kindCount, codes, destination, cursor, positionWords, positionValues, positionMask) =>
                {
                    System.Threading.Interlocked.Increment(ref calls[3]);
                    return managed.encodeWords(words, storedCount, kindCount, codes, destination, cursor, positionWords, positionValues, positionMask);
                });
        }

        static byte[] Pack(byte[] source, int threadCount)
        {
            using (MemoryStream input = new MemoryStream(source))
            using (MemoryStream scratch = new MemoryStream())
            using (MemoryStream output = new MemoryStream())
            {
                FrameVideoBoludinPacker packer = FrameVideoBoludinPacker.Pack(input, scratch, threadCount);
                Assert.AreEqual(threadCount > 0 ? threadCount : Environment.ProcessorCount, packer.threadCount);
                packer.Write(output);
                return output.ToArray();
            }
        }

        /// <summary>Returns an unpacked stream file of the frames, where frame 4 shares frame 3's bytes.</summary>
        static byte[] StreamSharingFrame3(List<byte[]> frames, int blockCount, int blockSize)
        {
            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                width = 128,
                height = blockCount / 32 * 4,
                contentWidth = 128,
                contentHeight = blockCount / 32 * 4,
                frameCount = frames.Count,
                framesPerSecond = 24,
                textureFormat = blockSize == 8 ? FrameVideoStreamFormat.Bc1TextureFormat : FrameVideoStreamFormat.Bc7TextureFormat,
                blockSize = blockSize,
                emptyBlock = new byte[blockSize],
            };

            byte[] bytes;
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, header);
                List<int> runs = new List<int>();
                foreach (byte[] frame in frames)
                {
                    bool[] stored = new bool[blockCount];
                    int mapLength = FrameVideoBlockMap.Read(frame, frame.Length, blockCount, stored);
                    writer.WriteFrame(stored, frame, mapLength);
                }

                writer.Finish();
                bytes = stream.ToArray();
            }

            // After 11 32-bit fields and the empty block. An entry starts with its 8-byte offset.
            int table = 11 * 4 + blockSize;
            Buffer.BlockCopy(bytes, table + 3 * 16, bytes, table + 4 * 16, 8);
            return bytes;
        }

        /// <summary>Returns the word table that the rules give for one kind.</summary>
        /// <remarks>
        /// A use is a word that differs from the word of its kind in the block before, in the same frame.
        /// The most used words go first, and the smaller word wins a tie. The first 256 take the 1-byte positions.
        /// Of the next 65,536, the words with at least 3 uses take the 2-byte positions.
        /// </remarks>
        static uint[] PlainTableByTheRules(List<byte[]> frames, int blockCount, int blockSize, int kind)
        {
            Dictionary<uint, int> uses = new Dictionary<uint, int>();
            foreach (byte[] frame in frames)
            {
                int mapLength = FrameVideoBlockMap.Read(frame, frame.Length, blockCount, null);
                uint previous = 0;
                for (int offset = mapLength + 4 * kind; offset < frame.Length; offset += blockSize)
                {
                    uint word = BitConverter.ToUInt32(frame, offset);
                    if (word != previous)
                        uses[word] = uses.TryGetValue(word, out int count) ? count + 1 : 1;

                    previous = word;
                }
            }

            List<uint> order = uses.Keys.OrderByDescending(word => uses[word]).ThenBy(word => word).ToList();
            List<uint> table = order.Take(256).ToList();
            List<uint> warm = order.Skip(256).Take(65536).Where(word => uses[word] >= 3).ToList();
            if (warm.Count > 0)
            {
                // Pad with the first word up to the 2-byte positions.
                while (table.Count < 256)
                {
                    table.Add(table[0]);
                }

                table.AddRange(warm);
            }

            return table.ToArray();
        }

        /// <summary>
        /// Returns random frames, about 9 in 10 blocks stored, with words drawn from <paramref name="wordCount"/> words per kind.
        /// </summary>
        static List<byte[]> Frames(int frameCount, int blockCount, int blockSize, int wordCount, int seed)
        {
            Random random = new Random(seed);
            List<byte[]> frames = new List<byte[]>();
            int kinds = blockSize / 4;

            for (int f = 0; f < frameCount; f++)
            {
                bool[] stored = new bool[blockCount];
                for (int i = 0; i < blockCount; i++)
                {
                    stored[i] = random.Next(10) != 0;
                }

                MemoryStream frame = new MemoryStream();
                FrameVideoBlockMap.Write(stored, frame);
                uint[] previous = new uint[kinds];
                for (int i = 0; i < blockCount; i++)
                {
                    if (!stored[i])
                        continue;

                    for (int kind = 0; kind < kinds; kind++)
                    {
                        // One in 9 repeats the block before, and one in 20 is used once.
                        uint word;
                        int pick = random.Next(180);
                        if (pick < 20)
                            word = previous[kind];
                        else if (pick < 29)
                            word = (uint)random.Next() | 0x80000000u;
                        else
                            word = ((uint)kind << 28) + (uint)random.Next(wordCount);

                        frame.Write(BitConverter.GetBytes(word), 0, 4);
                        previous[kind] = word;
                    }
                }

                frames.Add(frame.ToArray());
            }

            return frames;
        }
    }
}
