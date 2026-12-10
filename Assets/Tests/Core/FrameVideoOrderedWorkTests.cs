using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Packing frames on several threads: the ordered work, and stream files written through it.</summary>
    public class FrameVideoOrderedWorkTests
    {
        [TestCase(1)]
        [TestCase(3)]
        [TestCase(4)]
        public void Add_WorkEndingOutOfOrder_FinishesInTheOrderAdded(int threadCount)
        {
            // Item i sleeps (10 - i) ms, so later items end first, yet 0 through 9 finish in order, and every one finishes.
            List<int> finished = new List<int>();
            using (FrameVideoOrderedWork<int[]> work = new FrameVideoOrderedWork<int[]>(threadCount, item => Thread.Sleep(10 - item[0]), item => finished.Add(item[0])))
            {
                for (int i = 0; i < 10; i++)
                {
                    work.Add(new[] { i });
                }

                work.FinishAll();
            }

            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, finished);
        }

        [Test]
        public void Add_NeverHasMoreThanTheThreadCountInFlight()
        {
            // With 3 threads, the 4th Add waits for the 1st item, so at most 3 work at once over 20 items.
            int running = 0;
            int mostRunning = 0;
            using (FrameVideoOrderedWork<object> work = new FrameVideoOrderedWork<object>(3, _ =>
                   {
                       int now = Interlocked.Increment(ref running);
                       InterlockedMax(ref mostRunning, now);
                       Thread.Sleep(2);
                       Interlocked.Decrement(ref running);
                   }, _ => { }))
            {
                for (int i = 0; i < 20; i++)
                {
                    work.Add(new object());
                }

                work.FinishAll();
            }

            Assert.That(mostRunning <= 3, $"{mostRunning} items worked at once");
        }

        [Test]
        public void FinishAll_WorkThatThrew_ThrowsItsOwnExceptionAfterFinishingTheItemsBefore()
        {
            // Item 2's work throws IOException. Items 0 and 1 finish, then FinishAll throws the IOException itself, not an AggregateException.
            List<int> finished = new List<int>();
            using (FrameVideoOrderedWork<int[]> work = new FrameVideoOrderedWork<int[]>(4, item =>
                   {
                       if (item[0] == 2)
                           throw new IOException("disk full");
                   }, item => finished.Add(item[0])))
            {
                IOException thrown = Assert.Throws<IOException>(() =>
                {
                    for (int i = 0; i < 4; i++)
                    {
                        work.Add(new[] { i });
                    }

                    work.FinishAll();
                });

                Assert.AreEqual("disk full", thrown.Message);
            }

            CollectionAssert.AreEqual(new[] { 0, 1 }, finished);
        }

        // 7 frames is no multiple of 2, 3, 4 or 8.
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(8)]
        public void PackOnThreads_WritesTheSameFileAsWritingFrameByFrame(int threadCount)
        {
            // 7 BC1 frames of 16x8 (8 blocks), frame 4 the same as frame 3. The packer stands in for LZ4: it fits a frame of even size into size - 1 bytes,
            // and fails an odd one, which is then stored unpacked. Packed with the ordered work, the file is the one WriteFrame writes, byte for byte,
            // and frame 4, a held frame, shares frame 3's bytes on threads too.
            List<bool[]> flags = Frames(out List<byte[]> blocks);

            byte[] oneByOne = WriteStream(flags, blocks, 0);
            byte[] onThreads = WriteStream(flags, blocks, threadCount);

            CollectionAssert.AreEqual(oneByOne, onThreads);

            using (MemoryStream stream = new MemoryStream(onThreads))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                Assert.AreEqual(7, header.frameCount);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionLz4, header.compression);

                long offset = 0;
                for (int i = 0; i < 7; i++)
                {
                    int size = header.frameSizes[i];
                    int expectedPacked = size % 2 == 0 ? size - 1 : size;
                    Assert.AreEqual(expectedPacked, header.packedFrameSizes[i], $"frame {i}");
                    if (i == 4)
                    {
                        Assert.AreEqual(header.frameOffsets[3], header.frameOffsets[i], "frame 4 is held, so it shares frame 3's bytes");
                        continue;
                    }

                    Assert.AreEqual(offset, header.frameOffsets[i], $"frame {i}");
                    offset += expectedPacked;
                }

                Assert.AreEqual(header.frameSizes[3], header.frameSizes[4]);
                Assert.AreEqual(header.frameDataStart + offset, onThreads.Length, "the file holds frame 3's bytes once");
            }
        }

        /// <summary>Stands in for LZ4: fits a frame of even size into size - 1 bytes, each byte mixed with its position, and fails an odd one.</summary>
        static int EvenSizePacker(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            // The last byte decides how long the frame takes, so frames end out of order.
            Thread.Sleep(source[sourceLength - 1] % 4);

            if (sourceLength % 2 != 0 || destinationLength < sourceLength - 1)
                return 0;

            for (int i = 0; i < sourceLength - 1; i++)
            {
                destination[i] = (byte)(source[i] ^ (i * 7));
            }

            return sourceLength - 1;
        }

        static List<bool[]> Frames(out List<byte[]> blocks)
        {
            Random random = new Random(5);
            List<bool[]> flags = new List<bool[]>();
            blocks = new List<byte[]>();

            for (int frame = 0; frame < 7; frame++)
            {
                if (frame == 4)
                {
                    flags.Add(flags[3]);
                    blocks.Add(blocks[3]);
                    continue;
                }

                bool[] stored = new bool[8];
                int storedCount = 0;
                for (int i = 0; i < 8; i++)
                {
                    stored[i] = random.Next(3) != 0;
                    if (stored[i])
                        storedCount++;
                }

                byte[] data = new byte[storedCount * 8];
                random.NextBytes(data);
                flags.Add(stored);
                blocks.Add(data);
            }

            return flags;
        }

        /// <summary>Writes the frames with <see cref="EvenSizePacker"/>: frame by frame with 0 threads, or through the ordered work.</summary>
        static byte[] WriteStream(List<bool[]> flags, List<byte[]> blocks, int threadCount)
        {
            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                width = 16,
                height = 8,
                contentWidth = 16,
                contentHeight = 8,
                framesPerSecond = 30,
                textureFormat = FrameVideoStreamFormat.Bc1TextureFormat,
                blockSize = 8,
                emptyBlock = new byte[8],
            };

            using (MemoryStream stream = new MemoryStream())
            using (MemoryStream frameData = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, frameData, header, EvenSizePacker);
                List<int> runs = new List<int>();

                if (threadCount == 0)
                {
                    for (int i = 0; i < flags.Count; i++)
                    {
                        writer.WriteFrame(flags[i], blocks[i], 0);
                    }
                }
                else
                {
                    using (FrameVideoOrderedWork<FrameVideoPendingFrame> packing = new FrameVideoOrderedWork<FrameVideoPendingFrame>(threadCount, writer.PackFrame, writer.CommitFrame))
                    {
                        for (int i = 0; i < flags.Count; i++)
                        {
                            FrameVideoBlockMap.GetRuns(flags[i], runs);
                            FrameVideoPendingFrame frame = new FrameVideoPendingFrame();
                            writer.PrepareFrame(runs, blocks[i], 0, frame);
                            packing.Add(frame);
                        }

                        packing.FinishAll();
                    }
                }

                writer.Finish();
                return stream.ToArray();
            }
        }

        static void InterlockedMax(ref int target, int value)
        {
            int seen = Volatile.Read(ref target);
            while (value > seen)
            {
                int previous = Interlocked.CompareExchange(ref target, value, seen);
                if (previous == seen)
                    return;

                seen = previous;
            }
        }
    }
}
