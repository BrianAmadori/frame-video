using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using UnityEditor;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Packs frames with the encoder the bake uses, the port of LZ4 1.9.4's high-compression encoder, and checks it against K4os.Compression.LZ4,
    /// which packed the bake's frames before and stays here as the reference. Unpacks them with the package's own decoder, managed and through Burst.
    /// </summary>
    public class FrameVideoLz4EncoderTests
    {
        [Test]
        public void BurstDefine_MatchesTheInstalledBurst()
        {
            bool isBurstLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "Unity.Burst");

            Assert.AreEqual(isBurstLoaded, FrameVideoFrameUnpacker.HasBurst, "FRAME_VIDEO_BURST must be defined exactly when com.unity.burst is installed.");
        }

        [Test]
        public void Pack_ThenDecode_GivesTheFrameBack()
        {
            foreach (byte[] frame in RandomFrames(50, 1234))
            {
                byte[] packed = new byte[FrameVideoLz4Encoder.MaximumPackedSize(frame.Length)];
                int packedSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, packed, packed.Length);
                Assert.Greater(packedSize, 0, "The encoder didn't pack the frame.");

                byte[] exact = new byte[frame.Length];
                Assert.AreEqual(frame.Length, FrameVideoLz4Decoder.Decode(packed, packedSize, exact, exact.Length), "copying exactly");
                CollectionAssert.AreEqual(frame, exact, "copying exactly");

                byte[] fast = new byte[frame.Length + FrameVideoLz4Decoder.Slack];
                Assert.AreEqual(frame.Length, FrameVideoLz4Decoder.Decode(packed, packedSize, fast, frame.Length, fast.Length), "with slack");
                CollectionAssert.AreEqual(frame, fast.Take(frame.Length).ToArray(), "with slack");
            }
        }

        [Test]
        public void Pack_GivesTheBytesK4osGives()
        {
            // The streams baked before were packed by K4os at level 9 HC. The port writes the same bytes, at one byte less than the frame
            // (as the stream writer asks) and with room for any block.
            foreach (byte[] frame in RandomFrames(50, 9012))
            {
                foreach (int capacity in new[] { frame.Length - 1, FrameVideoLz4Encoder.MaximumPackedSize(frame.Length) })
                {
                    byte[] port = new byte[capacity];
                    byte[] k4os = new byte[capacity];

                    int portSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, port, capacity);
                    int k4osSize = K4os.Compression.LZ4.LZ4Codec.Encode(frame, 0, frame.Length, k4os, 0, capacity, K4os.Compression.LZ4.LZ4Level.L09_HC);

                    if (k4osSize <= 0)
                    {
                        Assert.AreEqual(0, portSize, $"K4os didn't fit a {frame.Length}-byte frame in {capacity} bytes");
                        continue;
                    }

                    Assert.AreEqual(k4osSize, portSize, $"a {frame.Length}-byte frame in {capacity} bytes");
                    CollectionAssert.AreEqual(k4os.Take(k4osSize), port.Take(portSize), $"a {frame.Length}-byte frame in {capacity} bytes");
                }
            }
        }

        [Test]
        public void Pack_SameFrameTwice_GivesTheSameBytes()
        {
            // A frame that repeats the one before packs to the same bytes, whatever the destination held before.
            Random random = new Random(42);

            foreach (byte[] frame in RandomFrames(50, 5678))
            {
                byte[] first = new byte[frame.Length];
                byte[] second = new byte[frame.Length];
                random.NextBytes(first);
                random.NextBytes(second);

                int firstSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, first, frame.Length - 1);
                int secondSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, second, frame.Length - 1);

                Assert.AreEqual(firstSize, secondSize);
                CollectionAssert.AreEqual(first.Take(Math.Max(firstSize, 0)), second.Take(Math.Max(secondSize, 0)));
            }
        }

        [Test]
        public void Pack_FrameThatDoesntShrink_DoesntFitOneByteLess()
        {
            // FrameVideoStreamWriter gives the packer one byte less than the frame, and stores the frame unpacked when the block doesn't fit.
            byte[] noise = new byte[4096];
            new Random(7).NextBytes(noise);

            int packedSize = FrameVideoLz4Encoder.Pack(noise, noise.Length, new byte[noise.Length - 1], noise.Length - 1);

            Assert.LessOrEqual(packedSize, 0);
        }

#if FRAME_VIDEO_BURST
        [Test]
        public void Unpack_OnAWorkerThread_RunsAsBurstCompiledCode()
        {
            bool wasEnabled = Unity.Burst.BurstCompiler.Options.EnableBurstCompilation;
            Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = true;

            try
            {
                WorkerResult result = UnpackOnWorkerThread(100);

                Assert.IsTrue(result.unpackedTheFrame, "The frame unpacked to different bytes on the worker thread.");
                Assert.AreEqual(1, result.isBurst, "The decoder ran as managed code on the worker thread with Burst on.");
            }
            finally
            {
                Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = wasEnabled;
            }
        }

        [Test]
        public void Pack_OnAWorkerThread_RunsAsBurstCompiledCode()
        {
            bool wasEnabled = Unity.Burst.BurstCompiler.Options.EnableBurstCompilation;
            Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = true;

            try
            {
                int isBurst = 0;
                Thread thread = new Thread(() =>
                {
                    // Burst may still be compiling at first, so it tries for up to 10 s.
                    for (int i = 0; i < 100; i++)
                    {
                        FrameVideoLz4HcBurst.IsBurst(ref isBurst);
                        if (isBurst == 1)
                            break;

                        Thread.Sleep(100);
                    }
                })
                {
                    Name = "LZ4 pack test",
                    IsBackground = true,
                };

                thread.Start();
                Assert.IsTrue(thread.Join(60000), "The worker thread didn't finish in 60 s.");
                Assert.AreEqual(1, isBurst, "The encoder ran as managed code on the worker thread with Burst on.");
            }
            finally
            {
                Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = wasEnabled;
            }
        }
#else
        [Test]
        public void Unpack_WithoutBurst_RunsAsManagedCode()
        {
            WorkerResult result = UnpackOnWorkerThread(1);

            Assert.IsTrue(result.unpackedTheFrame, "The frame unpacked to different bytes on the worker thread.");
            Assert.AreEqual(0, result.isBurst);
        }
#endif

        [Test]
        public void BakeFrames_PacksEachFrameThatShrinks()
        {
            string folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            FrameVideo video = TestFrameVideos.BakeFlatColors(folder, "Flat", 3, losslessPass: FrameVideoLosslessPass.Lz4);

            try
            {
                using (FileStream stream = File.OpenRead(video.streamPathOverride))
                {
                    FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);

                    Assert.AreEqual(FrameVideoStreamFormat.CompressionLz4, header.compression);
                    byte[] previous = null;

                    for (int frame = 0; frame < header.frameCount; frame++)
                    {
                        Assert.Less(header.packedFrameSizes[frame], header.frameSizes[frame], $"frame {frame} wasn't packed");

                        // A flat color compresses every block alike, so the frame expands to one block repeated, unlike the frame before.
                        int size = TestFrameVideos.ReadUnpackedFrame(stream, header, frame, out byte[] frameData);
                        byte[] expanded = new byte[header.expandedFrameSize];
                        FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);

                        for (int i = header.blockSize; i < expanded.Length; i++)
                        {
                            Assert.AreEqual(expanded[i % header.blockSize], expanded[i], $"frame {frame}, byte {i}");
                        }

                        Assert.IsFalse(previous != null && previous.SequenceEqual(expanded), $"frame {frame} repeats the frame before");
                        previous = expanded;
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(video);
                Directory.Delete(folder, true);
            }
        }

        struct WorkerResult
        {
            public int isBurst;
            public bool unpackedTheFrame;
        }

        /// <summary>
        /// On a new thread, calls <see cref="FrameVideoFrameUnpacker.IsBurst"/> until it reports Burst-compiled code or runs out of tries,
        /// 100 ms apart, while Burst may still be compiling, then unpacks one packed frame through <see cref="FrameVideoFrameUnpacker.Unpack"/>.
        /// </summary>
        static WorkerResult UnpackOnWorkerThread(int tries)
        {
            byte[] frame = RandomFrames(1, 3)[0];
            byte[] packed = new byte[FrameVideoLz4Encoder.MaximumPackedSize(frame.Length)];
            int packedSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, packed, packed.Length);
            FrameVideoStreamHeader header = new FrameVideoStreamHeader { frameSizes = new[] { frame.Length } };

            WorkerResult result = new WorkerResult();
            Exception failure = null;

            Thread thread = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < tries; i++)
                    {
                        FrameVideoFrameUnpacker.IsBurst(ref result.isBurst);
                        if (result.isBurst == 1 || i == tries - 1)
                            break;

                        Thread.Sleep(100);
                    }

                    byte[] frameData = new byte[frame.Length + FrameVideoLz4Decoder.Slack];
                    int size = FrameVideoFrameUnpacker.Unpack(header, 0, packed, packedSize, frameData);
                    result.unpackedTheFrame = size == frame.Length && frameData.Take(size).SequenceEqual(frame);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            })
            {
                Name = "LZ4 unpack test",
                IsBackground = true,
            };

            thread.Start();
            Assert.IsTrue(thread.Join(60000), "The worker thread didn't finish in 60 s.");

            if (failure != null)
                throw new Exception("The worker thread threw.", failure);

            return result;
        }

        /// <summary>
        /// Frames as the bake writes them: a block map over random stored flags, then BC1-sized blocks of random bytes,
        /// a third of them repeating an earlier block, so they pack.
        /// </summary>
        static List<byte[]> RandomFrames(int count, int seed)
        {
            Random random = new Random(seed);
            List<byte[]> frames = new List<byte[]>(count);
            List<int> runs = new List<int>();

            for (int f = 0; f < count; f++)
            {
                bool[] storedBlocks = new bool[random.Next(16, 8192)];
                for (int i = 0; i < storedBlocks.Length; i++)
                {
                    storedBlocks[i] = random.Next(4) != 0;
                }

                using (MemoryStream stream = new MemoryStream())
                {
                    FrameVideoBlockMap.Write(storedBlocks, stream, runs);
                    List<byte[]> blocks = new List<byte[]>();

                    foreach (bool isStored in storedBlocks)
                    {
                        if (!isStored)
                            continue;

                        byte[] block = new byte[8];
                        if (blocks.Count > 0 && random.Next(3) == 0)
                            block = blocks[random.Next(blocks.Count)];
                        else
                            random.NextBytes(block);

                        blocks.Add(block);
                        stream.Write(block, 0, block.Length);
                    }

                    frames.Add(stream.ToArray());
                }
            }

            return frames;
        }
    }
}
