using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Boludin on several threads: the same tables and the same stream file as on one.</summary>
    public class FrameVideoBoludinThreadTests
    {
        // 155 frames of 4,096 BC1 blocks, about 9 in 10 stored, draw about 480,000 words per kind from 120,000, about 4 uses each. So many words tie,
        // and more than 256 + 65,536 are used at least 3 times: the table keeps only the most used, and the cut falls among tied words.
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(7)]
        public void Build_Bc1OnAnyThreadCount_GivesTheTablesTheRulesGive(int threadCount)
        {
            const int blockCount = 4096;
            List<byte[]> frames = Frames(155, blockCount, FrameVideoBoludin.Bc1BlockSize, 120000, 3);
            List<int> sizes = frames.Select(frame => frame.Length).ToList();

            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sizes, blockCount, FrameVideoBoludin.Bc1BlockSize, false, threadCount);

            Assert.AreEqual(0, tables.flags);
            for (int kind = 0; kind < 2; kind++)
            {
                CollectionAssert.AreEqual(PlainTableByTheRules(frames, blockCount, FrameVideoBoludin.Bc1BlockSize, kind), tables.words[kind], $"kind {kind}");
            }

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

            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sizes, blockCount, FrameVideoBoludin.Bc7BlockSize, false, threadCount);

            for (int kind = 0; kind < 4; kind++)
            {
                CollectionAssert.AreEqual(PlainTableByTheRules(frames, blockCount, FrameVideoBoludin.Bc7BlockSize, kind), tables.words[kind], $"kind {kind}");
            }
        }

        [Test]
        public void Build_WithLookbackOnSeveralThreads_GivesTheTablesOfOneThread()
        {
            const int blockCount = 2048;
            List<byte[]> frames = Frames(9, blockCount, FrameVideoBoludin.Bc1BlockSize, 3000, 9);
            List<int> sizes = frames.Select(frame => frame.Length).ToList();

            FrameVideoBoludinTables one = FrameVideoBoludinTables.Build(frames, sizes, blockCount, FrameVideoBoludin.Bc1BlockSize, true, 1);
            FrameVideoBoludinTables five = FrameVideoBoludinTables.Build(frames, sizes, blockCount, FrameVideoBoludin.Bc1BlockSize, true, 5);

            Assert.AreEqual(one.flags, five.flags);
            CollectionAssert.AreEqual(one.words[0], five.words[0]);
            CollectionAssert.AreEqual(one.words[1], five.words[1]);
        }

        // 7 frames is no multiple of 2, 3 or 4. Frame 4 shares frame 3's bytes in the source, as a held frame does.
        [TestCase(FrameVideoBoludin.Bc1BlockSize)]
        [TestCase(FrameVideoBoludin.Bc7BlockSize)]
        public void Pack_OnAnyThreadCount_WritesTheSameStreamAndPacksAHeldFrameOnce(int blockSize)
        {
            const int blockCount = 512;
            List<byte[]> frames = Frames(7, blockCount, blockSize, 400, 21);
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
            // The bake passes Burst entry points as kernels. Kernels that count their calls and forward to the managed loops stand in for them:
            // each loop runs, and the stream is the one the managed kernels write on 3 threads. On one thread, words drawn from 100,000 give
            // the one count table per kind over 2,048 distinct words, so the table, 4,096 slots at first and never more than half full, grows.
            const int blockCount = 512;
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

        /// <summary>
        /// Writes the frames as an unpacked stream file, then points frame 4's table entry at frame 3's bytes, as a held frame's is.
        /// An unpacked stream's table starts after 11 32-bit fields and the empty block, 16 bytes per frame: the offset, the packed size, the size.
        /// </summary>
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

            int table = 11 * 4 + blockSize;
            Buffer.BlockCopy(bytes, table + 3 * 16, bytes, table + 4 * 16, 8);
            return bytes;
        }

        /// <summary>
        /// One kind's plain table as its rules say, counted the plain way: a use is a word that differs from the word of its kind in the block before,
        /// in the same frame. Most used first, ties by smaller word. The 256 most used take the 1-byte positions. Of the next 65,536 words,
        /// those used at least 3 times take the 2-byte positions, after the 1-byte ones padded with the first word.
        /// </summary>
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
                while (table.Count < 256)
                {
                    table.Add(table[0]);
                }

                table.AddRange(warm);
            }

            return table.ToArray();
        }

        /// <summary>
        /// Frames of <paramref name="blockCount"/> blocks, about 9 in 10 stored. Each word comes from <paramref name="wordCount"/> words of its kind,
        /// one in 9 repeats the block before's word of its kind, and one in 20 is a word used once.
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
