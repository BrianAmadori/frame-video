using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Measures how small and how fast the project's BC1 and BC7 frame videos pack with <see cref="FrameVideoBoludin"/>, next to the LZ4 pass
    /// and native Snappy on the same frames, thread and timer. Run it by name: it takes minutes, and it needs frame videos in the project.
    /// </summary>
    public class FrameVideoBoludinTimingTests
    {
        const int SyntheticBlocks = 960 * 540 / 16;

        [Test]
        [Explicit("A measurement. It takes minutes and needs frame videos in the project.")]
        [Timeout(1800000)]
        public void MeasureBoludin()
        {
            List<FrameVideo> videos = AssetDatabase.FindAssets("t:FrameVideo")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Distinct()
                .SelectMany(path => AssetDatabase.LoadAllAssetsAtPath(path).OfType<FrameVideo>())
                .Where(video => video.streamPath != null && File.Exists(video.streamPath))
                .ToList();

            if (videos.Count == 0)
                Assert.Ignore("No baked frame videos in this project.");

            int isBurst = 0;
            FrameVideoFrameUnpacker.IsBurst(ref isBurst);
            int path = 0;
            FrameVideoBoludinSsse3.ReadPath(ref path);
            string pathName = path == FrameVideoBoludinSsse3.Ssse3Path ? "SSSE3" : path == FrameVideoBoludinSsse3.NeonPath ? "NEON" : "scalar";

            StringBuilder report = new StringBuilder();
            report.AppendLine($"Boludin against LZ4. Times in microseconds per distinct frame on a worker thread, average over passes 2 to 6. Burst installed: {FrameVideoFrameUnpacker.HasBurst}, Burst took the calls: {isBurst == 1}.");
            int neonPath = 0;
            int neonIsBurst = 0;
            FrameVideoBoludinNeon.ReadPath(ref neonPath, ref neonIsBurst);
            report.AppendLine($"The vector decoder's path in Burst: {pathName}. The NEON class: Burst took the call: {neonIsBurst == 1}, NEON here: {neonPath == FrameVideoBoludinSsse3.NeonPath}.");
            report.AppendLine("Tables without lookback. Every frame of every decoder matched the LZ4-unpacked frame byte for byte.");
            report.AppendLine($"Native Snappy: {FrameVideoNativeCodecs.SnappyPath ?? "n/a"}. Sizes are % of the frames unpacked (block maps + stored blocks), tables included.");
            report.AppendLine("video | distinct frames | stored blocks per frame | tables | LZ4 % | Boludin % | Snappy % | LZ4 Burst avg | scalar Burst avg | vector Burst avg | scalar managed avg | Snappy avg | scalar / LZ4 | vector / LZ4 | vector ns per block | LZ4 ns per block | codes 0/1/2/3 per word kind | table build ms");

            foreach (FrameVideo video in videos)
            {
                FrameVideoLz4DecoderTimingTests.ReadFrames(video.streamPath, out FrameVideoStreamHeader header, out List<byte[]> allFrames, out List<byte[]> allPacked);

                // A held frame shares its stored data with an earlier frame, so each stored frame counts once.
                List<byte[]> frames = new List<byte[]>();
                List<byte[]> lz4 = new List<byte[]>();
                HashSet<long> seenOffsets = new HashSet<long>();
                for (int i = 0; i < header.frameCount; i++)
                {
                    if (!seenOffsets.Add(header.frameOffsets[i]))
                        continue;

                    frames.Add(allFrames[i]);
                    lz4.Add(allPacked[i]);
                }

                int blockCount = header.blockCount;
                int blockSize = header.blockSize;
                List<int> sizes = frames.Select(frame => frame.Length).ToList();

                Stopwatch build = Stopwatch.StartNew();
                FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sizes, blockCount, blockSize);
                double buildMillis = build.Elapsed.TotalMilliseconds;

                // Each packed frame keeps the decoder's spare bytes after it. A frame that doesn't get smaller stays as it is, as the LZ4 pass does.
                List<byte[]> words = new List<byte[]>();
                long[][] kindCodes = Enumerable.Range(0, tables.kindCount).Select(kind => new long[4]).ToArray();
                long storedBlocks = 0;
                for (int i = 0; i < frames.Count; i++)
                {
                    byte[] packed = null;
                    int size = FrameVideoBoludin.Encode(frames[i], frames[i].Length, blockCount, tables, ref packed);
                    byte[] withSlack = new byte[size + FrameVideoBoludin.Slack];
                    Buffer.BlockCopy(packed, 0, withSlack, 0, size);
                    words.Add(withSlack);
                    storedBlocks += CountCodes(frames[i], blockCount, blockSize, withSlack, kindCodes);
                }

                long unpackedBytes = sizes.Sum(size => (long)size);
                long lz4Bytes = lz4.Sum(frame => (long)frame.Length);
                long wordBytes = words.Select((frame, i) => (long)Math.Min(frame.Length - FrameVideoBoludin.Slack, sizes[i])).Sum() + tables.storedSize;

                // Every decoder must give back the frame the LZ4 pass gave, byte for byte.
                byte[] output = new byte[sizes.Max() + FrameVideoLz4Decoder.Slack];
                for (int i = 0; i < frames.Count; i++)
                {
                    Array.Clear(output, 0, output.Length);
                    DecodeLz4(lz4[i], frames[i].Length, output);
                    FrameVideoLz4DecoderTimingTests.AssertStartsWith(frames[i], output, $"{video.name}, LZ4 through Burst, frame {i}");

                    foreach (BoludinDecoder decoder in new[] { BoludinDecoder.ScalarManaged, BoludinDecoder.ScalarBurst, BoludinDecoder.VectorBurst })
                    {
                        Array.Clear(output, 0, output.Length);
                        DecodeBoludin(words[i], frames[i].Length, blockCount, tables, output, decoder);
                        FrameVideoLz4DecoderTimingTests.AssertStartsWith(frames[i], output, $"{video.name}, Boludin, {decoder}, frame {i}");
                    }
                }

                FrameVideoLz4DecoderTimingTests.Timing lz4Time = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeLz4(lz4[i], frames[i].Length, output));
                FrameVideoLz4DecoderTimingTests.Timing scalarTime = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeBoludin(words[i], frames[i].Length, blockCount, tables, output, BoludinDecoder.ScalarBurst));
                FrameVideoLz4DecoderTimingTests.Timing vectorTime = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeBoludin(words[i], frames[i].Length, blockCount, tables, output, BoludinDecoder.VectorBurst));
                FrameVideoLz4DecoderTimingTests.Timing managedTime = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeBoludin(words[i], frames[i].Length, blockCount, tables, output, BoludinDecoder.ScalarManaged));

                string snappySize = "n/a";
                string snappyTime = "n/a";
                if (FrameVideoNativeCodecs.HasSnappy)
                {
                    List<byte[]> snappy = frames.Select(FrameVideoNativeCodecs.SnappyPack).ToList();
                    long snappyBytes = snappy.Sum(frame => (long)frame.Length);
                    for (int i = 0; i < frames.Count; i++)
                    {
                        Array.Clear(output, 0, output.Length);
                        FrameVideoLz4DecoderTimingTests.UnpackSnappy(snappy[i], output, frames[i].Length);
                        FrameVideoLz4DecoderTimingTests.AssertStartsWith(frames[i], output, $"{video.name}, Snappy, frame {i}");
                    }

                    FrameVideoLz4DecoderTimingTests.Timing native = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => FrameVideoLz4DecoderTimingTests.UnpackSnappy(snappy[i], output, frames[i].Length));
                    snappySize = $"{100.0 * snappyBytes / unpackedBytes:F1}";
                    snappyTime = $"{native.averageMicros:F1}";
                }

                double blocksPerFrame = Math.Max(1.0, (double)storedBlocks / frames.Count);
                report.AppendLine($"{AssetDatabase.GetAssetPath(video)} | {frames.Count} | {storedBlocks / frames.Count} | {string.Join("+", tables.words.Select(kind => kind.Length))} words | "
                                  + $"{100.0 * lz4Bytes / unpackedBytes:F1} | {100.0 * wordBytes / unpackedBytes:F1} | {snappySize} | "
                                  + $"{lz4Time.averageMicros:F1} | {scalarTime.averageMicros:F1} | {vectorTime.averageMicros:F1} | {managedTime.averageMicros:F1} | {snappyTime} | "
                                  + $"{scalarTime.averageMicros / lz4Time.averageMicros:F2} | {vectorTime.averageMicros / lz4Time.averageMicros:F2} | "
                                  + $"{1000.0 * vectorTime.averageMicros / blocksPerFrame:F2} | {1000.0 * lz4Time.averageMicros / blocksPerFrame:F2} | {string.Join(" ; ", kindCodes.Select(Shares))} | {buildMillis:F0}");
            }

            report.AppendLine();
            report.AppendLine(MeasureCodeMixes());
#if FRAME_VIDEO_BURST
            report.AppendLine(WriteDisassembly());
#endif

            Debug.Log(report.ToString());
            TestContext.WriteLine(report.ToString());
        }

        /// <summary>
        /// Times frames of 32,400 stored blocks whose codes are all the same, against frames whose codes are random, through both Boludin decoders.
        /// A loop with a branch per code would mispredict on the random codes and run far slower. A branch-free loop runs at the same speed.
        /// </summary>
        static string MeasureCodeMixes()
        {
            StringBuilder lines = new StringBuilder();
            lines.AppendLine($"Code mixes, {SyntheticBlocks} stored blocks per frame, 16 frames, microseconds per frame and ns per block, through Burst, no lookback:");

            Random random = new Random(1);
            uint[] tableWords = Enumerable.Range(0, FrameVideoBoludin.TableLength).Select(i => (uint)random.Next()).ToArray();

            foreach (int blockSize in new[] { FrameVideoBoludin.Bc1BlockSize, FrameVideoBoludin.Bc7BlockSize })
            foreach (BoludinDecoder decoder in new[] { BoludinDecoder.VectorBurst, BoludinDecoder.ScalarBurst })
            {
                FrameVideoBoludinTables tables = new FrameVideoBoludinTables(blockSize, 0, Enumerable.Repeat(tableWords, blockSize >> 2).ToArray());

                foreach (string mix in new[] { "all 0", "all 1", "all 2", "all 3", "random", "random 1/2/3" })
                {
                    List<byte[]> packed = new List<byte[]>();
                    int frameSize = 0;
                    for (int f = 0; f < 16; f++)
                    {
                        packed.Add(SyntheticFrame(mix, random, blockSize, out frameSize));
                    }

                    byte[] output = new byte[frameSize + FrameVideoLz4Decoder.Slack];
                    for (int f = 0; f < packed.Count; f++)
                    {
                        DecodeBoludin(packed[f], frameSize, SyntheticBlocks, tables, output, decoder);
                    }

                    FrameVideoLz4DecoderTimingTests.Timing timing = FrameVideoLz4DecoderTimingTests.Time(packed.Count, f => DecodeBoludin(packed[f], frameSize, SyntheticBlocks, tables, output, decoder));
                    lines.AppendLine($"  {(blockSize == FrameVideoBoludin.Bc1BlockSize ? "BC1" : "BC7")} {decoder}, codes {mix}: {timing.averageMicros:F1} us, {1000.0 * timing.averageMicros / SyntheticBlocks:F2} ns per block");
                }
            }

            return lines.ToString();
        }

        /// <summary>A frame whose block map stores every block, with codes picked by <paramref name="mix"/> and random data bytes.</summary>
        static byte[] SyntheticFrame(string mix, Random random, int blockSize, out int frameSize)
        {
            MemoryStream map = new MemoryStream();
            VariableLengthInteger.Write(0, map);
            VariableLengthInteger.Write(SyntheticBlocks, map);
            int mapLength = (int)map.Length;
            frameSize = mapLength + SyntheticBlocks * blockSize;

            int wordCount = SyntheticBlocks * (blockSize >> 2);
            byte[] codes = new byte[FrameVideoBoludin.CodeLength(SyntheticBlocks, blockSize)];
            long dataLength = 0;
            for (int word = 0; word < wordCount; word++)
            {
                uint code;
                if (mix == "random")
                    code = (uint)random.Next(4);
                else if (mix == "random 1/2/3")
                    code = (uint)random.Next(1, 4);
                else
                    code = (uint)(mix[4] - '0');

                codes[word >> 2] |= (byte)(code << ((word & 3) << 1));
                dataLength += code + (code & (code >> 1));
            }

            byte[] packed = new byte[mapLength + codes.Length + dataLength + FrameVideoBoludin.Slack];
            map.ToArray().CopyTo(packed, 0);
            codes.CopyTo(packed, mapLength);
            for (long i = mapLength + codes.Length; i < packed.Length; i++)
            {
                packed[i] = (byte)random.Next(256);
            }

            return packed;
        }

#if FRAME_VIDEO_BURST
        /// <summary>Asks the Burst compiler for the assembly of both Boludin decoders and writes it to Temp, a best effort through Burst's internal API.</summary>
        static string WriteDisassembly()
        {
            StringBuilder written = new StringBuilder();
            written.Append(WriteDisassembly(typeof(FrameVideoFrameUnpacker).GetMethod(nameof(FrameVideoFrameUnpacker.DecodeBoludin)), "DecodeBoludin"));
            written.Append(WriteDisassembly(typeof(FrameVideoBoludinSsse3).GetMethod(nameof(FrameVideoBoludinSsse3.Unpack)), "DecodeBoludinVector"));

            return written.ToString();
        }

        static string WriteDisassembly(MethodInfo method, string name)
        {
            try
            {
                Type optionsType = typeof(Unity.Burst.BurstCompilerOptions);
                MethodInfo tryGetOptions = optionsType.GetMethod("TryGetOptions", BindingFlags.Instance | BindingFlags.NonPublic);
                object[] arguments = { method, true, null, false };
                bool hasOptions = (bool)tryGetOptions.Invoke(Unity.Burst.BurstCompiler.Options, arguments);
                if (!hasOptions)
                    return $"Disassembly: Burst gave no options for {name}.\n";

                string options = (string)arguments[2] + "\n--debug=0\n--target=Auto\n--dump=Asm";
                Type service = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(assembly => assembly.GetType("Unity.Burst.LowLevel.BurstCompilerService"))
                    .FirstOrDefault(type => type != null);
                MethodInfo getDisassembly = service?.GetMethod("GetDisassembly", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (getDisassembly == null)
                    return "Disassembly: BurstCompilerService.GetDisassembly isn't there.\n";

                string assembly = (string)getDisassembly.Invoke(null, new object[] { method, options });
                string path = Path.GetFullPath(Path.Combine("Temp", $"FrameVideoBoludin.{name}.asm.txt"));
                File.WriteAllText(path, assembly ?? "");
                return $"Disassembly: {assembly?.Length ?? 0} characters written to {path}.\n";
            }
            catch (Exception exception)
            {
                return $"Disassembly of {name} failed: {exception.GetBaseException().Message}" + Environment.NewLine;
            }
        }
#endif

        /// <summary>Counts each word kind's codes in a packed frame, and returns its stored block count.</summary>
        static int CountCodes(byte[] frame, int blockCount, int blockSize, byte[] packed, long[][] kindCodes)
        {
            int kindCount = blockSize >> 2;
            int mapLength = FrameVideoBlockMap.Read(frame, frame.Length, blockCount, null);
            int storedCount = (frame.Length - mapLength) / blockSize;
            for (int word = 0; word < storedCount * kindCount; word++)
            {
                int code = (packed[mapLength + (word >> 2)] >> ((word & 3) << 1)) & 3;
                kindCodes[word % kindCount][code]++;
            }

            return storedCount;
        }

        static string Shares(long[] counts)
        {
            long total = Math.Max(1, counts.Sum());
            return string.Join("/", counts.Select(count => $"{100.0 * count / total:F0}"));
        }

        static unsafe void DecodeLz4(byte[] packed, int frameSize, byte[] output)
        {
            int written;
            if (packed.Length == frameSize)
            {
                Buffer.BlockCopy(packed, 0, output, 0, frameSize);
                written = frameSize;
            }
            else
            {
                fixed (byte* from = packed)
                fixed (byte* to = output)
                {
                    written = FrameVideoFrameUnpacker.Decode(from, packed.Length, to, frameSize, output.Length);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"LZ4 unpacked a frame to {written} bytes instead of {frameSize}.");
        }

        enum BoludinDecoder
        {
            ScalarManaged,
            ScalarBurst,
            VectorBurst,
        }

        static unsafe void DecodeBoludin(byte[] packed, int frameSize, int blockCount, FrameVideoBoludinTables tables, byte[] output, BoludinDecoder decoder)
        {
            int written;
            byte* lookup = FrameVideoBoludinSsse3.Lookup;
            fixed (byte* from = packed)
            fixed (byte* to = output)
            fixed (uint* table = tables.table)
            {
                int packedSize = packed.Length - FrameVideoBoludin.Slack;
                if (decoder == BoludinDecoder.VectorBurst)
                    written = FrameVideoBoludinSsse3.Unpack(from, packedSize, to, frameSize, blockCount, tables.blockSize, table, tables.flags, lookup);
                else if (decoder == BoludinDecoder.ScalarBurst)
                    written = FrameVideoFrameUnpacker.DecodeBoludin(from, packedSize, to, frameSize, blockCount, tables.blockSize, table, tables.flags);
                else
                    written = FrameVideoBoludin.Decode(from, packedSize, to, frameSize, blockCount, tables.blockSize, table, tables.flags);
            }

            if (written != frameSize)
                throw new InvalidDataException($"Boludin unpacked a frame to {written} bytes instead of {frameSize}.");
        }
    }
}
