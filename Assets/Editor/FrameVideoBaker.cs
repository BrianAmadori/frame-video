using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Brian.FrameVideo
{
    /// <summary>How a <see cref="FrameVideoBaker.BakeVideoFile"/> ended.</summary>
    public enum FrameVideoBakeResult
    {
        /// <summary>The stream file holds the new frames, and the frame video its new bake result.</summary>
        Baked,

        /// <summary>The user canceled the bake. The partial stream file is deleted, and the frame video's bake result stays.</summary>
        Canceled,

        /// <summary>The bake failed, and the console says why. The partial stream file is deleted, and the frame video's bake result stays.</summary>
        Failed,
    }

    /// <summary>
    /// Bakes a video file into a stream file of compressed frames, with a frame video's bake settings. ffmpeg decodes the video file.
    /// </summary>
    public static class FrameVideoBaker
    {
        const string ProgressTitle = "Baking frame video";

        /// <summary>The width and height of a chunk in blocks: 2048x2048 pixels, 262,144 blocks.</summary>
        const int ChunkBlocks = 512;

        /// <summary>The chunk buffers that exist at most: the one being packed, and two that wait for the main thread to compress them.</summary>
        const int MaxChunkBuffers = 3;

        /// <summary>The buffers of compressed blocks: the one being filled, and two that wait for the writer to cut them into frames.</summary>
        const int CompressedChunkBuffers = 3;

        /// <summary>
        /// Limits the padding and scanning of a frame's block rows to a third of the cores, at least 2. More threads slow down ffmpeg
        /// and Unity's compressor, which run at the same time. On 20 cores, 6 threads baked fastest.
        /// </summary>
        static readonly ParallelOptions PackingOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 3) };

        /// <summary>
        /// The threads that LZ4 packs frames on: a third of the cores, at least 2, beside ffmpeg and Unity's compressor.
        /// Frames pack apart because each one is its own LZ4 block, and the writer puts them into the file in frame order.
        /// On a 1080p BC7 video, packing one frame after another took 3 times as long as compressing.
        /// </summary>
        static readonly int Lz4Threads = Math.Max(2, Environment.ProcessorCount / 3);

        /// <summary>The threads that LZ4 packs frames on in place of <see cref="Lz4Threads"/>, when set above 0.</summary>
        internal static int Lz4ThreadsForTests;

        /// <summary>
        /// The threads that Boludin packs on in place of one per core, when set above 0. Boludin packs after the frames are written, when nothing else runs.
        /// </summary>
        internal static int BoludinThreadsForTests;

        /// <summary>Boludin's loops as kernels, which Burst compiles when com.unity.burst is installed. Created on first use.</summary>
        static unsafe FrameVideoBoludinKernels BoludinKernels => boludinKernels ?? (boludinKernels = new FrameVideoBoludinKernels(
            FrameVideoBoludinBurst.SplitUses, FrameVideoBoludinBurst.AddWords, FrameVideoBoludinBurst.Rehash, FrameVideoBoludinBurst.EncodeWords));

        static FrameVideoBoludinKernels boludinKernels;

        /// <summary>
        /// Fills <paramref name="buffer"/> with the next frame's RGBA32 pixels, bottom row first, and returns the bytes read:
        /// the whole buffer, 0 once there are no more frames, or -1 when <paramref name="isCanceled"/> returned true.
        /// Throws <see cref="InvalidDataException"/> or <see cref="IOException"/> when the frames can't be read.
        /// </summary>
        internal delegate int FrameReader(byte[] buffer, Func<bool> isCanceled);

        /// <summary>
        /// Bakes the video file at <paramref name="videoPath"/> into a new stream file at <paramref name="streamPath"/>,
        /// with <paramref name="video"/>'s bake settings, and writes the bake result into <paramref name="video"/>.
        /// ffprobe reads the video's size, frame rate and alpha. ffmpeg decodes it at the frame rate and size that the settings ask for.
        /// A <see cref="FrameVideo.frameRate"/> of 0 keeps the video's own frame rate, or the images' rate for a video encoded from images.
        /// Deletes the stream file when the bake doesn't finish, and logs why a bake failed.
        /// </summary>
        /// <param name="video">The frame video whose settings the bake follows, and which receives the bake result.</param>
        /// <param name="ffmpegPath">The ffmpeg executable.</param>
        /// <param name="ffprobePath">The ffprobe executable.</param>
        /// <param name="videoPath">The video file to bake.</param>
        /// <param name="streamPath">The new stream file to write.</param>
        /// <param name="decodesInBackground">True to decode on a background thread while compressing. False decodes on the main thread, to compare the two.</param>
        public static FrameVideoBakeResult BakeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, string streamPath, bool decodesInBackground = true)
        {
            string videoName = Path.GetFileName(videoPath);

            return DecodeVideoFile(video, ffmpegPath, ffprobePath, videoPath, decodesInBackground,
                (settings, readFrame, expectedFrameCount) => BakeFrames(video, settings, readFrame, streamPath, videoName, expectedFrameCount));
        }

        /// <summary>Bakes the frames that <paramref name="readFrame"/> gives, and returns how the bake ended.</summary>
        delegate FrameVideoBakeResult DecodedFramesBake(FrameSettings settings, FrameReader readFrame, int expectedFrameCount);

        /// <summary>
        /// Reads the video file at <paramref name="videoPath"/> with ffprobe, starts ffmpeg decoding it at the frame rate and size
        /// that <paramref name="video"/>'s settings ask for, and hands the frames to <paramref name="bake"/>. Logs why the decode failed.
        /// </summary>
        static FrameVideoBakeResult DecodeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, bool decodesInBackground, DecodedFramesBake bake)
        {
            string videoName = Path.GetFileName(videoPath);

            try
            {
                FfmpegArguments.CommandLineRules rules = FfmpegArguments.HostRules;

                EditorUtility.DisplayProgressBar(ProgressTitle, $"Reading {videoName}", 0);
                FfmpegProbe probe = ProbeSource(ffprobePath, videoPath);

                FrameVideoSize.Fit(probe.width, probe.height, video.maxSize, out int contentWidth, out int contentHeight);

                FrameVideoBlockFormat format = FrameVideoFormatChoice.Pick(video.format, probe.hasAlpha);

                // Pass the source's own rate to ffmpeg as the fraction that ffprobe printed, so a rate such as 30000/1001 stays exact.
                string frameRate = probe.frameRate;
                float framesPerSecond = probe.framesPerSecond;
                if (video.frameRate > 0)
                {
                    frameRate = FfmpegArguments.FormatFrameRate(video.frameRate);
                    framesPerSecond = video.frameRate;
                }
                else if (!string.IsNullOrEmpty(video.encodedFromGuid) && video.encodeFrameRate > 0)
                {
                    // Use the images' rate, because an encode leaves out repeated images, which lowers the video's average rate.
                    frameRate = FfmpegArguments.FormatFrameRate(video.encodeFrameRate);
                    framesPerSecond = video.encodeFrameRate;
                }

                int expectedFrameCount = (int)Math.Ceiling(probe.duration * framesPerSecond);
                string DecodeArguments(string outputPath)
                {
                    return FfmpegArguments.Decode(videoPath, frameRate, contentWidth, contentHeight, probe.decoder, outputPath, rules);
                }

                using (FfmpegProcess ffmpeg = FfmpegProcess.StartDecoding(ffmpegPath, DecodeArguments))
                {
                    int ReadFrame(byte[] buffer, Func<bool> isCanceled)
                    {
                        int read = ffmpeg.ReadFrame(buffer, isCanceled);
                        bool hasEnded = read >= 0 && read < buffer.Length;
                        if (!hasEnded)
                            return read;

                        // Check the exit code before a short read counts as the end, because a failed decode also ends the output early.
                        ffmpeg.CheckExitCode();
                        if (read > 0)
                            throw new InvalidDataException($"ffmpeg ended inside a frame of {videoName}.");

                        return 0;
                    }

                    FrameSettings settings = new FrameSettings
                    {
                        contentWidth = contentWidth,
                        contentHeight = contentHeight,
                        framesPerSecond = framesPerSecond,
                        format = format,
                        blackThreshold = video.blackThreshold,
                        // Set the alpha of an opaque GIF too, because ffmpeg decodes every GIF to RGBA.
                        isSourceOpaque = !probe.hasAlpha && !IsGif(probe),
                        decodesInBackground = decodesInBackground,
                    };

                    return bake(settings, ReadFrame, expectedFrameCount);
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"Frame video '{video.name}' failed to bake {videoName}: {exception.Message}", video);
                return FrameVideoBakeResult.Failed;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// Reads the size, frame rate and alpha of the video file at <paramref name="videoPath"/> with ffprobe.
        /// A GIF's rate and alpha come from the file instead, because ffprobe reports every GIF as having alpha, and a rate that misses its frames' delays.
        /// Its rate becomes 100 / gcd(delays), so every frame shows for exactly its delay, and it has alpha when it shows transparency.
        /// Throws <see cref="IOException"/> or <see cref="InvalidDataException"/> when the file can't be read.
        /// </summary>
        internal static FfmpegProbe ProbeSource(string ffprobePath, string videoPath)
        {
            FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoPath, FfmpegArguments.HostRules)));
            if (!IsGif(probe))
                return probe;

            GifTiming timing;
            using (FileStream file = File.OpenRead(videoPath))
                timing = GifTiming.Read(file);

            probe.frameRate = GifTiming.FrameRate(timing.delays);
            probe.framesPerSecond = GifTiming.FramesPerSecond(timing.delays);
            probe.hasAlpha = timing.hasTransparency;
            return probe;
        }

        static bool IsGif(FfmpegProbe probe)
        {
            return probe.codecName == "gif";
        }

        /// <summary>Describes the frames that a bake reads, and how the bake treats them.</summary>
        internal struct FrameSettings
        {
            /// <summary>The width of each frame that <see cref="FrameReader"/> gives, in pixels.</summary>
            public int contentWidth;

            /// <summary>The height of each frame that <see cref="FrameReader"/> gives, in pixels.</summary>
            public int contentHeight;

            /// <summary>The frames per second that the frames play at.</summary>
            public float framesPerSecond;

            /// <summary>The format that the frames bake to. One with alpha keeps the frames' alpha, and an opaque one makes every pixel opaque.</summary>
            public FrameVideoBlockFormat format;

            /// <summary>The brightest channel value that an opaque frame's empty blocks may hold.</summary>
            public int blackThreshold;

            /// <summary>
            /// True when every frame that <see cref="FrameReader"/> gives already has alpha 255, as ffmpeg's frames of a source without alpha do.
            /// False makes an opaque bake set every pixel's alpha to 255 itself.
            /// </summary>
            public bool isSourceOpaque;

            /// <summary>
            /// True to read and pack frames on a background thread while the main thread compresses and writes.
            /// False runs every step on the main thread, which writes the same stream, for comparison.
            /// </summary>
            public bool decodesInBackground;
        }

        /// <summary>
        /// Bakes every frame that <paramref name="readFrame"/> gives into a new stream file at <paramref name="streamPath"/>,
        /// and writes the bake result into <paramref name="video"/> once every frame is baked. Deletes the stream file when the bake doesn't finish.
        /// Shows a progress bar that the user can cancel. Logs how long each step took, or why the bake failed.
        /// </summary>
        /// <param name="video">The frame video that receives the bake result.</param>
        /// <param name="settings">The frames' size, rate and format, and how to compress them.</param>
        /// <param name="readFrame">Gives the frames in order. With <see cref="FrameSettings.decodesInBackground"/>, it runs on a background thread.</param>
        /// <param name="streamPath">The new stream file to write.</param>
        /// <param name="sourceName">The source's name, for the progress bar.</param>
        /// <param name="expectedFrameCount">About how many frames there are, for the progress bar, or 0 when unknown.</param>
        internal static FrameVideoBakeResult BakeFrames(FrameVideo video, FrameSettings settings, FrameReader readFrame, string streamPath, string sourceName, int expectedFrameCount)
        {
            FrameVideoBakeResult result = FrameVideoBakeResult.Failed;
            FrameVideoStreamHeader header;
            double motionWarpedShare = 0;

            try
            {
                result = WriteFrames(video, settings, readFrame, streamPath, sourceName, expectedFrameCount, out header, out double warpedShare);
                motionWarpedShare = warpedShare;
            }
            finally
            {
                // Delete here too, because an exception that WriteFrames doesn't catch also leaves a partial file.
                if (result != FrameVideoBakeResult.Baked)
                    FrameVideoFileRetry.DeleteLeftover(streamPath);
            }

            if (result != FrameVideoBakeResult.Baked)
                return result;

            string losslessPassResult = ApplyLosslessPass(video, streamPath, ref header);
            ApplyResult(video, header);
            video.losslessPassResult = losslessPassResult;
            video.motionResult = MotionResultText(header, streamPath, motionWarpedShare);
            return result;
        }

        /// <summary>
        /// Describes what a motion bake stored, such as "every 2nd frame; fields 9.8% of the file; 58.0% of blocks warp", or returns empty without motion.
        /// </summary>
        static string MotionResultText(FrameVideoStreamHeader header, string streamPath, double warpedShare)
        {
            if (!header.hasMotion)
                return "";

            long fieldBytes = 0;
            for (int i = 0; i < header.motionPairCount; i++)
            {
                fieldBytes += header.motionPackedSizes[i];
            }

            long fileBytes = Math.Max(1, new FileInfo(streamPath).Length);
            string ordinal = header.motionInterval == 2 ? "2nd" : header.motionInterval == 3 ? "3rd" : $"{header.motionInterval}th";
            return string.Format(CultureInfo.InvariantCulture, "every {0} frame; fields {1:0.0}% of the file; {2:0.0}% of blocks warp",
                ordinal, 100.0 * fieldBytes / fileBytes, 100.0 * warpedShare);
        }

        /// <summary>
        /// Settles the stream file's lossless pass after the frames are written as LZ4 or unpacked. Returns what it kept, for example "Boludin, 42.9% (LZ4: 58.4%)".
        /// For Auto or Boludin, it packs the stream with Boludin, and replaces the file when Boludin is kept: always when forced, and with Auto when it is smaller.
        /// </summary>
        /// <param name="video">The frame video being baked, whose <see cref="FrameVideo.losslessPass"/> picks the pass.</param>
        /// <param name="streamPath">The written stream file, which this may replace.</param>
        /// <param name="header">The written stream's header, replaced by the Boludin stream's header when Boludin is kept.</param>
        static string ApplyLosslessPass(FrameVideo video, string streamPath, ref FrameVideoStreamHeader header)
        {
            FrameVideoLosslessPass requested = video.losslessPass;
            FrameVideoLosslessChoice.MeasureFrames(header, out long writtenBytes, out long unpackedBytes);
            double writtenShare = (double)writtenBytes / Math.Max(1, unpackedBytes);

            if (!FrameVideoLosslessChoice.TriesBoludin(requested))
            {
                FrameVideoLosslessPass written = header.compression == FrameVideoStreamFormat.CompressionNone ? FrameVideoLosslessPass.None : FrameVideoLosslessPass.Lz4;
                return FrameVideoLosslessChoice.Describe(written, writtenShare, FrameVideoLosslessPass.Auto, 0);
            }

            string scratchPath = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            string boludinPath = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Stopwatch time = Stopwatch.StartNew();

            try
            {
                EditorUtility.DisplayProgressBar(ProgressTitle, $"{video.name}: packing with Boludin", 1);

                FrameVideoBoludinPacker packer;
                FrameVideoLosslessPass kept;
                using (FileStream source = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    using (FileStream scratch = CreateTempFile(scratchPath, FileAccess.ReadWrite))
                    {
                        packer = FrameVideoBoludinPacker.Pack(source, scratch, BoludinThreadsForTests, BoludinKernels);
                        kept = FrameVideoLosslessChoice.Pick(requested, packer.packedBytes, writtenBytes);

                        if (kept == FrameVideoLosslessPass.Boludin)
                        {
                            using (FileStream output = CreateTempFile(boludinPath, FileAccess.Write))
                            {
                                packer.Write(output);
                            }
                        }
                    }
                }

                double boludinShare = (double)packer.packedBytes / Math.Max(1, packer.unpackedBytes);
                FrameVideoLosslessPass written = header.compression == FrameVideoStreamFormat.CompressionNone ? FrameVideoLosslessPass.None : FrameVideoLosslessPass.Lz4;
                string description;

                if (kept == FrameVideoLosslessPass.Boludin)
                {
                    FrameVideoFileRetry.WhileLocked(() => File.Copy(boludinPath, streamPath, true));
                    header = packer.header;
                    description = FrameVideoLosslessChoice.Describe(FrameVideoLosslessPass.Boludin, boludinShare, written, writtenShare);
                }
                else
                {
                    description = FrameVideoLosslessChoice.Describe(written, writtenShare, FrameVideoLosslessPass.Boludin, boludinShare);
                }

                Debug.Log($"Frame video '{video.name}' kept the lossless pass {description}, after packing with Boludin in {time.Elapsed.TotalSeconds:0.0} s on {packer.threadCount} threads: "
                          + $"tables {packer.tableTime.TotalSeconds:0.0} s, frames {packer.frameTime.TotalSeconds:0.0} s.", video);
                return description;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                FrameVideoFileRetry.DeleteLeftover(scratchPath);
                FrameVideoFileRetry.DeleteLeftover(boludinPath);
            }
        }

        /// <summary>
        /// Writes every frame that <paramref name="readFrame"/> gives into a new stream file at <paramref name="outputPath"/>, and hands back its header.
        /// Leaves <paramref name="video"/> as it is, and leaves a partial file at <paramref name="outputPath"/> when the bake doesn't finish.
        /// Shows a progress bar that the user can cancel. Logs how long each step took, or why the bake failed.
        /// </summary>
        /// <param name="video">The frame video being baked, named in the log.</param>
        /// <param name="settings">The frames' size, rate and format, and how to compress them.</param>
        /// <param name="readFrame">Gives the frames in order. With <see cref="FrameSettings.decodesInBackground"/>, it runs on a background thread.</param>
        /// <param name="outputPath">The stream file to write.</param>
        /// <param name="sourceName">The source's name, for the progress bar.</param>
        /// <param name="expectedFrameCount">About how many frames there are, for the progress bar, or 0 when unknown.</param>
        /// <param name="header">The written stream's header, with its frame count, once the bake finished.</param>
        static FrameVideoBakeResult WriteFrames(FrameVideo video, FrameSettings settings, FrameReader readFrame, string outputPath, string sourceName, int expectedFrameCount,
            out FrameVideoStreamHeader header, out double motionWarpedShare)
        {
            motionWarpedShare = 0;
            // Keep the frames under Temp, outside the import results, until the frame table that goes first is written.
            string frameDataPath = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch compressTime = new Stopwatch();

            FrameVideoBlockFormat format = settings.format;
            int blockSize = format.blockBytes;

            header = new FrameVideoStreamHeader
            {
                width = FrameVideoPadding.PadToBlock(settings.contentWidth),
                height = FrameVideoPadding.PadToBlock(settings.contentHeight),
                contentWidth = settings.contentWidth,
                contentHeight = settings.contentHeight,
                framesPerSecond = settings.framesPerSecond,
                textureFormat = format.textureFormat,
                blockSize = blockSize,
                emptyBlock = format.EmptyBlock(),
            };

            // With motion, the stream stores every Nth decoded frame at 1/N of the rate, and a field per pair rebuilds the rest.
            FrameVideoMotionBake motion = null;
            if (video.interpolateMotion)
            {
                FrameVideoMotionSettings motionSettings = MotionSettingsOf(video);
                header.framesPerSecond = settings.framesPerSecond / motionSettings.interval;
                header.motionFlags = FrameVideoStreamFormat.MotionFlagHasMotion;
                header.motionInterval = motionSettings.interval;
                header.motionBlockSize = motionSettings.blockSize;
                header.motionSearchRange = motionSettings.searchRange;

                int motionThreads = MotionThreadsForTests > 0 ? MotionThreadsForTests : MotionThreads;
                motion = new FrameVideoMotionBake(readFrame, settings.contentWidth, settings.contentHeight, header.width, header.height, format.hasAlpha,
                    settings.blackThreshold, motionSettings, motionThreads, FrameVideoMotionBurst.Kernels);
                readFrame = motion.Read;
                expectedFrameCount = FrameVideoTiming.MotionStoredFrameCount(expectedFrameCount, motionSettings.interval);
            }

            try
            {
                using (motion)
                using (FrameProducer producer = new FrameProducer(settings, header, readFrame))
                {
                    using (IFrameVideoBlockEncoder encoder = FrameVideoBlockEncoders.For(format))
                    {
                        using (FileStream file = CreateTempFile(outputPath, FileAccess.Write))
                        {
                            using (FileStream frameData = CreateTempFile(frameDataPath, FileAccess.ReadWrite))
                            {
                                // Pack with LZ4 unless the lossless pass is None. Boludin packs from the written stream afterwards.
                                FrameVideoFramePacker framePacker = video.losslessPass == FrameVideoLosslessPass.None ? null : (FrameVideoFramePacker)FrameVideoLz4Encoder.Pack;
                                FrameVideoStreamWriter streamWriter = new FrameVideoStreamWriter(file, frameData, header, framePacker);

                                // Get the lossy pass, which is null when the format has none or the strength is 0.
                                IFrameVideoBlockPass pass = FrameVideoBlockPasses.For(format, video.compressionStrength);

                                // Run the pass on the LZ4 threads, on each frame just before LZ4 packs it.
                                int lz4Threads = Lz4ThreadsForTests > 0 ? Lz4ThreadsForTests : Lz4Threads;
                                if (framePacker == null && pass == null)
                                    lz4Threads = 1;

                                using (FrameWriter writer = new FrameWriter(streamWriter, blockSize, ChunkBlocks * ChunkBlocks * blockSize, producer.RecycleRuns, sourceName, lz4Threads,
                                           pass, producer.RecycleBuffer))
                                {
                                    if (settings.decodesInBackground)
                                    {
                                        producer.StartThread();
                                        writer.StartThread();
                                    }

                                    bool hasEnded = false;
                                    while (!hasEnded)
                                    {
                                        int framesProduced = producer.framesProduced;
                                        bool isCanceled = EditorUtility.DisplayCancelableProgressBar(ProgressTitle, FrameProgressInfo(sourceName, framesProduced, expectedFrameCount), FrameProgress(framesProduced, expectedFrameCount))
                                                          || CancelsForTests();
                                        if (isCanceled)
                                            return FrameVideoBakeResult.Canceled;

                                        writer.ThrowIfFailed();

                                        FrameProducer.Item item = producer.TakeNext();
                                        if (item == null)
                                            continue;

                                        switch (item.kind)
                                        {
                                            case FrameProducer.ItemKind.Frame:
                                                writer.AddFrame(item.blockRuns, item.blockCount);
                                                break;

                                            case FrameProducer.ItemKind.Chunk:
                                                byte[] blocks = writer.TakeBlockBuffer();

                                                compressTime.Start();
                                                encoder.Encode(item.chunk, blocks);
                                                compressTime.Stop();

                                                // Hand the chunk to the writer, because a pass such as RDO needs the pixels that each block was compressed from.
                                                if (pass != null && pass.needsPixels)
                                                {
                                                    writer.AddChunk(blocks, item.chunk.blockCount, item.chunk);
                                                }
                                                else
                                                {
                                                    producer.RecycleBuffer(item.chunk.pixels);
                                                    writer.AddChunk(blocks, item.chunk.blockCount, null);
                                                }

                                                break;

                                            case FrameProducer.ItemKind.End:
                                                hasEnded = true;
                                                break;

                                            case FrameProducer.ItemKind.Canceled:
                                                return FrameVideoBakeResult.Canceled;

                                            case FrameProducer.ItemKind.Failed:
                                                ExceptionDispatchInfo.Capture(item.exception).Throw();
                                                break;
                                        }
                                    }

                                    // Every motion field has started by now, because every stored frame was read.
                                    string motionStep = "";
                                    if (motion != null)
                                    {
                                        List<byte[]> fields = motion.Finish(out long warpedBlocks, out long motionBlocks, out long fieldBytes);
                                        streamWriter.SetMotionFields(fields);
                                        header.motionSourceFrameCount = motion.decodedFrameCount;
                                        motionWarpedShare = (double)warpedBlocks / Math.Max(1, motionBlocks);
                                        motionStep = $"; motion fields for {fields.Count} pairs took {motion.buildTimeTotal.TotalSeconds:0.0} s over up to {motion.threadCount} threads, "
                                                     + $"{motion.buildTimeTotal.TotalMilliseconds / Math.Max(1, fields.Count):0.0} ms per pair, {fieldBytes / Math.Max(1, fields.Count)} bytes per pair, "
                                                     + $"{100.0 * motionWarpedShare:0.0}% of blocks warp";
                                    }

                                    writer.Finish();

                                    string packThread = "";
                                    string writeThread = "";
                                    if (settings.decodesInBackground)
                                    {
                                        packThread = " on a background thread";
                                        writeThread = " on another background thread";
                                    }

                                    // The write step's time includes waiting for LZ4 and the pass, whose own times are summed over their threads.
                                    string lz4Step = "";
                                    if (framePacker != null)
                                        lz4Step = $", which waited {writer.packWaitTime.TotalSeconds:0.0} s for LZ4 packing frames for {writer.lz4Time.TotalSeconds:0.0} s on up to {writer.packThreadCount} threads";

                                    int frameCount = streamWriter.framesWritten;
                                    string rdoStep = "";
                                    if (pass != null)
                                    {
                                        double changedShare = 100.0 * writer.passChangedBlocks / Math.Max(1, writer.passStoredBlocks);
                                        // Count the share over the blocks that the stream stores, and the time over the frames that the pass ran on.
                                        rdoStep = $"; RDO ({format.name}) at compression strength {video.compressionStrength} changed {changedShare:0.0}% of the stored blocks in {writer.passTime.TotalSeconds:0.0} s "
                                                  + $"over up to {writer.packThreadCount} threads, {writer.passTime.TotalMilliseconds / Math.Max(1, writer.passFrames):0.0} ms per frame over {writer.passFrames} frames";
                                        if (framePacker == null)
                                            rdoStep += $", and the writer waited {writer.packWaitTime.TotalSeconds:0.0} s for it";
                                    }

                                    double seconds = total.Elapsed.TotalSeconds;
                                    Debug.Log($"Frame video '{video.name}' baked {frameCount} frames ({streamWriter.heldFramesWritten} held, stored once) of {sourceName} in {seconds:0.0} s, {seconds * 1000 / frameCount:0.0} ms per frame. "
                                              + $"Steps: read {producer.readTime.Elapsed.TotalSeconds:0.0} s and pack {producer.packTime.Elapsed.TotalSeconds:0.0} s{packThread}, "
                                              + $"which also waited {producer.bufferWaitTime.Elapsed.TotalSeconds:0.0} s for chunk buffers; "
                                              + $"compress {compressTime.Elapsed.TotalSeconds:0.0} s on the main thread; write {writer.writeTime.Elapsed.TotalSeconds:0.0} s{writeThread}{lz4Step}{rdoStep}{motionStep}.", video);
                                }
                            }
                        }
                    }
                }

                return FrameVideoBakeResult.Baked;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"Frame video '{video.name}' failed to bake {sourceName}: {exception.Message}", video);
                return FrameVideoBakeResult.Failed;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                FrameVideoFileRetry.DeleteLeftover(frameDataPath);
            }
        }

        /// <summary>Returns the bake's motion settings from <paramref name="video"/>'s, clamped to the ranges that a stream holds.</summary>
        internal static FrameVideoMotionSettings MotionSettingsOf(FrameVideo video)
        {
            return new FrameVideoMotionSettings
            {
                interval = Math.Min(Math.Max(video.storedFrameInterval, FrameVideoMotion.MinInterval), FrameVideoMotion.MaxInterval),
                blockSize = video.motionBlockSize == FrameVideoMotionBlockSize.Pixels16 ? FrameVideoMotion.LargeBlock : FrameVideoMotion.SmallBlock,
                searchRange = video.motionSearchRange == FrameVideoMotionSearchRange.Pixels32 ? FrameVideoMotion.LongRange : FrameVideoMotion.ShortRange,
                biasPercent = Math.Min(Math.Max(video.motionBias, -50), 50),
            };
        }

        /// <summary>The most motion fields that build at once: half the cores, at least 2, because the search is the heaviest step of a motion bake.</summary>
        static readonly int MotionThreads = Math.Max(2, Environment.ProcessorCount / 2);

        /// <summary>The most motion fields that build at once in place of <see cref="MotionThreads"/>, when set above 0.</summary>
        internal static int MotionThreadsForTests;

        /// <summary>Returns true to cancel a bake at its next frame, like the progress bar's Cancel button.</summary>
        internal static Func<bool> CancelsForTests = () => false;

        static string FrameProgressInfo(string sourceName, int frame, int expectedFrameCount)
        {
            if (expectedFrameCount <= 0)
                return $"{sourceName}: frame {frame + 1}";

            return $"{sourceName}: frame {frame + 1} of about {expectedFrameCount}";
        }

        static float FrameProgress(int frame, int expectedFrameCount)
        {
            // Stop the bar short of full until the frames end, because ffprobe's duration only estimates the frame count.
            if (expectedFrameCount <= 0)
                return 0;

            return Mathf.Min(0.99f, (float)frame / expectedFrameCount);
        }

        /// <summary>
        /// Copies the picture rows of one block row (RGBA32 bytes, bottom row first) into the padded frame at the same place,
        /// and fills that block row's padding on the right and top by repeating the picture's edge pixels.
        /// Several threads can pad different block rows at once, because each block row touches its own rows.
        /// </summary>
        /// <param name="forcesOpaque">True to set every pixel's alpha to 255, for an opaque bake of frames that may hold other alpha.</param>
        static void PadBlockRow(byte[] pixels, int contentWidth, int contentHeight, int width, bool forcesOpaque, byte[] padded, int blockRow)
        {
            // The padding is under 4 pixels, so it never changes whether a block is stored.
            int contentRowBytes = contentWidth * 4;
            int rowBytes = width * 4;
            int firstRow = blockRow * FrameVideoBlockMap.BlockPixels;

            for (int y = firstRow; y < firstRow + FrameVideoBlockMap.BlockPixels; y++)
            {
                int target = y * rowBytes;

                // A row above the picture repeats its top row, which this block row already copied.
                if (y >= contentHeight)
                {
                    Buffer.BlockCopy(padded, (contentHeight - 1) * rowBytes, padded, target, rowBytes);
                    continue;
                }

                Buffer.BlockCopy(pixels, y * contentRowBytes, padded, target, contentRowBytes);

                // Repeat the edges, so bilinear sampling at the crop doesn't blend in black or transparent pixels.
                int edgePixel = target + contentRowBytes - 4;
                for (int column = contentRowBytes; column < rowBytes; column += 4)
                {
                    Buffer.BlockCopy(padded, edgePixel, padded, target + column, 4);
                }

                // Make every pixel opaque in an opaque bake, so BC1 never encodes punch-through alpha.
                if (!forcesOpaque)
                    continue;

                int rowEnd = target + rowBytes;
                for (int alpha = target + 3; alpha < rowEnd; alpha += 4)
                {
                    padded[alpha] = 255;
                }
            }
        }

        /// <summary>
        /// Writes the bake result into <paramref name="video"/>: the frame size, frame count, frame rate and texture format.
        /// </summary>
        static void ApplyResult(FrameVideo video, FrameVideoStreamHeader header)
        {
            video.width = header.width;
            video.height = header.height;
            video.contentWidth = header.contentWidth;
            video.contentHeight = header.contentHeight;
            video.frameCount = header.frameCount;
            video.framesPerSecond = header.framesPerSecond;
            video.textureFormat = (TextureFormat)header.textureFormat;
            video.motionInterval = header.hasMotion ? header.motionInterval : 0;
            video.motionSourceFrames = header.hasMotion ? header.motionSourceFrameCount : 0;
        }

        /// <summary>
        /// Creates the temp file at <paramref name="path"/>, replacing an earlier bake's leftover, which an antivirus scan can still hold for a moment.
        /// </summary>
        static FileStream CreateTempFile(string path, FileAccess access)
        {
            FileStream file = null;
            FrameVideoFileRetry.WhileLocked(() => file = new FileStream(path, FileMode.Create, access, FileShare.None));
            return file;
        }

        /// <summary>
        /// Reads frames, pads each to whole blocks, finds its stored blocks, and packs them into chunks, one frame per <see cref="Step"/>.
        /// It runs on a background thread once started, or one step at a time from <see cref="TakeNext"/>.
        /// It's safe off the main thread, because it touches no Unity object.
        /// </summary>
        sealed class FrameProducer : IDisposable
        {
            /// <summary>What an <see cref="Item"/> carries.</summary>
            public enum ItemKind
            {
                /// <summary>A frame's block runs and its stored block count.</summary>
                Frame,

                /// <summary>A chunk of packed blocks to compress.</summary>
                Chunk,

                /// <summary>The frames ended, and every chunk was handed over.</summary>
                End,

                /// <summary>The frame reader saw Cancel.</summary>
                Canceled,

                /// <summary>Reading or packing threw. The exception says why.</summary>
                Failed,
            }

            /// <summary>One result of the producer, in the order that it happened.</summary>
            public sealed class Item
            {
                public ItemKind kind;
                public List<int> blockRuns;
                public int blockCount;
                public FrameVideoChunk chunk;
                public Exception exception;
            }

            /// <summary>Time spent waiting for the frame reader.</summary>
            public readonly Stopwatch readTime = new Stopwatch();

            /// <summary>Time spent padding, finding stored blocks and packing.</summary>
            public readonly Stopwatch packTime = new Stopwatch();

            /// <summary>Time spent waiting for the main thread to give back a chunk buffer.</summary>
            public readonly Stopwatch bufferWaitTime = new Stopwatch();

            readonly FrameSettings settings;
            readonly FrameVideoStreamHeader header;
            readonly FrameReader readFrame;
            readonly FrameVideoBlockPacker packer;
            readonly byte[] contentPixels;
            readonly byte[] paddedPixels;
            readonly bool forcesOpaque;
            readonly BlockingCollection<Item> items = new BlockingCollection<Item>();
            readonly BlockingCollection<byte[]> freeBuffers = new BlockingCollection<byte[]>();
            readonly bool[] storedBlocks;
            readonly BlockingCollection<List<int>> freeRuns = new BlockingCollection<List<int>>();
            readonly CancellationTokenSource cancel = new CancellationTokenSource();
            Thread thread;
            int createdBuffers;
            int framesProducedValue;
            bool hasStopped;

            public FrameProducer(FrameSettings settings, FrameVideoStreamHeader header, FrameReader readFrame)
            {
                this.settings = settings;
                this.header = header;
                this.readFrame = readFrame;
                packer = new FrameVideoBlockPacker(ChunkBlocks, ChunkBlocks, TakeBuffer);
                contentPixels = new byte[settings.contentWidth * settings.contentHeight * 4];
                paddedPixels = new byte[header.width * header.height * 4];
                storedBlocks = new bool[header.blockCount];
                forcesOpaque = !settings.format.hasAlpha && !settings.isSourceOpaque;
            }

            /// <summary>The number of frames read and packed so far.</summary>
            public int framesProduced => Volatile.Read(ref framesProducedValue);

            /// <summary>Starts reading and packing on a background thread, ahead of the main thread.</summary>
            public void StartThread()
            {
                thread = new Thread(() =>
                {
                    while (StepSafely())
                    {
                    }
                })
                {
                    IsBackground = true,
                    Name = "Frame Video bake",
                };

                thread.Start();
            }

            /// <summary>
            /// Returns the next item. Waits up to 100 ms for one on a background thread, and returns null when none came.
            /// Without a background thread, runs the next step first when no item is waiting.
            /// </summary>
            public Item TakeNext()
            {
                bool needsStep = thread == null && items.Count == 0 && !hasStopped;
                if (needsStep)
                    StepSafely();

                if (items.TryTake(out Item item, 100))
                    return item;

                return null;
            }

            /// <summary>Gives back a chunk's pixel buffer once the chunk is compressed. Safe from any thread.</summary>
            public void RecycleBuffer(byte[] buffer)
            {
                freeBuffers.Add(buffer);
            }

            /// <summary>Gives back a frame's block runs once the frame is written, for a later frame to reuse. Safe from any thread.</summary>
            public void RecycleRuns(List<int> blockRuns)
            {
                freeRuns.Add(blockRuns);
            }

            public void Dispose()
            {
                cancel.Cancel();
                thread?.Join();
                cancel.Dispose();
            }

            bool StepSafely()
            {
                try
                {
                    bool hasMore = Step();
                    if (!hasMore)
                        hasStopped = true;

                    return hasMore;
                }
                catch (OperationCanceledException)
                {
                    items.Add(new Item { kind = ItemKind.Canceled });
                }
                catch (Exception exception)
                {
                    items.Add(new Item { kind = ItemKind.Failed, exception = exception });
                }

                hasStopped = true;
                return false;
            }

            /// <summary>Reads and packs one frame. Returns false once the frames ended or the read was canceled.</summary>
            bool Step()
            {
                readTime.Start();
                int read = readFrame(contentPixels, () => cancel.IsCancellationRequested);
                readTime.Stop();

                if (read < 0)
                {
                    items.Add(new Item { kind = ItemKind.Canceled });
                    return false;
                }

                packTime.Start();

                if (read == 0)
                {
                    packer.Flush(AddChunk);

                    // Stop the step times first, because the main thread reads them once it takes End.
                    packTime.Stop();
                    items.Add(new Item { kind = ItemKind.End });
                    return false;
                }

                // Pad and scan each block row while its pixels are still in the core's cache.
                Parallel.For(0, header.height / FrameVideoBlockMap.BlockPixels, PackingOptions, blockRow =>
                {
                    PadBlockRow(contentPixels, header.contentWidth, header.contentHeight, header.width, forcesOpaque, paddedPixels, blockRow);
                    FrameVideoBlockMap.FindStoredBlocks(paddedPixels, header.width, header.height, settings.format.hasAlpha, settings.blackThreshold, storedBlocks, blockRow, 1);
                });

                FrameVideoPackedFrame packed = packer.AddFrame(paddedPixels, header.width, header.height, storedBlocks, AddChunk);

                // Hand the writer the frame's runs, which are small, because it keeps the frame until its last chunk fills.
                if (!freeRuns.TryTake(out List<int> blockRuns))
                    blockRuns = new List<int>();

                FrameVideoBlockMap.GetRuns(storedBlocks, blockRuns);
                items.Add(new Item { kind = ItemKind.Frame, blockRuns = blockRuns, blockCount = packed.blockCount });

                packTime.Stop();
                Interlocked.Increment(ref framesProducedValue);
                return true;
            }

            void AddChunk(FrameVideoChunk chunk)
            {
                items.Add(new Item { kind = ItemKind.Chunk, chunk = chunk });
            }

            /// <summary>
            /// Returns a free chunk buffer. Creates a new one while fewer than <see cref="MaxChunkBuffers"/> exist, then waits for the main thread to give one back.
            /// This keeps a background producer only a few chunks ahead.
            /// </summary>
            byte[] TakeBuffer()
            {
                if (freeBuffers.TryTake(out byte[] buffer))
                    return buffer;

                // Without a background thread, create new buffers, because chunks compress only after their whole frame is packed.
                bool canCreate = createdBuffers < MaxChunkBuffers || thread == null;
                if (canCreate)
                {
                    createdBuffers++;
                    return new byte[packer.bufferSize];
                }

                packTime.Stop();
                bufferWaitTime.Start();

                try
                {
                    return freeBuffers.Take(cancel.Token);
                }
                finally
                {
                    bufferWaitTime.Stop();
                    packTime.Start();
                }
            }
        }

        /// <summary>
        /// Cuts the compressed chunks back into frames and writes each frame once all its blocks are back, in frame order.
        /// It runs on a background thread once started, or inline in each call. It touches no Unity object.
        /// Frames pack with LZ4 on several threads while it cuts the next ones, and go into the file in frame order.
        /// A lossy pass such as RDO runs on each frame on the same thread, just before LZ4. When the pass needs pixels, the writer cuts the chunks' pixels into frames too.
        /// </summary>
        sealed class FrameWriter : IDisposable
        {
            enum ItemKind
            {
                Frame,
                Chunk,
                End,
            }

            struct Item
            {
                public ItemKind kind;
                public List<int> blockRuns;
                public int blockCount;
                public byte[] blocks;
                public FrameVideoChunk chunk;
            }

            /// <summary>One frame between cutting and writing: the frame as the stream stores it, and its blocks' pixels for a pass that needs them.</summary>
            sealed class PackingFrame
            {
                public readonly FrameVideoPendingFrame frame = new FrameVideoPendingFrame();
                public readonly byte[] scratch;
                public byte[] pixels = new byte[0];
                public int changedBlocks;

                public PackingFrame(int scratchBytes)
                {
                    scratch = new byte[scratchBytes];
                }
            }

            /// <summary>Time spent cutting chunks into frames and writing them, waiting for LZ4 and the pass included.</summary>
            public readonly Stopwatch writeTime = new Stopwatch();

            /// <summary>The time LZ4 took to pack the frames, summed over its threads.</summary>
            public TimeSpan lz4Time => packing.workTime - passTime;

            /// <summary>The time the lossy pass took over the frames, summed over its threads.</summary>
            public TimeSpan passTime => TimeSpan.FromSeconds((double)Interlocked.Read(ref passTicks) / Stopwatch.Frequency);

            /// <summary>The time the writer waited for frames to finish the pass and LZ4.</summary>
            public TimeSpan packWaitTime => packing.waitTime.Elapsed;

            /// <summary>The most frames going through the pass and LZ4 at once.</summary>
            public int packThreadCount => packing.threadCount;

            /// <summary>The stored blocks that the pass gave other bytes, over the frames that the stream stores. A held frame counts once, because it is stored once.</summary>
            public long passChangedBlocks { get; private set; }

            /// <summary>The stored blocks of the frames that the stream stores, while a pass runs.</summary>
            public long passStoredBlocks { get; private set; }

            /// <summary>
            /// The frames that the pass ran on, which are the frames with a stored block. A held frame counts, because the pass runs
            /// before the writer finds that it repeats the frame before.
            /// </summary>
            public int passFrames { get; private set; }

            readonly FrameVideoStreamWriter streamWriter;
            readonly FrameVideoBlockSlicer slicer;
            readonly FrameVideoBlockSlicer pixelSlicer;
            readonly Action<List<int>> recycleRuns;
            readonly Action<byte[]> recycleChunkPixels;
            readonly string sourceName;
            readonly IFrameVideoBlockPass pass;
            readonly BlockingCollection<Item> items = new BlockingCollection<Item>();
            readonly BlockingCollection<byte[]> freeBlockBuffers = new BlockingCollection<byte[]>();
            readonly FrameVideoOrderedWork<PackingFrame> packing;
            readonly Stack<PackingFrame> freeFrames = new Stack<PackingFrame>();
            byte[] chunkBlockPixels = new byte[0];
            long passTicks;
            Thread thread;
            volatile Exception failure;
            volatile bool isStopping;

            /// <param name="streamWriter">The stream the frames go to.</param>
            /// <param name="blockSize">The size of one compressed block: 8 for BC1, 16 for BC7.</param>
            /// <param name="chunkBlockBytes">The size of one chunk's compressed blocks, for <see cref="TakeBlockBuffer"/>.</param>
            /// <param name="recycleRuns">Receives each frame's block runs once the frame is written.</param>
            /// <param name="sourceName">The source's name, for errors.</param>
            /// <param name="packThreads">The most frames going through the pass and LZ4 at once.</param>
            /// <param name="pass">The lossy pass each frame goes through before LZ4, or null for none.</param>
            /// <param name="recycleChunkPixels">Receives the pixel buffer of each chunk handed to <see cref="AddChunk"/>, once its pixels are copied.</param>
            public FrameWriter(FrameVideoStreamWriter streamWriter, int blockSize, int chunkBlockBytes, Action<List<int>> recycleRuns, string sourceName, int packThreads,
                IFrameVideoBlockPass pass, Action<byte[]> recycleChunkPixels)
            {
                this.streamWriter = streamWriter;
                this.recycleRuns = recycleRuns;
                this.recycleChunkPixels = recycleChunkPixels;
                this.sourceName = sourceName;
                this.pass = pass;
                slicer = new FrameVideoBlockSlicer(blockSize);
                if (pass != null && pass.needsPixels)
                    pixelSlicer = new FrameVideoBlockSlicer(FrameVideoBlockPacker.BlockPixelBytes);

                packing = new FrameVideoOrderedWork<PackingFrame>(packThreads, PackFrame, CommitFrame);

                for (int i = 0; i < CompressedChunkBuffers; i++)
                {
                    freeBlockBuffers.Add(new byte[chunkBlockBytes]);
                }
            }

            /// <summary>Starts cutting and writing on a background thread, behind the main thread.</summary>
            public void StartThread()
            {
                thread = new Thread(() =>
                {
                    foreach (Item item in items.GetConsumingEnumerable())
                    {
                        // Still give chunk buffers back after a failure or a stop, or the main thread and the producer would wait forever.
                        bool isSkipped = failure != null || isStopping;
                        if (isSkipped)
                        {
                            if (item.kind == ItemKind.Chunk)
                                ReturnBuffers(item);

                            continue;
                        }

                        try
                        {
                            Handle(item);
                        }
                        catch (Exception exception)
                        {
                            failure = exception;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "Frame Video write",
                };

                thread.Start();
            }

            /// <summary>
            /// Returns a buffer for one chunk's compressed blocks, to fill and pass to <see cref="AddChunk"/>.
            /// Waits while the writer still cuts every buffer's chunk.
            /// </summary>
            public byte[] TakeBlockBuffer()
            {
                return freeBlockBuffers.Take();
            }

            /// <summary>Adds the next frame's block runs, and how many of its blocks are stored.</summary>
            public void AddFrame(List<int> blockRuns, int blockCount)
            {
                Add(new Item { kind = ItemKind.Frame, blockRuns = blockRuns, blockCount = blockCount });
            }

            /// <summary>
            /// Adds the next chunk's compressed blocks, in a buffer from <see cref="TakeBlockBuffer"/>, which goes back once cut.
            /// With a pass that needs pixels, <paramref name="chunk"/> is the chunk that the blocks were compressed from, and its pixel buffer goes back
            /// once its pixels are copied. Without one, it is null.
            /// </summary>
            public void AddChunk(byte[] blocks, int blockCount, FrameVideoChunk chunk)
            {
                Add(new Item { kind = ItemKind.Chunk, blocks = blocks, blockCount = blockCount, chunk = chunk });
            }

            /// <summary>Throws what the background thread's writing threw, if anything.</summary>
            public void ThrowIfFailed()
            {
                Exception thrown = failure;
                if (thrown != null)
                    ExceptionDispatchInfo.Capture(thrown).Throw();
            }

            /// <summary>
            /// Writes the frames still waiting and finishes the stream. Throws <see cref="InvalidDataException"/> when a frame
            /// didn't get all its blocks back or no frame came, and throws what writing threw.
            /// </summary>
            public void Finish()
            {
                Add(new Item { kind = ItemKind.End });

                if (thread != null)
                {
                    items.CompleteAdding();
                    thread.Join();
                    thread = null;
                }

                ThrowIfFailed();
            }

            public void Dispose()
            {
                if (thread != null)
                {
                    isStopping = true;
                    items.CompleteAdding();
                    thread.Join();
                }

                // Drop the frames that may still be packing after a failure or a cancel, because they touch only their own buffers.
                packing.Dispose();
            }

            void Add(Item item)
            {
                if (thread == null)
                    Handle(item);
                else
                    items.Add(item);
            }

            void Handle(Item item)
            {
                writeTime.Start();

                try
                {
                    switch (item.kind)
                    {
                        case ItemKind.Frame:
                            slicer.AddFrame(item.blockRuns, item.blockCount);
                            pixelSlicer?.AddFrame(null, item.blockCount);
                            break;

                        case ItemKind.Chunk:
                            try
                            {
                                slicer.AddCompressedChunk(item.blocks, 0, item.blockCount);

                                if (pixelSlicer != null)
                                {
                                    int pixelBytes = item.blockCount * FrameVideoBlockPacker.BlockPixelBytes;
                                    if (chunkBlockPixels.Length < pixelBytes)
                                        chunkBlockPixels = new byte[pixelBytes];

                                    FrameVideoBlockPacker.CopyBlockPixels(item.chunk, 0, item.blockCount, chunkBlockPixels, 0);
                                    pixelSlicer.AddCompressedChunk(chunkBlockPixels, 0, item.blockCount);
                                }
                            }
                            finally
                            {
                                ReturnBuffers(item);
                            }

                            break;

                        case ItemKind.End:
                            WriteReadyFrames();
                            packing.FinishAll();

                            if (slicer.pendingFrameCount > 0)
                                throw new InvalidDataException($"{slicer.pendingFrameCount} frames of {sourceName} didn't get all their compressed blocks back.");

                            if (streamWriter.framesWritten == 0)
                                throw new InvalidDataException($"{sourceName} gave no frames.");

                            streamWriter.Finish();
                            return;
                    }

                    WriteReadyFrames();
                }
                finally
                {
                    writeTime.Stop();
                }
            }

            /// <summary>Gives back a chunk item's block buffer, and its pixel buffer when the writer took one.</summary>
            void ReturnBuffers(Item item)
            {
                freeBlockBuffers.Add(item.blocks);
                if (item.chunk != null)
                    recycleChunkPixels(item.chunk.pixels);
            }

            void WriteReadyFrames()
            {
                while (slicer.TryTakeFrame(out List<int> blockRuns, out byte[] blockData, out int offset))
                {
                    // Copy the frame and its pixels out before it packs, because the slicers' data moves at the next chunk.
                    PackingFrame frame = freeFrames.Count > 0 ? freeFrames.Pop() : new PackingFrame(pass != null ? pass.scratchBytes : 0);
                    streamWriter.PrepareFrame(blockRuns, blockData, offset, frame.frame);

                    if (pixelSlicer != null)
                    {
                        // A frame's pixels are ready whenever its blocks are, because both slicers get the same frames and chunks.
                        if (!pixelSlicer.TryTakeFrame(out List<int> _, out byte[] pixelData, out int pixelOffset))
                            throw new InvalidOperationException($"A frame of {sourceName} got its compressed blocks back, but not its pixels.");

                        int pixelBytes = frame.frame.storedBlockCount * FrameVideoBlockPacker.BlockPixelBytes;
                        if (frame.pixels.Length < pixelBytes)
                            frame.pixels = new byte[pixelBytes];

                        Buffer.BlockCopy(pixelData, pixelOffset, frame.pixels, 0, pixelBytes);
                    }

                    recycleRuns(blockRuns);
                    packing.Add(frame);
                }
            }

            /// <summary>Runs the lossy pass over a frame's blocks, when there is one, then packs it with LZ4. Runs on any thread, and touches only the frame.</summary>
            unsafe void PackFrame(PackingFrame frame)
            {
                frame.changedBlocks = 0;
                if (pass != null)
                {
                    long start = Stopwatch.GetTimestamp();
                    FrameVideoPendingFrame pending = frame.frame;

                    fixed (byte* frameBytes = pending.unpacked)
                    fixed (byte* pixels = frame.pixels)
                    fixed (byte* scratch = frame.scratch)
                    {
                        frame.changedBlocks = pass.Apply(frameBytes + pending.storedBlocksStart, pixels, pending.storedBlockCount, scratch);
                    }

                    Interlocked.Add(ref passTicks, Stopwatch.GetTimestamp() - start);
                }

                streamWriter.PackFrame(frame.frame);
            }

            /// <summary>Writes a packed frame into the stream, in frame order, and keeps its buffers for a later frame.</summary>
            void CommitFrame(PackingFrame frame)
            {
                int heldBefore = streamWriter.heldFramesWritten;
                streamWriter.CommitFrame(frame.frame);

                if (pass != null && frame.frame.storedBlockCount > 0)
                    passFrames++;

                bool isHeld = streamWriter.heldFramesWritten > heldBefore;
                if (!isHeld)
                {
                    passChangedBlocks += frame.changedBlocks;
                    passStoredBlocks += frame.frame.storedBlockCount;
                }

                freeFrames.Push(frame);
            }
        }
    }
}
