using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Boludin stream files: the pass choice, the packer, and reading version 3 and version 2 files.</summary>
    public class FrameVideoBoludinStreamTests
    {
        const int Width = 32;
        const int Height = 32;
        const int BlockCount = Width / 4 * (Height / 4);
        const int FrameCount = 10;

        // The same rule holds for BC1 and BC7: on BC7's EmberAlpha, Boludin packed to 70.9% against LZ4's 78.9%, and on ShockingBG to 27.5% against 26.1%.
        [TestCase(FrameVideoLosslessPass.Auto, 709, 789, FrameVideoLosslessPass.Boludin)]
        [TestCase(FrameVideoLosslessPass.Auto, 275, 261, FrameVideoLosslessPass.Lz4)]
        [TestCase(FrameVideoLosslessPass.Auto, 500, 500, FrameVideoLosslessPass.Lz4)]
        [TestCase(FrameVideoLosslessPass.Boludin, 600, 500, FrameVideoLosslessPass.Boludin)]
        [TestCase(FrameVideoLosslessPass.Lz4, 400, 500, FrameVideoLosslessPass.Lz4)]
        [TestCase(FrameVideoLosslessPass.None, 400, 500, FrameVideoLosslessPass.None)]
        public void Pick_KeepsTheRequestedOrTheSmallerPass(FrameVideoLosslessPass requested, long boludinBytes, long lz4Bytes, FrameVideoLosslessPass expected)
        {
            Assert.AreEqual(expected, FrameVideoLosslessChoice.Pick(requested, boludinBytes, lz4Bytes));
        }

        [Test]
        public void TriesBoludin_OnlyForAutoOrBoludin()
        {
            Assert.IsTrue(FrameVideoLosslessChoice.TriesBoludin(FrameVideoLosslessPass.Auto));
            Assert.IsTrue(FrameVideoLosslessChoice.TriesBoludin(FrameVideoLosslessPass.Boludin));
            Assert.IsFalse(FrameVideoLosslessChoice.TriesBoludin(FrameVideoLosslessPass.Lz4));
            Assert.IsFalse(FrameVideoLosslessChoice.TriesBoludin(FrameVideoLosslessPass.None));
        }

        [Test]
        public void Describe_NamesTheKeptPassAndTheOneItBeat()
        {
            Assert.AreEqual("Boludin, 42.9% (LZ4: 58.4%)", FrameVideoLosslessChoice.Describe(FrameVideoLosslessPass.Boludin, 0.429, FrameVideoLosslessPass.Lz4, 0.584));
            Assert.AreEqual("LZ4, 58.4%", FrameVideoLosslessChoice.Describe(FrameVideoLosslessPass.Lz4, 0.584, FrameVideoLosslessPass.Auto, 0));
        }

        /// <summary>
        /// Frames of <see cref="BlockCount"/> blocks, about four in five stored, whose words repeat often enough to earn table positions,
        /// with some words used once.
        /// </summary>
        internal static List<bool[]> StoredFlags(out List<byte[]> blocks, int blockSize = 8)
        {
            Random random = new Random(11);
            List<bool[]> flags = new List<bool[]>();
            blocks = new List<byte[]>();

            for (int frame = 0; frame < FrameCount; frame++)
            {
                bool[] stored = new bool[BlockCount];
                MemoryStream data = new MemoryStream();
                for (int i = 0; i < BlockCount; i++)
                {
                    stored[i] = random.Next(5) != 0;
                    if (!stored[i])
                        continue;

                    for (int pair = 0; pair < blockSize / 8; pair++)
                    {
                        uint endpoints = random.Next(10) == 0 ? (uint)random.Next() : 0xE0000000u + (uint)random.Next(300);
                        uint selectors = random.Next(5) == 0 ? (uint)random.Next() : 0x50000000u + (uint)random.Next(30);
                        data.Write(BitConverter.GetBytes(endpoints), 0, 4);
                        data.Write(BitConverter.GetBytes(selectors), 0, 4);
                    }
                }

                flags.Add(stored);
                blocks.Add(data.ToArray());
            }

            return flags;
        }

        /// <summary>Writes the frames as an unpacked BC1 or BC7 stream file, in the current version.</summary>
        internal static byte[] UnpackedStream(List<bool[]> flags, List<byte[]> blocks, int blockSize = 8)
        {
            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                width = Width,
                height = Height,
                contentWidth = Width,
                contentHeight = Height,
                frameCount = flags.Count,
                framesPerSecond = 30,
                textureFormat = blockSize == 8 ? FrameVideoStreamFormat.Bc1TextureFormat : FrameVideoStreamFormat.Bc7TextureFormat,
                blockSize = blockSize,
                emptyBlock = new byte[blockSize],
            };

            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, header);
                for (int i = 0; i < flags.Count; i++)
                {
                    writer.WriteFrame(flags[i], blocks[i], 0);
                }

                writer.Finish();
                return stream.ToArray();
            }
        }

        /// <summary>Every frame of a stream file, unpacked.</summary>
        internal static List<byte[]> ReadAllFrames(Stream stream, FrameVideoStreamHeader header)
        {
            List<byte[]> frames = new List<byte[]>();
            byte[] packed = new byte[header.packedBufferSize];
            byte[] frameData = new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack];

            for (int i = 0; i < header.frameCount; i++)
            {
                int packedSize = FrameVideoStreamFormat.ReadFrame(stream, header, i, packed);
                int size = FrameVideoStreamFormat.UnpackFrame(header, i, packed, packedSize, frameData);
                frames.Add(frameData.Take(size).ToArray());
            }

            return frames;
        }

        internal static byte[] BoludinStream(byte[] source, out FrameVideoBoludinPacker packer)
        {
            using (MemoryStream input = new MemoryStream(source))
            using (MemoryStream scratch = new MemoryStream())
            using (MemoryStream output = new MemoryStream())
            {
                packer = FrameVideoBoludinPacker.Pack(input, scratch);
                packer.Write(output);
                return output.ToArray();
            }
        }

        [Test]
        public void PackThenRead_HeldFrames_ShareTheirBytesInTheBoludinStream()
        {
            // Frames 3 and 4 repeat frame 2, and frame 8 repeats frame 7, so the writer stores each run once.
            // The Boludin stream keeps them shared: 7 distinct offsets for 10 frames, and every frame reads back.
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            int[] heldFrames = { 3, 4, 8 };
            foreach (int held in heldFrames)
            {
                flags[held] = flags[held - 1];
                blocks[held] = blocks[held - 1];
            }

            byte[] source = UnpackedStream(flags, blocks);
            byte[] boludin = BoludinStream(source, out FrameVideoBoludinPacker packer);

            List<byte[]> expected;
            using (MemoryStream stream = new MemoryStream(source))
            {
                FrameVideoStreamHeader sourceHeader = FrameVideoStreamFormat.ReadHeader(stream);
                Assert.AreEqual(FrameCount - heldFrames.Length, sourceHeader.frameOffsets.Distinct().Count(), "the writer stores each held run once");
                expected = ReadAllFrames(stream, sourceHeader);
            }

            using (MemoryStream stream = new MemoryStream(boludin))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, read.compression);
                Assert.AreEqual(FrameCount - heldFrames.Length, read.frameOffsets.Distinct().Count());
                foreach (int held in heldFrames)
                {
                    Assert.AreEqual(read.frameOffsets[held - 1], read.frameOffsets[held], $"frame {held}");
                    Assert.AreEqual(read.packedFrameSizes[held - 1], read.packedFrameSizes[held], $"frame {held}");
                }

                // Each stored frame is in the file once.
                Assert.AreEqual(boludin.Length - read.frameDataStart, packer.packedBytes - read.boludinTables.storedSize);

                List<byte[]> frames = ReadAllFrames(stream, read);
                for (int i = 0; i < FrameCount; i++)
                {
                    CollectionAssert.AreEqual(expected[i], frames[i], $"frame {i}");
                }
            }
        }

        [Test]
        public void PackThenRead_Version3_GivesBackEveryFrame()
        {
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            byte[] source = UnpackedStream(flags, blocks);
            byte[] boludin = BoludinStream(source, out FrameVideoBoludinPacker packer);

            List<byte[]> expected;
            using (MemoryStream stream = new MemoryStream(source))
            {
                expected = ReadAllFrames(stream, FrameVideoStreamFormat.ReadHeader(stream));
            }

            using (MemoryStream stream = new MemoryStream(boludin))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(3, read.version);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, read.compression);
                Assert.AreEqual(2, read.boludinTables.kindCount);
                CollectionAssert.AreEqual(packer.header.boludinTables.words[0], read.boludinTables.words[0]);
                CollectionAssert.AreEqual(packer.header.boludinTables.words[1], read.boludinTables.words[1]);
                Assert.AreEqual(boludin.Length - read.frameDataStart, packer.packedBytes - read.boludinTables.storedSize);

                List<byte[]> frames = ReadAllFrames(stream, read);
                for (int i = 0; i < FrameCount; i++)
                {
                    CollectionAssert.AreEqual(expected[i], frames[i], $"frame {i}");
                }
            }

            // The packer reports what it compared: the unpacked source, and Boludin smaller than it.
            Assert.AreEqual(packer.unpackedBytes, packer.sourceBytes);
            Assert.Less(packer.packedBytes, packer.sourceBytes);
        }

        [Test]
        public void ReadFrame_OneFrameOfABoludinStream_ReadsOnlyThatFramesBytes()
        {
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            byte[] source = UnpackedStream(flags, blocks);
            byte[] boludin = BoludinStream(source, out FrameVideoBoludinPacker _);

            List<byte[]> expected;
            using (MemoryStream stream = new MemoryStream(source))
            {
                expected = ReadAllFrames(stream, FrameVideoStreamFormat.ReadHeader(stream));
            }

            using (CountingStream stream = new CountingStream(boludin))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);
                long headerBytes = stream.bytesRead;

                // A seek to frame 7 reads frame 7's bytes and nothing else, since the tables came with the header.
                byte[] packed = new byte[read.packedBufferSize];
                byte[] frameData = new byte[read.largestFrameSize + FrameVideoLz4Decoder.Slack];
                int packedSize = FrameVideoStreamFormat.ReadFrame(stream, read, 7, packed);
                int size = FrameVideoStreamFormat.UnpackFrame(read, 7, packed, packedSize, frameData);

                Assert.AreEqual(read.packedFrameSizes[7], stream.bytesRead - headerBytes);
                CollectionAssert.AreEqual(expected[7], frameData.Take(size).ToArray());
            }
        }

        [Test]
        public void ReadHeader_Version2Stream_StillReads()
        {
            // The version 2 layout is version 3's without Boludin, so an unpacked stream with its version set to 2 is a version 2 file.
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            byte[] source = UnpackedStream(flags, blocks);
            byte[] version2 = (byte[])source.Clone();
            BitConverter.GetBytes(2).CopyTo(version2, 4);

            using (MemoryStream current = new MemoryStream(source))
            using (MemoryStream old = new MemoryStream(version2))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(old);
                Assert.AreEqual(2, read.version);
                Assert.IsNull(read.boludinTables);

                List<byte[]> expected = ReadAllFrames(current, FrameVideoStreamFormat.ReadHeader(current));
                List<byte[]> frames = ReadAllFrames(old, read);
                for (int i = 0; i < FrameCount; i++)
                {
                    CollectionAssert.AreEqual(expected[i], frames[i], $"frame {i}");
                }
            }
        }

        [Test]
        public void ReadHeader_BoludinInAVersion2Header_Throws()
        {
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            byte[] boludin = BoludinStream(UnpackedStream(flags, blocks), out FrameVideoBoludinPacker _);
            BitConverter.GetBytes(2).CopyTo(boludin, 4);

            using (MemoryStream stream = new MemoryStream(boludin))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void ReadHeader_NonZeroWordTableFlags_Throws()
        {
            // The tables follow the 11 fixed fields (44 bytes) and the 8-byte empty block: the reserved flags field at 52, always 0.
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            byte[] boludin = BoludinStream(UnpackedStream(flags, blocks), out FrameVideoBoludinPacker _);
            Assert.AreEqual(0, BitConverter.ToInt32(boludin, 52));
            BitConverter.GetBytes(1).CopyTo(boludin, 52);

            using (MemoryStream stream = new MemoryStream(boludin))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void ReadHeader_WordTableCountPastTheFile_Throws()
        {
            // The tables follow the 11 fixed fields (44 bytes) and the 8-byte empty block: the reserved flags field at 52, then the endpoint word count at 56.
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks);
            byte[] boludin = BoludinStream(UnpackedStream(flags, blocks), out FrameVideoBoludinPacker _);
            BitConverter.GetBytes(60000).CopyTo(boludin, 56);

            using (MemoryStream stream = new MemoryStream(boludin))
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void PackThenRead_Bc7Version3_GivesBackEveryFrameWithFourWordTables()
        {
            List<bool[]> flags = StoredFlags(out List<byte[]> blocks, 16);
            byte[] source = UnpackedStream(flags, blocks, 16);
            byte[] boludin = BoludinStream(source, out FrameVideoBoludinPacker packer);

            List<byte[]> expected;
            using (MemoryStream stream = new MemoryStream(source))
            {
                expected = ReadAllFrames(stream, FrameVideoStreamFormat.ReadHeader(stream));
            }

            using (MemoryStream stream = new MemoryStream(boludin))
            {
                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, read.compression);
                Assert.AreEqual(16, read.blockSize);
                Assert.AreEqual(4, read.boludinTables.kindCount);
                Assert.AreEqual(4 * FrameVideoBoludin.TableLength, read.boludinTables.table.Length);
                for (int kind = 0; kind < 4; kind++)
                {
                    CollectionAssert.AreEqual(packer.header.boludinTables.words[kind], read.boludinTables.words[kind], $"kind {kind}");
                }

                List<byte[]> frames = ReadAllFrames(stream, read);
                for (int i = 0; i < FrameCount; i++)
                {
                    CollectionAssert.AreEqual(expected[i], frames[i], $"frame {i}");
                }
            }

            Assert.Less(packer.packedBytes, packer.sourceBytes);
        }

        /// <summary>A read-only memory stream that counts the bytes read from it.</summary>
        sealed class CountingStream : MemoryStream
        {
            public long bytesRead;

            public CountingStream(byte[] bytes) : base(bytes, false)
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = base.Read(buffer, offset, count);
                bytesRead += read;
                return read;
            }

            public override int ReadByte()
            {
                int read = base.ReadByte();
                if (read >= 0)
                    bytesRead++;

                return read;
            }
        }
    }
}
