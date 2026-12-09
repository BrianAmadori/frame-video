using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Measures how fast the project's frame videos unpack, through Burst and as managed code, next to native liblz4 and native Snappy
    /// (HAP's compressor) on the same frames, thread and timer. Run it by name: it takes minutes, and it needs frame videos in the project.
    /// </summary>
    /// <remarks>
    /// Native liblz4 comes from Git for Windows (msys-lz4-1.dll). Native Snappy is a snappy.dll with Google's C API, at FRAME_VIDEO_SNAPPY_DLL
    /// or %LOCALAPPDATA%\FrameVideoBench\snappy\snappy.dll. A codec that isn't found reads "n/a". In the editor's Debug code optimization,
    /// the managed times include the debugger's cost: about 2.5 times what a player pays.
    /// </remarks>
    public class FrameVideoLz4DecoderTimingTests
    {
        const int Passes = 6;

        [Test]
        [Explicit("A measurement. It takes minutes and needs frame videos in the project.")]
        [Timeout(1800000)]
        public void MeasureUnpackTimes()
        {
            List<FrameVideo> videos = AssetDatabase.FindAssets("t:FrameVideo")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Distinct()
                .SelectMany(path => AssetDatabase.LoadAllAssetsAtPath(path).OfType<FrameVideo>())
                .Where(video => video.streamPath != null && File.Exists(video.streamPath))
                .ToList();

            if (videos.Count == 0)
                Assert.Ignore("No baked frame videos in this project.");

            bool hasNativeLz4 = FrameVideoNativeCodecs.Lz4 != null;
            bool hasSnappy = FrameVideoNativeCodecs.HasSnappy;

            StringBuilder report = new StringBuilder();
            report.AppendLine($"Unpack times in microseconds per frame on a worker thread, average over passes 2 to {Passes}, and \"slowest\" for the slowest frame's best pass. Burst installed: {FrameVideoFrameUnpacker.HasBurst}.");
            report.AppendLine($"Native LZ4: {FrameVideoNativeCodecs.Lz4Path ?? "n/a"}. Native Snappy: {FrameVideoNativeCodecs.SnappyPath ?? "n/a"}.");
            report.AppendLine("video | size | frames | unpacked bytes | stored bytes (%) | Snappy bytes (%) | Burst avg | Burst slowest | managed avg | native LZ4 avg | native Snappy avg | Burst / native LZ4 | main thread, largest frame, Burst");

            double worstLargeFrameMicros = 0;

            foreach (FrameVideo video in videos)
            {
                List<byte[]> frames;
                List<byte[]> packed;
                FrameVideoStreamHeader header;
                ReadFrames(video.streamPath, out header, out frames, out packed);

                long unpackedBytes = frames.Sum(frame => (long)frame.Length);
                long storedBytes = packed.Sum(frame => (long)frame.Length);
                byte[] output = new byte[frames.Max(frame => frame.Length) + FrameVideoLz4Decoder.Slack];

                Timing burst = Time(frames.Count, i => Unpack(header, i, packed[i], output, true));
                Timing managed = Time(frames.Count, i => Unpack(header, i, packed[i], output, false));

                string nativeLz4 = "n/a";
                string ratio = "n/a";
                if (hasNativeLz4)
                {
                    for (int i = 0; i < frames.Count; i++)
                    {
                        UnpackNativeLz4(header, i, packed[i], output);
                        AssertStartsWith(frames[i], output, $"Native LZ4, frame {i}");
                    }

                    Timing native = Time(frames.Count, i => UnpackNativeLz4(header, i, packed[i], output));
                    nativeLz4 = $"{native.averageMicros:F1}";
                    ratio = $"{burst.averageMicros / native.averageMicros:F2}";
                }

                string snappySize = "n/a";
                string snappyTime = "n/a";
                if (hasSnappy)
                {
                    List<byte[]> snappy = frames.Select(FrameVideoNativeCodecs.SnappyPack).ToList();
                    long snappyBytes = snappy.Sum(frame => (long)frame.Length);
                    for (int i = 0; i < frames.Count; i++)
                    {
                        UnpackSnappy(snappy[i], output, frames[i].Length);
                        AssertStartsWith(frames[i], output, $"Snappy, frame {i}");
                    }

                    Timing native = Time(frames.Count, i => UnpackSnappy(snappy[i], output, frames[i].Length));
                    snappySize = $"{snappyBytes} ({100.0 * snappyBytes / unpackedBytes:F1}%)";
                    snappyTime = $"{native.averageMicros:F1}";
                }

                int largest = frames.IndexOf(frames.OrderByDescending(frame => frame.Length).First());
                Unpack(header, largest, packed[largest], output, true);
                Stopwatch mainThread = Stopwatch.StartNew();
                Unpack(header, largest, packed[largest], output, true);
                double mainThreadMicros = mainThread.Elapsed.TotalMilliseconds * 1000;

                if (header.width * header.height >= 960 * 540)
                    worstLargeFrameMicros = Math.Max(worstLargeFrameMicros, burst.averageMicros);

                report.AppendLine($"{AssetDatabase.GetAssetPath(video)} | {header.width}x{header.height} | {frames.Count} | {unpackedBytes} | {storedBytes} ({100.0 * storedBytes / unpackedBytes:F1}%) | {snappySize} | "
                                  + $"{burst.averageMicros:F1} | {burst.slowestFrameMicros:F1} | {managed.averageMicros:F1} | {nativeLz4} | {snappyTime} | {ratio} | {mainThreadMicros:F1}");
            }

            Debug.Log(report.ToString());
            TestContext.WriteLine(report.ToString());

            if (FrameVideoFrameUnpacker.HasBurst && worstLargeFrameMicros > 0)
                Assert.Less(worstLargeFrameMicros, 1000.0, "A 960x540 or larger frame took 1 ms or more on average to unpack through Burst.");
        }

        internal struct Timing
        {
            public double averageMicros;

            /// <summary>The slowest frame's fastest pass: the worst case of the frame's content, without the thread's scheduling noise.</summary>
            public double slowestFrameMicros;
        }

        /// <summary>
        /// Reads every frame of a stream file as stored and unpacked. A stream that isn't LZ4, as a Boludin bake is, gets its frames packed with LZ4 here,
        /// and its header says LZ4, so every LZ4 timing reads LZ4 frames.
        /// </summary>
        internal static void ReadFrames(string streamPath, out FrameVideoStreamHeader header, out List<byte[]> frames, out List<byte[]> packed)
        {
            frames = new List<byte[]>();
            packed = new List<byte[]>();

            using (FileStream stream = File.OpenRead(streamPath))
            {
                header = FrameVideoStreamFormat.ReadHeader(stream);
                byte[] buffer = new byte[header.packedBufferSize];
                byte[] frameData = new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack];

                for (int i = 0; i < header.frameCount; i++)
                {
                    int packedSize = FrameVideoStreamFormat.ReadFrame(stream, header, i, buffer);
                    int size = FrameVideoStreamFormat.UnpackFrame(header, i, buffer, packedSize, frameData);
                    packed.Add(buffer.Take(packedSize).ToArray());
                    frames.Add(frameData.Take(size).ToArray());
                }
            }

            if (header.compression == FrameVideoStreamFormat.CompressionLz4)
                return;

            for (int i = 0; i < frames.Count; i++)
            {
                byte[] lz4 = new byte[FrameVideoLz4Encoder.MaximumPackedSize(frames[i].Length)];
                int size = FrameVideoLz4Encoder.Pack(frames[i], frames[i].Length, lz4, frames[i].Length - 1);
                packed[i] = size > 0 ? lz4.Take(size).ToArray() : frames[i];
            }

            header.compression = FrameVideoStreamFormat.CompressionLz4;
            header.boludinTables = null;
        }

        /// <summary>Times <paramref name="unpackFrame"/> over every frame on a new thread, the first pass thrown away as a warm-up.</summary>
        internal static Timing Time(int frameCount, Action<int> unpackFrame)
        {
            Timing timing = new Timing();
            Exception failure = null;

            Thread thread = new Thread(() =>
            {
                try
                {
                    double total = 0;
                    double[] best = Enumerable.Repeat(double.MaxValue, frameCount).ToArray();
                    Stopwatch watch = new Stopwatch();

                    for (int pass = 0; pass < Passes; pass++)
                    {
                        for (int i = 0; i < frameCount; i++)
                        {
                            watch.Restart();
                            unpackFrame(i);
                            watch.Stop();

                            if (pass == 0)
                                continue;

                            double micros = watch.Elapsed.TotalMilliseconds * 1000;
                            total += micros;
                            best[i] = Math.Min(best[i], micros);
                        }
                    }

                    timing.averageMicros = total / ((Passes - 1) * frameCount);
                    timing.slowestFrameMicros = best.Max();
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            })
            {
                Name = "LZ4 timing",
                IsBackground = true,
            };

            thread.Start();
            Assert.IsTrue(thread.Join(600000), "The timing thread didn't finish in 10 minutes.");

            if (failure != null)
                throw new Exception("The timing thread threw.", failure);

            return timing;
        }

        /// <summary>Unpacks through <see cref="FrameVideoFrameUnpacker"/>, which Burst compiles, or through the managed Core decoder.</summary>
        static void Unpack(FrameVideoStreamHeader header, int frame, byte[] packed, byte[] output, bool throughBurst)
        {
            int size = throughBurst
                ? FrameVideoFrameUnpacker.Unpack(header, frame, packed, packed.Length, output)
                : FrameVideoStreamFormat.UnpackFrame(header, frame, packed, packed.Length, output);

            if (size != header.frameSizes[frame])
                throw new InvalidDataException($"Frame {frame} unpacked to {size} bytes instead of {header.frameSizes[frame]}.");
        }

        static unsafe void UnpackNativeLz4(FrameVideoStreamHeader header, int frame, byte[] packed, byte[] output)
        {
            int frameSize = header.frameSizes[frame];

            // A frame the file stores unpacked costs the same copy whichever decoder runs.
            if (packed.Length == frameSize)
            {
                Buffer.BlockCopy(packed, 0, output, 0, frameSize);
                return;
            }

            int written;
            fixed (byte* from = packed)
            {
                fixed (byte* to = output)
                {
                    written = FrameVideoNativeCodecs.Lz4(from, to, packed.Length, frameSize);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"Native LZ4 unpacked frame {frame} to {written} bytes instead of {frameSize}.");
        }

        internal static unsafe void UnpackSnappy(byte[] packed, byte[] output, int frameSize)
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

        internal static void AssertStartsWith(byte[] expected, byte[] actual, string what)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                if (actual[i] != expected[i])
                    Assert.Fail($"{what} unpacked differently at byte {i}.");
            }
        }
    }
}
