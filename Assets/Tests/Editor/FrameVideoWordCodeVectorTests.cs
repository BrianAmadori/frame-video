using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoWordCodeVectorTests
    {
        /// <summary>
        /// Packs frames of every small stored count, odd and even, and checks both vector decoders give the same bytes as the scalar one.
        /// Through Burst, each takes its vector loop where the CPU has it, and the scalar loop elsewhere. Without Burst both take the scalar loop.
        /// </summary>
        [Test]
        public unsafe void Decode_GivesTheScalarDecodersBytes()
        {
            Random random = new Random(3);
            const int blockCount = 40;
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
                for (int i = 0; i < storedCount; i++)
                {
                    // Mostly table words, some repeats of the previous block, and some words used once.
                    uint endpoints = random.Next(6) == 0 ? (uint)random.Next() : (uint)random.Next(400);
                    uint selectors = random.Next(4) == 0 ? (uint)random.Next() : 0x50000000u + (uint)random.Next(20);
                    frame.Write(BitConverter.GetBytes(endpoints), 0, 4);
                    frame.Write(BitConverter.GetBytes(selectors), 0, 4);

                    if (random.Next(3) == 0 && i + 1 < storedCount)
                    {
                        frame.Write(BitConverter.GetBytes(endpoints), 0, 4);
                        frame.Write(BitConverter.GetBytes(selectors), 0, 4);
                        i++;
                    }
                }

                frames.Add(frame.ToArray());
            }

            // Every frame three times, so most words reach the 3 uses a 2-byte position needs.
            List<byte[]> bakeFrames = frames.Concat(frames).Concat(frames).ToList();
            FrameVideoWordTables tables = FrameVideoWordTables.Build(bakeFrames, bakeFrames.Select(frame => frame.Length).ToList(), blockCount);
            Assert.AreEqual(0, tables.flags);

            byte* lookup = FrameVideoWordCodeVectors.Lookup;
            byte[] packed = null;

            foreach (byte[] frame in frames)
            {
                int size = FrameVideoWordCodes.Encode(frame, frame.Length, blockCount, tables, ref packed);
                byte[] source = new byte[size + FrameVideoWordCodes.Slack];
                Buffer.BlockCopy(packed, 0, source, 0, size);

                byte[] scalar = new byte[frame.Length];
                byte[] vector = new byte[frame.Length];
                byte[] neon = new byte[frame.Length];
                Assert.AreEqual(frame.Length, FrameVideoWordCodes.Decode(source, size, scalar, frame.Length, blockCount, tables));

                int written;
                int neonWritten;
                fixed (byte* from = source)
                fixed (byte* to = vector)
                fixed (byte* toNeon = neon)
                fixed (uint* endpointTable = tables.endpointTable)
                fixed (uint* selectorTable = tables.selectorTable)
                {
                    written = FrameVideoWordCodeVectors.Unpack(from, size, to, frame.Length, blockCount, endpointTable, selectorTable, tables.flags, lookup);
                    neonWritten = FrameVideoWordCodeNeon.Unpack(from, size, toNeon, frame.Length, blockCount, endpointTable, selectorTable, tables.flags, lookup);
                }

                Assert.AreEqual(frame.Length, written);
                Assert.AreEqual(frame.Length, neonWritten);
                CollectionAssert.AreEqual(frame, neon);
                CollectionAssert.AreEqual(frame, scalar);
                CollectionAssert.AreEqual(frame, vector);
            }
        }
    }
}
