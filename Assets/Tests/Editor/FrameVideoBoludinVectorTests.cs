using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBoludinVectorTests
    {
        /// <summary>
        /// Packs BC1 or BC7 frames of every small stored count, odd and even, and checks both vector decoders give the same bytes as the scalar one.
        /// Through Burst, each takes its vector loop where the CPU has it, and the scalar loop elsewhere. Without Burst both take the scalar loop.
        /// </summary>
        [TestCase(FrameVideoBoludin.Bc1BlockSize)]
        [TestCase(FrameVideoBoludin.Bc7BlockSize)]
        public unsafe void Decode_GivesTheScalarDecodersBytes(int blockSize)
        {
            Random random = new Random(3);
            const int blockCount = 40;
            int kindCount = blockSize >> 2;
            List<byte[]> frames = new List<byte[]>();

            for (int storedCount = 1; storedCount <= blockCount; storedCount++)
            {
                bool[] stored = new bool[blockCount];
                foreach (int block in Enumerable.Range(0, blockCount).OrderBy(i => random.Next()).Take(storedCount))
                {
                    stored[block] = true;
                }

                MemoryStream frame = new MemoryStream();
                FrameVideoBlockMap.Write(stored, frame);
                byte[] previous = null;
                for (int i = 0; i < storedCount; i++)
                {
                    // Mostly table words, some words used once, and some whole blocks that repeat the previous one.
                    byte[] block = new byte[blockSize];
                    for (int kind = 0; kind < kindCount; kind++)
                    {
                        uint word = random.Next(5) == 0 ? (uint)random.Next() : ((uint)kind << 28) + (uint)random.Next(kind == 0 ? 400 : 20);
                        BitConverter.GetBytes(word).CopyTo(block, 4 * kind);
                    }

                    if (previous != null && random.Next(3) == 0)
                        block = previous;

                    frame.Write(block, 0, blockSize);
                    previous = block;
                }

                frames.Add(frame.ToArray());
            }

            // Every frame three times, so most words reach the 3 uses a 2-byte position needs.
            List<byte[]> bakeFrames = frames.Concat(frames).Concat(frames).ToList();
            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(bakeFrames, bakeFrames.Select(frame => frame.Length).ToList(), blockCount, blockSize);
            Assert.AreEqual(0, tables.flags);
            Assert.AreEqual(kindCount, tables.kindCount);

            byte* lookup = FrameVideoBoludinSsse3.Lookup;
            byte[] packed = null;

            foreach (byte[] frame in frames)
            {
                int size = FrameVideoBoludin.Encode(frame, frame.Length, blockCount, tables, ref packed);
                byte[] source = new byte[size + FrameVideoBoludin.Slack];
                Buffer.BlockCopy(packed, 0, source, 0, size);

                byte[] scalar = new byte[frame.Length];
                byte[] vector = new byte[frame.Length];
                byte[] neon = new byte[frame.Length];
                Assert.AreEqual(frame.Length, FrameVideoBoludin.Decode(source, size, scalar, frame.Length, blockCount, tables));

                int written;
                int neonWritten;
                fixed (byte* from = source)
                fixed (byte* to = vector)
                fixed (byte* toNeon = neon)
                fixed (uint* table = tables.table)
                {
                    written = FrameVideoBoludinSsse3.Unpack(from, size, to, frame.Length, blockCount, blockSize, table, tables.flags, lookup);
                    neonWritten = FrameVideoBoludinNeon.Unpack(from, size, toNeon, frame.Length, blockCount, blockSize, table, tables.flags, lookup);
                }

                Assert.AreEqual(frame.Length, written);
                Assert.AreEqual(frame.Length, neonWritten);
                CollectionAssert.AreEqual(frame, scalar);
                CollectionAssert.AreEqual(frame, vector);
                CollectionAssert.AreEqual(frame, neon);
            }
        }
    }
}
