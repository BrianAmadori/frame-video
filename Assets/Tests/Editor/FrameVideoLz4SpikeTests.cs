using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using K4os.Compression.LZ4;
using NUnit.Framework;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Phase 0 of the LZ4 plan (frame-video-lz4.md, section 9): each test settles one check with a pass or a fail.
    /// P1, P2 and P3 run anywhere. P2b's real-stream case and P4 need the game's frame videos, and are ignored without them.
    /// </summary>
    public class FrameVideoLz4SpikeTests
    {
        const string LogPrefix = "[LZ4 spike] ";

        // P1: the runtime assembly defines FRAME_VIDEO_BURST exactly when com.unity.burst is installed.
        [Test]
        public void P1_BurstDefine_MatchesTheInstalledBurst()
        {
            bool isBurstLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "Unity.Burst");
            bool hasBurst = FrameVideoFrameUnpacker.HasBurst;

            Log($"P1: Unity.Burst loaded {isBurstLoaded}, FRAME_VIDEO_BURST defined {hasBurst}.");
            Assert.AreEqual(isBurstLoaded, hasBurst, "FRAME_VIDEO_BURST must be defined exactly when Unity.Burst is installed.");
        }

        // P2: K4os loads and packs at every level the plan uses, and the hand-written decoder unpacks its output byte for byte.
        [Test]
        public void P2_K4osPacks_AndTheDecodersUnpackByteForByte([Values(LZ4Level.L00_FAST, LZ4Level.L09_HC, LZ4Level.L12_MAX)] LZ4Level level)
        {
            List<byte[]> frames = SyntheticFrames(50, 1234);
            frames.Add(SyntheticFrame(new Random(99), 1 << 20));
            long rawBytes = 0;
            long packedBytes = 0;

            foreach (byte[] frame in frames)
            {
                byte[] packed = new byte[FrameVideoLz4Encoder.MaximumPackedSize(frame.Length)];
                int packedSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, packed, packed.Length, level);
                Assert.Greater(packedSize, 0, "K4os failed to pack.");

                byte[] managed = new byte[frame.Length];
                Assert.AreEqual(frame.Length, FrameVideoLz4Decoder.Decode(packed, packedSize, managed, managed.Length));
                CollectionAssert.AreEqual(frame, managed, "The Core decoder unpacked different bytes.");

                byte[] unpacked = new byte[frame.Length];
                Assert.AreEqual(frame.Length, FrameVideoFrameUnpacker.Decode(packed, packedSize, unpacked, unpacked.Length));
                CollectionAssert.AreEqual(frame, unpacked, "FrameVideoFrameUnpacker unpacked different bytes.");

                // With slack past the frame, both decoders take the fast whole-step copies.
                byte[] withSlack = new byte[frame.Length + FrameVideoLz4Decoder.Slack];
                Assert.AreEqual(frame.Length, FrameVideoFrameUnpacker.Decode(packed, packedSize, withSlack, frame.Length));
                AssertStartsWith(frame, withSlack, "FrameVideoFrameUnpacker with slack");
                Assert.AreEqual(frame.Length, FrameVideoLz4Decoder.Decode(packed, packedSize, withSlack, frame.Length, withSlack.Length));
                AssertStartsWith(frame, withSlack, "The Core decoder with slack");

                rawBytes += frame.Length;
                packedBytes += packedSize;
            }

            Log($"P2: {level} packed {frames.Count} frames, {rawBytes} bytes, to {packedBytes} bytes ({100.0 * packedBytes / rawBytes:F1}%). Assembly {typeof(LZ4Codec).Assembly.FullName}.");
            Assert.Less(packedBytes, rawBytes);
        }

        // P2b, from the held-frames plan: K4os packs the same frame bytes to the same packed bytes, every time.
        [Test]
        public void P2b_K4osPacksTheSameFrameTheSameWayTwice()
        {
            List<byte[]> frames = SyntheticFrames(50, 5678);
            Random random = new Random(42);

            foreach (byte[] frame in frames)
            {
                AssertPacksTheSameTwice(frame, frame.Length, random);
            }

            Log($"P2b: {frames.Count} synthetic frames packed the same twice.");
        }

        // P2b on a real stream: every frame of the game's Ember packs the same twice, through the writer's limit of size - 1.
        [Test]
        public void P2b_EmberFrames_PackTheSameWayTwice()
        {
            FrameVideo ember = FindGameVideos().FirstOrDefault(video => AssetDatabase.GetAssetPath(video).Replace('\\', '/').Contains("/Ember/"));
            if (ember == null)
                Assert.Ignore("No frame video under an Ember folder. This check runs in the game's project.");

            List<byte[]> frames = ReadFrames(ember.streamPath, out FrameVideoStreamHeader _);
            Random random = new Random(7);

            foreach (byte[] frame in frames)
            {
                AssertPacksTheSameTwice(frame, frame.Length - 1, random);
            }

            Log($"P2b: all {frames.Count} frames of {AssetDatabase.GetAssetPath(ember)} packed the same twice.");
        }

#if FRAME_VIDEO_BURST
        // P3: with Burst on, the decoder runs as Burst-compiled code when called from a plain worker thread.
        [Test]
        public void P3_BurstOn_TheDecoderRunsBurstCompiledOnAWorkerThread()
        {
            bool wasEnabled = Unity.Burst.BurstCompiler.Options.EnableBurstCompilation;
            Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = true;

            try
            {
                WorkerResult result = RunOnWorkerThread();
                Log($"P3 (Burst on): IsBurst {result.isBurst} after {result.tries} tries, decode ok {result.decodedOk}. Burst enabled {Unity.Burst.BurstCompiler.IsEnabled}.");

                Assert.IsTrue(result.decodedOk, "The decoder gave the wrong bytes on the worker thread.");
                Assert.AreEqual(1, result.isBurst, "The decoder ran as managed code on the worker thread with Burst on.");
            }
            finally
            {
                Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = wasEnabled;
            }
        }

        // P3b: with Burst compilation off, the same call runs as managed code, so IsBurst tells the two apart.
        [Test]
        public void P3b_BurstOff_TheDecoderRunsManagedOnAWorkerThread()
        {
            bool wasEnabled = Unity.Burst.BurstCompiler.Options.EnableBurstCompilation;
            Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = false;

            try
            {
                WorkerResult result = RunOnWorkerThread(1);
                Log($"P3b (Burst off): IsBurst {result.isBurst}, decode ok {result.decodedOk}.");

                Assert.IsTrue(result.decodedOk, "The decoder gave the wrong bytes on the worker thread.");
                Assert.AreEqual(0, result.isBurst, "IsBurst reported Burst-compiled code with Burst compilation off.");
            }
            finally
            {
                Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = wasEnabled;
            }
        }
#else
        // P3 without Burst: the same code runs as managed code and decodes correctly.
        [Test]
        public void P3_NoBurst_TheDecoderRunsManagedOnAWorkerThread()
        {
            WorkerResult result = RunOnWorkerThread(1);
            Log($"P3 (no Burst installed): IsBurst {result.isBurst}, decode ok {result.decodedOk}.");

            Assert.IsTrue(result.decodedOk, "The decoder gave the wrong bytes on the worker thread.");
            Assert.AreEqual(0, result.isBurst);
        }
#endif

        // P4: packed sizes at L09_HC and L12_MAX, and decode times, for every frame video in the project. Run it by name.
        [Test]
        [Explicit("Phase 0 measurement. Takes minutes, and needs the game's frame videos.")]
        [Timeout(1800000)]
        public void P4_Measure_PackedSizesAndDecodeTimes()
        {
            List<FrameVideo> videos = FindGameVideos();
            if (videos.Count == 0)
                Assert.Ignore("No frame videos in this project. This measurement runs in the game's project.");

            StringBuilder report = new StringBuilder();
            bool hasNativeLz4 = FrameVideoNativeCodecs.Lz4 != null;
            bool hasSnappy = FrameVideoNativeCodecs.HasSnappy;

            report.AppendLine($"P4: Burst installed {FrameVideoFrameUnpacker.HasBurst}. Times are microseconds per frame, average over passes 2 to 6, on a worker thread. A worst reads \"raw worst (slowest frame's best pass)\".");
            report.AppendLine($"Native LZ4: {FrameVideoNativeCodecs.Lz4Path ?? "n/a (Git for Windows' msys-lz4-1.dll not found)"}. Native Snappy: {FrameVideoNativeCodecs.SnappyPath ?? "n/a (no snappy.dll at FRAME_VIDEO_SNAPPY_DLL or %LOCALAPPDATA%\\FrameVideoBench\\snappy)"}.");
            report.AppendLine("video | size | frames | raw bytes | L09_HC bytes (%) | L12_MAX bytes (%) | Burst exact avg | Burst fast avg | Burst fast worst | managed exact avg | managed fast avg | managed fast worst | native LZ4 avg | native LZ4 worst | Snappy bytes (%) | native Snappy avg | native Snappy worst | main thread largest frame, Burst fast | main thread largest frame, managed fast");

            double worstLargeFrameMicros = 0;

            foreach (FrameVideo video in videos)
            {
                string path = video.streamPath;
                if (path == null || !File.Exists(path))
                    continue;

                List<byte[]> frames = ReadFrames(path, out FrameVideoStreamHeader header);
                long raw = frames.Sum(frame => (long)frame.Length);

                List<byte[]> packed09 = PackAll(frames, LZ4Level.L09_HC);
                List<byte[]> packed12 = PackAll(frames, LZ4Level.L12_MAX);
                long size09 = packed09.Sum(frame => (long)frame.Length);
                long size12 = packed12.Sum(frame => (long)frame.Length);

                byte[] output = new byte[frames.Max(frame => frame.Length) + FrameVideoLz4Decoder.Slack];
                AssertUnpacksAll(frames, packed09, output, false);
                AssertUnpacksAll(frames, packed09, output, true);

                Timing burstExact = TimeOnWorkerThread(frames, packed09, output, true, false);
                Timing burstFast = TimeOnWorkerThread(frames, packed09, output, true, true);
                Timing managedExact = TimeOnWorkerThread(frames, packed09, output, false, false);
                Timing managedFast = TimeOnWorkerThread(frames, packed09, output, false, true);

                string nativeLz4Columns = "n/a | n/a";
                if (hasNativeLz4)
                {
                    AssertNativeLz4UnpacksAll(frames, packed09, output);
                    Timing nativeLz4 = TimeOnWorkerThread(frames.Count, i => DecodeNativeLz4(packed09[i], output, frames[i].Length));
                    nativeLz4Columns = $"{nativeLz4.averageMicros:F1} | {nativeLz4.Worst}";
                }

                string snappyColumns = "n/a | n/a | n/a";
                if (hasSnappy)
                {
                    List<byte[]> packedSnappy = frames.Select(FrameVideoNativeCodecs.SnappyPack).ToList();
                    long sizeSnappy = packedSnappy.Sum(frame => (long)frame.Length);
                    AssertSnappyUnpacksAll(frames, packedSnappy, output);
                    Timing nativeSnappy = TimeOnWorkerThread(frames.Count, i => DecodeSnappy(packedSnappy[i], output, frames[i].Length));
                    snappyColumns = $"{sizeSnappy} ({100.0 * sizeSnappy / raw:F1}%) | {nativeSnappy.averageMicros:F1} | {nativeSnappy.Worst}";
                }

                int largest = frames.IndexOf(frames.OrderByDescending(frame => frame.Length).First());
                double mainBurst = TimeOne(frames[largest], packed09[largest], output, true);
                double mainManaged = TimeOne(frames[largest], packed09[largest], output, false);

                bool isLargeFrame = header.width * header.height >= 960 * 540;
                if (isLargeFrame)
                    worstLargeFrameMicros = Math.Max(worstLargeFrameMicros, burstFast.averageMicros);

                report.AppendLine($"{AssetDatabase.GetAssetPath(video)} | {header.width}x{header.height} | {frames.Count} | {raw} | {size09} ({100.0 * size09 / raw:F1}%) | {size12} ({100.0 * size12 / raw:F1}%) | "
                                  + $"{burstExact.averageMicros:F1} | {burstFast.averageMicros:F1} | {burstFast.Worst} | {managedExact.averageMicros:F1} | {managedFast.averageMicros:F1} | {managedFast.Worst} | {nativeLz4Columns} | {snappyColumns} | {mainBurst:F1} | {mainManaged:F1}");
            }

            Log(report.ToString());

            if (FrameVideoFrameUnpacker.HasBurst && worstLargeFrameMicros > 0)
                Assert.Less(worstLargeFrameMicros, 1000.0, "A 960x540 or larger frame took 1 ms or more on average through the Burst decoder.");
        }

        struct WorkerResult
        {
            public int isBurst;
            public int tries;
            public bool decodedOk;
        }

        struct Timing
        {
            public double averageMicros;

            /// <summary>The single slowest decode, which includes any time the OS took the thread away.</summary>
            public double worstMicros;

            /// <summary>The slowest frame's fastest pass: a worst case for the frame's content, without scheduling noise.</summary>
            public double slowestFrameMicros;

            /// <summary>The worst as "raw worst (slowest frame's best pass)".</summary>
            public string Worst => $"{worstMicros:F1} ({slowestFrameMicros:F1})";
        }

        /// <summary>
        /// Calls <see cref="FrameVideoFrameUnpacker.IsBurst"/> on a new thread until it reports Burst-compiled code or runs out of tries,
        /// waiting 100 ms between tries, then decodes one block there through <see cref="FrameVideoFrameUnpacker"/>.
        /// </summary>
        static WorkerResult RunOnWorkerThread(int maxTries = 100)
        {
            WorkerResult result = new WorkerResult();
            Exception failure = null;

            Thread thread = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < maxTries; i++)
                    {
                        result.tries = i + 1;
                        int flag = 0;
                        FrameVideoFrameUnpacker.IsBurst(ref flag);
                        result.isBurst = flag;

                        if (flag == 1)
                            break;

                        if (i + 1 < maxTries)
                            Thread.Sleep(100);
                    }

                    byte[] frame = SyntheticFrame(new Random(3), 64 * 1024);
                    byte[] packed = new byte[FrameVideoLz4Encoder.MaximumPackedSize(frame.Length)];
                    int packedSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, packed, packed.Length);
                    byte[] output = new byte[frame.Length];
                    int written = FrameVideoFrameUnpacker.Decode(packed, packedSize, output, output.Length);
                    result.decodedOk = written == frame.Length && output.SequenceEqual(frame);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            })
            {
                Name = "LZ4 spike worker",
                IsBackground = true,
            };

            thread.Start();
            Assert.IsTrue(thread.Join(60000), "The worker thread didn't finish in 60 s.");

            if (failure != null)
                throw new Exception("The worker thread threw.", failure);

            return result;
        }

        static Timing TimeOnWorkerThread(List<byte[]> frames, List<byte[]> packed, byte[] output, bool throughUnpacker, bool useSlack)
        {
            return TimeOnWorkerThread(frames.Count, i => Decode(packed[i], output, frames[i].Length, throughUnpacker, useSlack));
        }

        /// <summary>Times <paramref name="decodeFrame"/> over every frame on a new thread, 6 passes, the first thrown away as a warm-up.</summary>
        static Timing TimeOnWorkerThread(int frameCount, Action<int> decodeFrame)
        {
            Timing timing = new Timing();
            Exception failure = null;

            Thread thread = new Thread(() =>
            {
                try
                {
                    const int Passes = 6;
                    double total = 0;
                    double worst = 0;
                    double[] best = new double[frameCount];
                    for (int i = 0; i < frameCount; i++)
                    {
                        best[i] = double.MaxValue;
                    }

                    Stopwatch watch = new Stopwatch();

                    for (int pass = 0; pass < Passes; pass++)
                    {
                        for (int i = 0; i < frameCount; i++)
                        {
                            watch.Restart();
                            decodeFrame(i);
                            watch.Stop();

                            // The first pass warms up, and may still run managed code while Burst compiles.
                            if (pass == 0)
                                continue;

                            double micros = watch.Elapsed.TotalMilliseconds * 1000;
                            total += micros;
                            worst = Math.Max(worst, micros);
                            best[i] = Math.Min(best[i], micros);
                        }
                    }

                    timing.averageMicros = total / ((Passes - 1) * frameCount);
                    timing.worstMicros = worst;
                    timing.slowestFrameMicros = frameCount > 0 ? best.Max() : 0;
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            })
            {
                Name = "LZ4 spike timing",
                IsBackground = true,
            };

            thread.Start();
            Assert.IsTrue(thread.Join(600000), "The timing thread didn't finish in 10 minutes.");

            if (failure != null)
                throw new Exception("The timing thread threw.", failure);

            return timing;
        }

        static double TimeOne(byte[] frame, byte[] packed, byte[] output, bool throughUnpacker)
        {
            Decode(packed, output, frame.Length, throughUnpacker, true);

            Stopwatch watch = Stopwatch.StartNew();
            Decode(packed, output, frame.Length, throughUnpacker, true);
            watch.Stop();

            return watch.Elapsed.TotalMilliseconds * 1000;
        }

        /// <summary>Decodes through Burst or the managed Core decoder, with the slack past the frame (fast copies) or none (exact copies).</summary>
        static unsafe void Decode(byte[] packed, byte[] output, int frameSize, bool throughUnpacker, bool useSlack)
        {
            int capacity = useSlack ? output.Length : frameSize;
            int written;

            fixed (byte* from = packed)
            {
                fixed (byte* to = output)
                {
                    written = throughUnpacker
                        ? FrameVideoFrameUnpacker.Decode(from, packed.Length, to, frameSize, capacity)
                        : FrameVideoLz4Decoder.Decode(from, packed.Length, to, frameSize, capacity);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"A frame unpacked to {written} bytes instead of {frameSize}.");
        }

        static void AssertUnpacksAll(List<byte[]> frames, List<byte[]> packed, byte[] output, bool useSlack)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                Decode(packed[i], output, frames[i].Length, true, useSlack);

                for (int b = 0; b < frames[i].Length; b++)
                {
                    if (output[b] != frames[i][b])
                        Assert.Fail($"Frame {i} unpacked differently at byte {b}.");
                }
            }
        }

        static unsafe void DecodeNativeLz4(byte[] packed, byte[] output, int frameSize)
        {
            int written;

            fixed (byte* from = packed)
            {
                fixed (byte* to = output)
                {
                    written = FrameVideoNativeCodecs.Lz4(from, to, packed.Length, frameSize);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"Native LZ4 unpacked a frame to {written} bytes instead of {frameSize}.");
        }

        static unsafe void DecodeSnappy(byte[] packed, byte[] output, int frameSize)
        {
            int written;

            fixed (byte* from = packed)
            {
                fixed (byte* to = output)
                {
                    written = FrameVideoNativeCodecs.SnappyUnpack(from, packed.Length, to, frameSize);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"Snappy unpacked a frame to {written} bytes instead of {frameSize}.");
        }

        /// <summary>Native liblz4 unpacks every K4os-packed frame to the same bytes as the frame, which the hand-written decoder also gives.</summary>
        static void AssertNativeLz4UnpacksAll(List<byte[]> frames, List<byte[]> packed, byte[] output)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                DecodeNativeLz4(packed[i], output, frames[i].Length);
                AssertStartsWith(frames[i], output, $"Native LZ4, frame {i},");
            }
        }

        static void AssertSnappyUnpacksAll(List<byte[]> frames, List<byte[]> packed, byte[] output)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                DecodeSnappy(packed[i], output, frames[i].Length);
                AssertStartsWith(frames[i], output, $"Snappy, frame {i},");
            }
        }

        static void AssertStartsWith(byte[] expected, byte[] actual, string what)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                if (actual[i] != expected[i])
                    Assert.Fail($"{what} unpacked differently at byte {i}.");
            }
        }

        static List<byte[]> PackAll(List<byte[]> frames, LZ4Level level)
        {
            List<byte[]> packed = new List<byte[]>(frames.Count);
            byte[] buffer = new byte[FrameVideoLz4Encoder.MaximumPackedSize(frames.Max(frame => frame.Length))];

            foreach (byte[] frame in frames)
            {
                int size = FrameVideoLz4Encoder.Pack(frame, frame.Length, buffer, buffer.Length, level);
                Assert.Greater(size, 0, "K4os failed to pack a frame.");

                byte[] copy = new byte[size];
                Buffer.BlockCopy(buffer, 0, copy, 0, size);
                packed.Add(copy);
            }

            return packed;
        }

        /// <summary>Packs <paramref name="frame"/> twice into destinations of <paramref name="limit"/> bytes filled with different noise, and asserts the same result.</summary>
        static void AssertPacksTheSameTwice(byte[] frame, int limit, Random random)
        {
            byte[] first = new byte[Math.Max(limit, 1)];
            byte[] second = new byte[Math.Max(limit, 1)];
            random.NextBytes(first);
            random.NextBytes(second);

            int firstSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, first, limit);
            int secondSize = FrameVideoLz4Encoder.Pack(frame, frame.Length, second, limit);

            Assert.AreEqual(firstSize, secondSize, "The same frame packed to two sizes.");

            for (int i = 0; i < firstSize; i++)
            {
                if (first[i] != second[i])
                    Assert.Fail($"The same frame packed to different bytes at byte {i}.");
            }
        }

        static List<FrameVideo> FindGameVideos()
        {
            return AssetDatabase.FindAssets("t:FrameVideo")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Distinct()
                .SelectMany(path => AssetDatabase.LoadAllAssetsAtPath(path).OfType<FrameVideo>())
                .Where(video => video.streamPath != null && File.Exists(video.streamPath))
                .ToList();
        }

        static List<byte[]> ReadFrames(string streamPath, out FrameVideoStreamHeader header)
        {
            using (FileStream stream = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                header = FrameVideoStreamFormat.ReadHeader(stream);
                byte[] buffer = new byte[header.largestFrameSize];
                List<byte[]> frames = new List<byte[]>(header.frameCount);

                for (int i = 0; i < header.frameCount; i++)
                {
                    int size = FrameVideoStreamFormat.ReadFrame(stream, header, i, buffer);
                    byte[] frame = new byte[size];
                    Buffer.BlockCopy(buffer, 0, frame, 0, size);
                    frames.Add(frame);
                }

                return frames;
            }
        }

        static List<byte[]> SyntheticFrames(int count, int seed)
        {
            Random random = new Random(seed);
            List<byte[]> frames = new List<byte[]>(count);

            for (int i = 0; i < count; i++)
            {
                frames.Add(SyntheticFrame(random, random.Next(64, 64 * 1024)));
            }

            return frames;
        }

        /// <summary>A frame-like buffer: a short block map, then 8-byte blocks, a third of them repeating an earlier block, so it packs.</summary>
        static byte[] SyntheticFrame(Random random, int size)
        {
            byte[] frame = new byte[size];
            int cursor = Math.Min(16, size);
            for (int i = 0; i < cursor; i++)
            {
                frame[i] = (byte)random.Next(256);
            }

            byte[] block = new byte[8];
            while (cursor < size)
            {
                int count = Math.Min(8, size - cursor);
                bool repeats = cursor >= 64 && random.Next(3) == 0;

                if (repeats)
                {
                    int from = 16 + random.Next((cursor - 16) / 8) * 8;
                    Buffer.BlockCopy(frame, from, frame, cursor, Math.Min(count, cursor - from));
                }
                else
                {
                    random.NextBytes(block);
                    Buffer.BlockCopy(block, 0, frame, cursor, count);
                }

                cursor += count;
            }

            return frame;
        }

        static void Log(string message)
        {
            Debug.Log(LogPrefix + message);
            TestContext.WriteLine(LogPrefix + message);
        }
    }
}
