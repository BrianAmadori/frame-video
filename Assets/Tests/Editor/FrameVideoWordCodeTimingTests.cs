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
    /// Measures how small and how fast the project's BC1 frame videos pack with <see cref="FrameVideoWordCodes"/>, next to the LZ4 pass
    /// and native Snappy on the same frames, thread and timer. Run it by name: it takes minutes, and it needs frame videos in the project.
    /// </summary>
    public class FrameVideoWordCodeTimingTests
    {
        const int SyntheticBlocks = 960 * 540 / 16;

        [Test]
        [Explicit("A measurement. It takes minutes and needs frame videos in the project.")]
        [Timeout(1800000)]
        public void MeasureWordCodes()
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

            StringBuilder report = new StringBuilder();
            report.AppendLine($"Word codes against LZ4. Times in microseconds per distinct frame on a worker thread, average over passes 2 to 6. Burst installed: {FrameVideoFrameUnpacker.HasBurst}, Burst took the calls: {isBurst == 1}.");
            report.AppendLine($"Native Snappy: {FrameVideoNativeCodecs.SnappyPath ?? "n/a"}. Sizes are % of the frames unpacked (block maps + stored blocks), tables included.");
            report.AppendLine("video | distinct frames | stored blocks per frame | flags | tables | LZ4 % | word codes % | Snappy % | LZ4 Burst avg | words Burst avg | words managed avg | Snappy avg | words / LZ4 | words ns per block | codes 0/1/2/3 endpoints | codes 0/1/2/3 selectors | table build ms");

            foreach (FrameVideo video in videos)
            {
                FrameVideoLz4DecoderTimingTests.ReadFrames(video.streamPath, out FrameVideoStreamHeader header, out List<byte[]> allFrames, out List<byte[]> allPacked);

                if (header.textureFormat != FrameVideoStreamFormat.Bc1TextureFormat)
                {
                    report.AppendLine($"{AssetDatabase.GetAssetPath(video)} | not BC1, skipped");
                    continue;
                }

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
                List<int> sizes = frames.Select(frame => frame.Length).ToList();

                Stopwatch build = Stopwatch.StartNew();
                FrameVideoWordTables tables = FrameVideoWordTables.Build(frames, sizes, blockCount);
                double buildMillis = build.Elapsed.TotalMilliseconds;

                // Each packed frame keeps the decoder's spare bytes after it. A frame that doesn't get smaller stays as it is, as the LZ4 pass does.
                List<byte[]> words = new List<byte[]>();
                long[] endpointCodes = new long[4];
                long[] selectorCodes = new long[4];
                long storedBlocks = 0;
                for (int i = 0; i < frames.Count; i++)
                {
                    byte[] packed = null;
                    int size = FrameVideoWordCodes.Encode(frames[i], frames[i].Length, blockCount, tables, ref packed);
                    byte[] withSlack = new byte[size + FrameVideoWordCodes.Slack];
                    Buffer.BlockCopy(packed, 0, withSlack, 0, size);
                    words.Add(withSlack);
                    storedBlocks += CountCodes(frames[i], blockCount, withSlack, endpointCodes, selectorCodes);
                }

                long unpackedBytes = sizes.Sum(size => (long)size);
                long lz4Bytes = lz4.Sum(frame => (long)frame.Length);
                long wordBytes = words.Select((frame, i) => (long)Math.Min(frame.Length - FrameVideoWordCodes.Slack, sizes[i])).Sum() + tables.storedSize;

                byte[] output = new byte[sizes.Max() + FrameVideoLz4Decoder.Slack];
                for (int i = 0; i < frames.Count; i++)
                {
                    Array.Clear(output, 0, output.Length);
                    DecodeWords(words[i], frames[i].Length, blockCount, tables, output, true);
                    FrameVideoLz4DecoderTimingTests.AssertStartsWith(frames[i], output, $"{video.name}, word codes through Burst, frame {i}");

                    Array.Clear(output, 0, output.Length);
                    DecodeWords(words[i], frames[i].Length, blockCount, tables, output, false);
                    FrameVideoLz4DecoderTimingTests.AssertStartsWith(frames[i], output, $"{video.name}, word codes as managed code, frame {i}");
                }

                FrameVideoLz4DecoderTimingTests.Timing lz4Time = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeLz4(lz4[i], frames[i].Length, output));
                FrameVideoLz4DecoderTimingTests.Timing wordTime = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeWords(words[i], frames[i].Length, blockCount, tables, output, true));
                FrameVideoLz4DecoderTimingTests.Timing managedTime = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => DecodeWords(words[i], frames[i].Length, blockCount, tables, output, false));

                string snappySize = "n/a";
                string snappyTime = "n/a";
                if (FrameVideoNativeCodecs.HasSnappy)
                {
                    List<byte[]> snappy = frames.Select(FrameVideoNativeCodecs.SnappyPack).ToList();
                    long snappyBytes = snappy.Sum(frame => (long)frame.Length);
                    FrameVideoLz4DecoderTimingTests.Timing native = FrameVideoLz4DecoderTimingTests.Time(frames.Count, i => FrameVideoLz4DecoderTimingTests.UnpackSnappy(snappy[i], output, frames[i].Length));
                    snappySize = $"{100.0 * snappyBytes / unpackedBytes:F1}";
                    snappyTime = $"{native.averageMicros:F1}";
                }

                report.AppendLine($"{AssetDatabase.GetAssetPath(video)} | {frames.Count} | {storedBlocks / frames.Count} | {tables.flags} | {tables.endpointWords.Length}+{tables.selectorWords.Length} words | "
                                  + $"{100.0 * lz4Bytes / unpackedBytes:F1} | {100.0 * wordBytes / unpackedBytes:F1} | {snappySize} | "
                                  + $"{lz4Time.averageMicros:F1} | {wordTime.averageMicros:F1} | {managedTime.averageMicros:F1} | {snappyTime} | {wordTime.averageMicros / lz4Time.averageMicros:F2} | "
                                  + $"{1000.0 * wordTime.averageMicros * frames.Count / Math.Max(1, storedBlocks):F2} | {Shares(endpointCodes)} | {Shares(selectorCodes)} | {buildMillis:F0}");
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
        /// Times frames of 32,400 stored blocks whose codes are all the same, against frames whose codes are random.
        /// A loop with a branch per code would mispredict on the random codes and run far slower. A branch-free loop runs at the same speed.
        /// </summary>
        static string MeasureCodeMixes()
        {
            StringBuilder lines = new StringBuilder();
            lines.AppendLine($"Code mixes, {SyntheticBlocks} stored blocks per frame, 16 frames, microseconds per frame and ns per block, Burst:");

            Random random = new Random(1);
            uint[] tableWords = Enumerable.Range(0, FrameVideoWordCodes.TableLength).Select(i => (uint)random.Next()).ToArray();

            foreach (int flags in new[] { 0, FrameVideoWordCodes.EndpointLookback | FrameVideoWordCodes.SelectorLookback })
            {
                FrameVideoWordTables tables = new FrameVideoWordTables(flags, tableWords.Take(FrameVideoWordTables.LongestStoredTable(flags != 0)).ToArray(),
                    tableWords.Take(FrameVideoWordTables.LongestStoredTable(flags != 0)).ToArray());

                foreach (string mix in new[] { "all 0", "all 1", "all 2", "all 3", "random", "random 1/2/3" })
                {
                    List<byte[]> packed = new List<byte[]>();
                    int frameSize = 0;
                    for (int f = 0; f < 16; f++)
                    {
                        packed.Add(SyntheticFrame(mix, random, out frameSize));
                    }

                    byte[] output = new byte[frameSize + FrameVideoLz4Decoder.Slack];
                    for (int f = 0; f < packed.Count; f++)
                    {
                        DecodeWords(packed[f], frameSize, SyntheticBlocks, tables, output, true);
                    }

                    FrameVideoLz4DecoderTimingTests.Timing timing = FrameVideoLz4DecoderTimingTests.Time(packed.Count, f => DecodeWords(packed[f], frameSize, SyntheticBlocks, tables, output, true));
                    lines.AppendLine($"  flags {flags}, codes {mix}: {timing.averageMicros:F1} us, {1000.0 * timing.averageMicros / SyntheticBlocks:F2} ns per block");
                }
            }

            return lines.ToString();
        }

        /// <summary>A frame whose block map stores every block, with codes picked by <paramref name="mix"/> and random data bytes.</summary>
        static byte[] SyntheticFrame(string mix, Random random, out int frameSize)
        {
            MemoryStream map = new MemoryStream();
            VariableLengthInteger.Write(0, map);
            VariableLengthInteger.Write(SyntheticBlocks, map);
            int mapLength = (int)map.Length;
            frameSize = mapLength + SyntheticBlocks * FrameVideoWordCodes.BlockSize;

            byte[] codes = new byte[(SyntheticBlocks + 1) / 2];
            long dataLength = 0;
            for (int block = 0; block < SyntheticBlocks; block++)
            {
                uint blockCodes = 0;
                for (int kind = 0; kind < 2; kind++)
                {
                    uint code;
                    if (mix == "random")
                        code = (uint)random.Next(4);
                    else if (mix == "random 1/2/3")
                        code = (uint)random.Next(1, 4);
                    else
                        code = (uint)(mix[4] - '0');

                    // The first block has no earlier word to point back to.
                    if (block < 2 && code == 1)
                        code = 3;

                    blockCodes |= code << (2 * kind);
                    dataLength += code + (code & (code >> 1));
                }

                codes[block >> 1] |= (byte)(blockCodes << ((block & 1) << 2));
            }

            byte[] packed = new byte[mapLength + codes.Length + dataLength + FrameVideoWordCodes.Slack];
            map.ToArray().CopyTo(packed, 0);
            codes.CopyTo(packed, mapLength);
            for (long i = mapLength + codes.Length; i < packed.Length; i++)
            {
                packed[i] = (byte)random.Next(256);
            }

            return packed;
        }

#if FRAME_VIDEO_BURST
        /// <summary>Asks the Burst compiler for the assembly of the word decoder and writes it to Temp, a best effort through Burst's internal API.</summary>
        static string WriteDisassembly()
        {
            try
            {
                MethodInfo method = typeof(FrameVideoFrameUnpacker).GetMethod(nameof(FrameVideoFrameUnpacker.DecodeWords));
                Type optionsType = typeof(Unity.Burst.BurstCompilerOptions);
                MethodInfo tryGetOptions = optionsType.GetMethod("TryGetOptions", BindingFlags.Instance | BindingFlags.NonPublic);
                object[] arguments = { method, true, null, false };
                bool hasOptions = (bool)tryGetOptions.Invoke(Unity.Burst.BurstCompiler.Options, arguments);
                if (!hasOptions)
                    return "Disassembly: Burst gave no options for DecodeWords.";

                string options = (string)arguments[2] + "\n--debug=0\n--target=Auto\n--dump=Asm";
                Type service = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(assembly => assembly.GetType("Unity.Burst.LowLevel.BurstCompilerService"))
                    .FirstOrDefault(type => type != null);
                MethodInfo getDisassembly = service?.GetMethod("GetDisassembly", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (getDisassembly == null)
                    return "Disassembly: BurstCompilerService.GetDisassembly isn't there.";

                string assembly = (string)getDisassembly.Invoke(null, new object[] { method, options });
                string path = Path.GetFullPath(Path.Combine("Temp", "FrameVideoWordCodes.DecodeWords.asm.txt"));
                File.WriteAllText(path, assembly ?? "");
                return $"Disassembly: {assembly?.Length ?? 0} characters written to {path}.";
            }
            catch (Exception exception)
            {
                return $"Disassembly failed: {exception.GetBaseException().Message}";
            }
        }
#endif

        static int CountCodes(byte[] frame, int blockCount, byte[] packed, long[] endpointCodes, long[] selectorCodes)
        {
            int mapLength = FrameVideoBlockMap.Read(frame, frame.Length, blockCount, null);
            int storedCount = (frame.Length - mapLength) / FrameVideoWordCodes.BlockSize;
            for (int block = 0; block < storedCount; block++)
            {
                int blockCodes = (packed[mapLength + (block >> 1)] >> ((block & 1) << 2)) & 15;
                endpointCodes[blockCodes & 3]++;
                selectorCodes[blockCodes >> 2]++;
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

        static unsafe void DecodeWords(byte[] packed, int frameSize, int blockCount, FrameVideoWordTables tables, byte[] output, bool throughBurst)
        {
            int written;
            fixed (byte* from = packed)
            fixed (byte* to = output)
            fixed (uint* endpointTable = tables.endpointTable)
            fixed (uint* selectorTable = tables.selectorTable)
            {
                int packedSize = packed.Length - FrameVideoWordCodes.Slack;
                written = throughBurst
                    ? FrameVideoFrameUnpacker.DecodeWords(from, packedSize, to, frameSize, blockCount, endpointTable, selectorTable, tables.flags)
                    : FrameVideoWordCodes.Decode(from, packedSize, to, frameSize, blockCount, endpointTable, selectorTable, tables.flags);
            }

            if (written != frameSize)
                throw new InvalidDataException($"The word codes unpacked a frame to {written} bytes instead of {frameSize}.");
        }
    }
}
