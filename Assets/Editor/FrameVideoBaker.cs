using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Brian.FrameVideo
{
    /// <summary>How a <see cref="FrameVideoBaker.Bake"/> ended.</summary>
    public enum FrameVideoBakeResult
    {
        /// <summary>The stream file holds the new frames, and the asset its new bake result.</summary>
        Baked,

        /// <summary>The user canceled the bake. The old stream file and bake result stay.</summary>
        Canceled,

        /// <summary>The bake failed, and the console says why. The old stream file and bake result stay.</summary>
        Failed,
    }

    /// <summary>
    /// Bakes a frame video from its source video file, which ffmpeg decodes, into a stream file: Library/FrameVideos for a frame video asset file,
    /// or the import results of a video file that <see cref="FrameVideoImporter"/> imports.
    /// </summary>
    public static class FrameVideoBaker
    {
        const string ProgressTitle = "Baking frame video";
        const int Bc1BlockSize = 8;
        const int Bc7BlockSize = 16;

        /// <summary>Changes whenever the bake writes different bytes from the same source and settings, so older bakes show as stale.</summary>
        const int BakeVersion = 3;

        /// <summary>The width and height of a chunk in blocks: 2048x2048 pixels, 262,144 blocks.</summary>
        const int ChunkBlocks = 512;

        /// <summary>The chunk buffers that exist at most: the one being packed, and two that wait for the main thread to compress them.</summary>
        const int MaxChunkBuffers = 3;

        /// <summary>The buffers of compressed blocks: the one being filled, and two that wait for the writer to cut them into frames.</summary>
        const int CompressedChunkBuffers = 3;

        /// <summary>
        /// Packing pads and scans a frame's block rows on a third of the cores, at least 2. ffmpeg and Unity's compressor run at the same time,
        /// and packing on more cores slows them down: on 20 cores, 6 threads baked fastest.
        /// </summary>
        static readonly ParallelOptions PackingOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 3) };

        const int MaxCachedSourceHashes = 32;

        /// <summary>Source hashes by <see cref="SourceSignature"/>, so hashing the same unchanged files again reads nothing.</summary>
        static readonly Dictionary<string, string> SourceHashBySignature = new Dictionary<string, string>();

        /// <summary>
        /// Fills <paramref name="buffer"/> with the next frame's RGBA32 pixels, bottom row first, and returns the bytes read:
        /// the whole buffer, 0 once there are no more frames, or -1 when <paramref name="isCanceled"/> returned true.
        /// Throws <see cref="InvalidDataException"/> or <see cref="IOException"/> when the frames can't be read.
        /// </summary>
        internal delegate int FrameReader(byte[] buffer, Func<bool> isCanceled);

        /// <summary>
        /// Bakes <paramref name="video"/> from the video file its <see cref="FrameVideo.sourceGuid"/> names,
        /// replaces its stream file in Library/FrameVideos, and saves the asset.
        /// Shows a progress bar the user can cancel, and logs why a bake failed.
        /// </summary>
        /// <param name="video">The frame video to bake.</param>
        /// <param name="offersFfmpegInstall">
        /// True to ask the user to install ffmpeg when none is found.
        /// Pass false for a bake the user didn't ask for, such as one a source change starts.
        /// </param>
        public static FrameVideoBakeResult Bake(FrameVideo video, bool offersFfmpegInstall = true)
        {
            // A video file's own frame video bakes in its import, so baking it again means importing the file again.
            string assetPath = AssetDatabase.GetAssetPath(video);
            if (FrameVideoImporter.IsImportedBy(assetPath))
            {
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);

                FrameVideo imported = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
                if (imported != null && imported.isBaked)
                    return FrameVideoBakeResult.Baked;

                return FrameVideoBakeResult.Failed;
            }

            if (video.assetStreamId == null)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: it isn't saved as an asset.", video);
                return FrameVideoBakeResult.Failed;
            }

            string sourcePath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);

            if (AssetDatabase.IsValidFolder(sourcePath))
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: it bakes from video files now, and its source is the image folder {sourcePath}. "
                               + "Click Encode Images to Video in its inspector.", video);
                return FrameVideoBakeResult.Failed;
            }

            if (!FrameVideoSources.IsVideoFile(sourcePath))
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: its source video file is missing.", video);
                return FrameVideoBakeResult.Failed;
            }

            string ffmpegPath;
            string ffprobePath;
            bool hasFfmpeg;

            if (offersFfmpegInstall)
                hasFfmpeg = FrameVideoFfmpeg.FindOrOfferInstall(out ffmpegPath, out ffprobePath);
            else
                hasFfmpeg = FrameVideoFfmpeg.TryFind(out ffmpegPath, out ffprobePath, out FrameVideoFfmpeg.Location _);

            if (!hasFfmpeg)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake its video: ffmpeg wasn't found. Install it, or set its path in Preferences > Frame Video.", video);
                return FrameVideoBakeResult.Failed;
            }

            FrameVideoStreams.SyncStreamId(video);
            string streamPath = video.streamPath;
            Directory.CreateDirectory(Path.GetDirectoryName(streamPath));

            FrameVideoBakeResult result = BakeVideoFile(video, ffmpegPath, ffprobePath, FrameVideoSources.PhysicalPath(sourcePath), streamPath);
            if (result != FrameVideoBakeResult.Baked)
                return result;

            EditorUtility.SetDirty(video);
            AssetDatabase.SaveAssetIfDirty(video);

            // An edit-mode surface shows the new frames on its next update.
            EditorApplication.QueuePlayerLoopUpdate();
            return FrameVideoBakeResult.Baked;
        }

        /// <summary>
        /// Returns the full paths of the files a frame video bakes from the source at <paramref name="sourcePath"/>: the one video file.
        /// Returns null when the source isn't a video file.
        /// </summary>
        public static List<string> ListSourceFiles(string sourcePath)
        {
            if (!FrameVideoSources.IsVideoFile(sourcePath))
                return null;

            return new List<string> { FrameVideoSources.PhysicalPath(sourcePath) };
        }

        /// <summary>
        /// Bakes the video file at <paramref name="videoPath"/> into a stream file at <paramref name="streamPath"/>,
        /// with <paramref name="video"/>'s bake settings, and writes the bake result into <paramref name="video"/>.
        /// ffprobe reads the video's size, frame rate and alpha. ffmpeg decodes it at the frame rate and size the settings ask for.
        /// A <see cref="FrameVideo.frameRate"/> of 0 keeps the video's own frame rate.
        /// Writes temp files first and replaces the stream only when every frame is baked.
        /// Doesn't save the asset, and logs why a bake failed.
        /// </summary>
        /// <param name="video">The frame video whose settings the bake follows, and which receives the bake result.</param>
        /// <param name="ffmpegPath">The ffmpeg executable.</param>
        /// <param name="ffprobePath">The ffprobe executable.</param>
        /// <param name="videoPath">The video file to bake.</param>
        /// <param name="streamPath">The stream file to write.</param>
        /// <param name="decodesInBackground">True to decode on a background thread while compressing. False is for comparing the two in tests.</param>
        public static FrameVideoBakeResult BakeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, string streamPath, bool decodesInBackground = true)
        {
            string videoName = Path.GetFileName(videoPath);

            FrameVideoBakeResult BakeIntoLibrary(FrameSettings settings, FrameReader readFrame, int expectedFrameCount)
            {
                // The signature is read before the hash, so a source written during the bake counts as changed afterwards.
                string[] sourceFiles = { videoPath };
                string sourceSignature = SourceSignature(sourceFiles);
                string sourceHash = ComputeSourceHash(sourceFiles, progress => EditorUtility.DisplayCancelableProgressBar(ProgressTitle, $"Hashing {videoName}", progress));
                if (sourceHash == null)
                    return FrameVideoBakeResult.Canceled;

                return BakeFrames(video, settings, readFrame, sourceHash, sourceSignature, streamPath, videoName, expectedFrameCount);
            }

            return DecodeVideoFile(video, ffmpegPath, ffprobePath, videoPath, decodesInBackground, BakeIntoLibrary);
        }

        /// <summary>
        /// Bakes the video file at <paramref name="videoPath"/> into a new stream file at <paramref name="outputPath"/>,
        /// with <paramref name="video"/>'s bake settings, and writes the bake result into <paramref name="video"/>.
        /// Writes the file in place, with no temp file or replace, and deletes it when the bake doesn't finish, so no partial stream stays.
        /// Logs why a bake failed.
        /// </summary>
        /// <param name="video">The frame video that holds the bake settings and receives the bake result.</param>
        /// <param name="ffmpegPath">The ffmpeg executable.</param>
        /// <param name="ffprobePath">The ffprobe executable.</param>
        /// <param name="videoPath">The video file to bake.</param>
        /// <param name="outputPath">The new stream file to write.</param>
        internal static FrameVideoBakeResult BakeVideoFileInPlace(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, string outputPath)
        {
            string videoName = Path.GetFileName(videoPath);

            FrameVideoBakeResult WriteOutput(FrameSettings settings, FrameReader readFrame, int expectedFrameCount)
            {
                FrameVideoBakeResult written = WriteFrames(video, settings, readFrame, outputPath, videoName, expectedFrameCount, out FrameVideoStreamHeader header);
                if (written == FrameVideoBakeResult.Baked)
                    ApplyResult(video, header);

                return written;
            }

            FrameVideoBakeResult result = DecodeVideoFile(video, ffmpegPath, ffprobePath, videoPath, true, WriteOutput);
            if (result != FrameVideoBakeResult.Baked)
                FrameVideoFileRetry.DeleteLeftover(outputPath);

            return result;
        }

        /// <summary>Bakes the frames <paramref name="readFrame"/> gives, which <see cref="DecodeVideoFile"/> hands it, and returns how the bake ended.</summary>
        delegate FrameVideoBakeResult DecodedFramesBake(FrameSettings settings, FrameReader readFrame, int expectedFrameCount);

        /// <summary>
        /// Reads the video file at <paramref name="videoPath"/> with ffprobe, starts ffmpeg decoding it at the frame rate and size
        /// <paramref name="video"/>'s settings ask for, and hands the frames to <paramref name="bake"/>.
        /// Logs why the decode failed.
        /// </summary>
        static FrameVideoBakeResult DecodeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, bool decodesInBackground, DecodedFramesBake bake)
        {
            string videoName = Path.GetFileName(videoPath);

            try
            {
                FfmpegArguments.CommandLineRules rules = FfmpegArguments.HostRules;

                EditorUtility.DisplayProgressBar(ProgressTitle, $"Reading {videoName}", 0);
                FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoPath, rules)));

                FrameVideoSize.Fit(probe.width, probe.height, video.maxSize, out int contentWidth, out int contentHeight);

                bool hasAlpha = probe.hasAlpha;
                if (video.format != FrameVideoFormat.Auto)
                    hasAlpha = video.format == FrameVideoFormat.BC7;

                // The source's own rate passes to ffmpeg as the fraction ffprobe printed, so a rate such as 30000/1001 stays exact.
                string frameRate = probe.frameRate;
                float framesPerSecond = probe.framesPerSecond;
                if (video.frameRate > 0)
                {
                    frameRate = FfmpegArguments.FormatFrameRate(video.frameRate);
                    framesPerSecond = video.frameRate;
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

                        // A failed decode ends the output early, so the exit code decides before the last frame counts as the end.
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
                        hasAlpha = hasAlpha,
                        blackThreshold = video.blackThreshold,
                        isSourceOpaque = !probe.hasAlpha,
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

        /// <summary>What the frames a bake reads look like, and how the bake treats them.</summary>
        internal struct FrameSettings
        {
            /// <summary>The width of each frame <see cref="FrameReader"/> gives, in pixels.</summary>
            public int contentWidth;

            /// <summary>The height of each frame <see cref="FrameReader"/> gives, in pixels.</summary>
            public int contentHeight;

            /// <summary>The frames per second the frames play at.</summary>
            public float framesPerSecond;

            /// <summary>True to bake BC7 frames that keep alpha, false for opaque BC1 frames.</summary>
            public bool hasAlpha;

            /// <summary>The brightest channel value an opaque frame's empty blocks may hold.</summary>
            public int blackThreshold;

            /// <summary>
            /// True when every frame <see cref="FrameReader"/> gives already has alpha 255, as ffmpeg's frames of a source without alpha do.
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
        /// Bakes every frame <paramref name="readFrame"/> gives into a stream file at <paramref name="streamPath"/>,
        /// and writes the bake result, with <paramref name="sourceHash"/>, into <paramref name="video"/>.
        /// Writes temp files first and replaces the stream only when every frame is baked, then records which bake the stream holds.
        /// Shows a progress bar the user can cancel. Doesn't save the asset. Logs how long each step took, or why the bake failed.
        /// </summary>
        /// <param name="video">The frame video that receives the bake result.</param>
        /// <param name="settings">The frames' size, rate and format, and how to compress them.</param>
        /// <param name="readFrame">Gives the frames in order. With <see cref="FrameSettings.decodesInBackground"/>, it runs on a background thread.</param>
        /// <param name="sourceHash">The hash of the source the frames come from, for <see cref="CombineBakeHash"/>.</param>
        /// <param name="sourceSignature">The source files' <see cref="SourceSignature"/> when they were hashed, or empty when unknown.</param>
        /// <param name="streamPath">The stream file to write.</param>
        /// <param name="sourceName">The source's name, for the progress bar.</param>
        /// <param name="expectedFrameCount">About how many frames there are, for the progress bar, or 0 when unknown.</param>
        internal static FrameVideoBakeResult BakeFrames(FrameVideo video, FrameSettings settings, FrameReader readFrame, string sourceHash, string sourceSignature, string streamPath, string sourceName, int expectedFrameCount)
        {
            string tempPath = streamPath + "~";

            try
            {
                FrameVideoBakeResult result = WriteFrames(video, settings, readFrame, tempPath, sourceName, expectedFrameCount, out FrameVideoStreamHeader header);
                if (result != FrameVideoBakeResult.Baked)
                    return result;

                // The old record goes before the stream changes, and comes back with the old stream when the replace fails.
                string oldBakeHash = FrameVideoStreams.ReadBakeRecord(streamPath, out string oldSourceSignature);
                FrameVideoStreams.DeleteBakeRecord(streamPath);

                try
                {
                    ReplaceStream(tempPath, streamPath);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    if (oldBakeHash != null)
                        FrameVideoStreams.WriteBakeRecord(streamPath, oldBakeHash, oldSourceSignature);

                    throw;
                }

                video.streamRevision++;
                ApplyResult(video, header);
                video.bakeHash = CombineBakeHash(video, sourceHash);
                FrameVideoStreams.WriteBakeRecord(streamPath, video.bakeHash, sourceSignature);
                return FrameVideoBakeResult.Baked;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Debug.LogError($"Frame video '{video.name}' failed to bake {sourceName}: {exception.Message}", video);
                return FrameVideoBakeResult.Failed;
            }
            finally
            {
                FrameVideoFileRetry.DeleteLeftover(tempPath);
            }
        }

        /// <summary>
        /// Writes every frame <paramref name="readFrame"/> gives into a new stream file at <paramref name="outputPath"/>, and hands back its header.
        /// Leaves <paramref name="video"/> as it is, and leaves a partial file at <paramref name="outputPath"/> when the bake doesn't finish.
        /// Shows a progress bar the user can cancel. Logs how long each step took, or why the bake failed.
        /// </summary>
        /// <param name="video">The frame video being baked, named in the log.</param>
        /// <param name="settings">The frames' size, rate and format, and how to compress them.</param>
        /// <param name="readFrame">Gives the frames in order. With <see cref="FrameSettings.decodesInBackground"/>, it runs on a background thread.</param>
        /// <param name="outputPath">The stream file to write.</param>
        /// <param name="sourceName">The source's name, for the progress bar.</param>
        /// <param name="expectedFrameCount">About how many frames there are, for the progress bar, or 0 when unknown.</param>
        /// <param name="header">The written stream's header, with its frame count, once the bake finished.</param>
        static FrameVideoBakeResult WriteFrames(FrameVideo video, FrameSettings settings, FrameReader readFrame, string outputPath, string sourceName, int expectedFrameCount, out FrameVideoStreamHeader header)
        {
            // The frame table is written beside the frames, then appended. It goes to the project's Temp folder, so an output in Unity's
            // import results gets no file of its own beside it.
            string frameDataPath = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch compressTime = new Stopwatch();

            TextureFormat textureFormat = TextureFormat.DXT1;
            int blockSize = Bc1BlockSize;
            if (settings.hasAlpha)
            {
                textureFormat = TextureFormat.BC7;
                blockSize = Bc7BlockSize;
            }

            header = new FrameVideoStreamHeader
            {
                width = FrameVideoPadding.PadToBlock(settings.contentWidth),
                height = FrameVideoPadding.PadToBlock(settings.contentHeight),
                contentWidth = settings.contentWidth,
                contentHeight = settings.contentHeight,
                framesPerSecond = settings.framesPerSecond,
                textureFormat = (int)textureFormat,
                blockSize = blockSize,
                emptyBlock = FrameVideoBlockMap.EmptyBlock(settings.hasAlpha),
            };

            try
            {
                using (FrameProducer producer = new FrameProducer(settings, header, readFrame))
                {
                    using (FrameVideoChunkCompressor compressor = new FrameVideoChunkCompressor(textureFormat, blockSize))
                    {
                        using (FileStream file = CreateTempFile(outputPath, FileAccess.Write))
                        {
                            using (FileStream frameData = CreateTempFile(frameDataPath, FileAccess.ReadWrite))
                            {
                                FrameVideoStreamWriter streamWriter = new FrameVideoStreamWriter(file, frameData, header);

                                using (FrameWriter writer = new FrameWriter(streamWriter, blockSize, ChunkBlocks * ChunkBlocks * blockSize, producer.RecycleRuns, sourceName))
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
                                                compressor.Compress(item.chunk, blocks);
                                                compressTime.Stop();

                                                producer.RecycleBuffer(item.chunk.pixels);
                                                writer.AddChunk(blocks, item.chunk.blockCount);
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

                                    writer.Finish();

                                    string packThread = "";
                                    string writeThread = "";
                                    if (settings.decodesInBackground)
                                    {
                                        packThread = " on a background thread";
                                        writeThread = " on another background thread";
                                    }

                                    int frameCount = streamWriter.framesWritten;
                                    double seconds = total.Elapsed.TotalSeconds;
                                    Debug.Log($"Frame video '{video.name}' baked {frameCount} frames of {sourceName} in {seconds:0.0} s, {seconds * 1000 / frameCount:0.0} ms per frame. "
                                              + $"Steps: read {producer.readTime.Elapsed.TotalSeconds:0.0} s and pack {producer.packTime.Elapsed.TotalSeconds:0.0} s{packThread}, "
                                              + $"which also waited {producer.bufferWaitTime.Elapsed.TotalSeconds:0.0} s for chunk buffers; "
                                              + $"compress {compressTime.Elapsed.TotalSeconds:0.0} s on the main thread; write {writer.writeTime.Elapsed.TotalSeconds:0.0} s{writeThread}.", video);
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

        /// <summary>Returns true to cancel a bake at its next frame, as the progress bar's Cancel button does. Tests replace it.</summary>
        internal static Func<bool> CancelsForTests = () => false;

        /// <summary>
        /// Returns the hash of the source files' contents, in the given order. Pass it to <see cref="CombineBakeHash"/>.
        /// Reads every file, unless the same files, with the same sizes and last write times, were hashed or baked before.
        /// </summary>
        public static string ComputeSourceHash(IReadOnlyList<string> sourceFiles)
        {
            return ComputeSourceHash(sourceFiles, _ => false);
        }

        /// <summary>
        /// Returns the hash of the source files, as <see cref="ComputeSourceHash(IReadOnlyList{string})"/> does,
        /// or null when <paramref name="isCanceled"/> returns true.
        /// While it reads, it calls <paramref name="isCanceled"/> with the fraction of the bytes read so far, from 0 to 1.
        /// </summary>
        public static string ComputeSourceHash(IReadOnlyList<string> sourceFiles, Func<float, bool> isCanceled)
        {
            string signature = SourceSignature(sourceFiles);
            if (SourceHashBySignature.TryGetValue(signature, out string cachedHash))
                return cachedHash;

            long totalBytes = 0;

            for (int i = 0; i < sourceFiles.Count; i++)
            {
                totalBytes += new FileInfo(sourceFiles[i]).Length;
            }

            long readBytes = 0;

            bool IsCanceledAfter(int count)
            {
                readBytes += count;
                return isCanceled((float)readBytes / Math.Max(1, totalBytes));
            }

            BakeHasher hasher = new BakeHasher();

            for (int i = 0; i < sourceFiles.Count; i++)
            {
                using (FileStream file = new FileStream(sourceFiles[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    // Only the contents count, so renaming or moving the source leaves its bake current.
                    hasher.Append($"file of {file.Length} bytes");

                    if (!hasher.Append(file, IsCanceledAfter))
                        return null;
                }
            }

            string hash = hasher.Finish();
            CacheSourceHash(signature, hash);
            return hash;
        }

        /// <summary>
        /// Returns the <see cref="FrameVideo.bakeHash"/> a bake of <paramref name="video"/> records now:
        /// the source hash plus the settings that change the stream file. A stored hash that differs means the bake is stale.
        /// </summary>
        public static string CombineBakeHash(FrameVideo video, string sourceHash)
        {
            BakeHasher hasher = new BakeHasher();
            hasher.Append($"stream format {FrameVideoStreamFormat.Version}");
            hasher.Append($"bake {BakeVersion}");
            hasher.Append($"max size {video.maxSize}");
            hasher.Append($"frame rate {video.frameRate.ToString("R", CultureInfo.InvariantCulture)}");
            hasher.Append($"format {video.format}");
            hasher.Append($"black threshold {video.blackThreshold}");
            hasher.Append($"source {sourceHash}");
            return hasher.Finish();
        }

        /// <summary>
        /// Returns a key that changes whenever a source file is added, removed, renamed, resized or written:
        /// each file's path, size and last write time.
        /// </summary>
        internal static string SourceSignature(IReadOnlyList<string> sourceFiles)
        {
            StringBuilder signature = new StringBuilder();

            for (int i = 0; i < sourceFiles.Count; i++)
            {
                FileInfo file = new FileInfo(sourceFiles[i]);
                signature.Append(sourceFiles[i]).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
            }

            return signature.ToString();
        }

        static void CacheSourceHash(string signature, string hash)
        {
            if (SourceHashBySignature.Count >= MaxCachedSourceHashes)
                SourceHashBySignature.Clear();

            SourceHashBySignature[signature] = hash;
        }

        static string FrameProgressInfo(string sourceName, int frame, int expectedFrameCount)
        {
            if (expectedFrameCount <= 0)
                return $"{sourceName}: frame {frame + 1}";

            return $"{sourceName}: frame {frame + 1} of about {expectedFrameCount}";
        }

        static float FrameProgress(int frame, int expectedFrameCount)
        {
            // ffprobe's duration only estimates the frame count, so the bar stops short of full until the frames end.
            if (expectedFrameCount <= 0)
                return 0;

            return Mathf.Min(0.99f, (float)frame / expectedFrameCount);
        }

        /// <summary>
        /// Copies the picture rows of one block row, RGBA32 bytes with the bottom row first, into the padded frame at the same place,
        /// and fills that block row's padding on the right and top by repeating the picture's edge pixels.
        /// Calls for different block rows touch different rows, so they may run at the same time.
        /// </summary>
        /// <param name="forcesOpaque">True to set every pixel's alpha to 255, for an opaque bake of frames that may hold other alpha.</param>
        static void PadBlockRow(byte[] pixels, int contentWidth, int contentHeight, int width, bool forcesOpaque, byte[] padded, int blockRow)
        {
            // Repeated edges keep bilinear sampling at the crop from blending in black or transparent pixels.
            // The padding is under 4 pixels, so each padding pixel repeats a picture pixel of the same 4x4 block.
            // A block's stored-or-empty decision on the padded frame is therefore the same as on the picture alone.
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

                int edgePixel = target + contentRowBytes - 4;
                for (int column = contentRowBytes; column < rowBytes; column += 4)
                {
                    Buffer.BlockCopy(padded, edgePixel, padded, target + column, 4);
                }

                // An opaque bake keeps every pixel opaque, so BC1 never encodes punch-through alpha.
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
        /// Writes the bake result into <paramref name="video"/>: the frame size, frame count, frame rate, texture format and bake hash.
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

        static void ReplaceStream(string tempPath, string streamPath)
        {
            // Replacing works while a reader has the stream open, because readers open it with FileShare.Delete.
            // An antivirus scan of the old stream can still lock it for a moment after a bake wrote it.
            // A replace can fail after it removed the old stream and before it moved the new one in, so the old stream moves to a backup first,
            // which comes back when the replace fails.
            string backupPath = streamPath + ".old~";
            FrameVideoFileRetry.DeleteLeftover(backupPath);

            try
            {
                FrameVideoFileRetry.WhileLocked(() =>
                {
                    if (File.Exists(streamPath))
                        File.Replace(tempPath, streamPath, backupPath);
                    else
                        File.Move(tempPath, streamPath);
                });
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                bool hasLostStream = !File.Exists(streamPath) && File.Exists(backupPath);
                if (hasLostStream)
                    File.Move(backupPath, streamPath);

                throw;
            }

            FrameVideoFileRetry.DeleteLeftover(backupPath);
        }

        /// <summary>
        /// Reads frames, pads each to whole blocks, finds its stored blocks, and packs them into chunks, one frame per <see cref="Step"/>.
        /// It runs on a background thread once started, or one step at a time from <see cref="TakeNext"/>.
        /// It touches no Unity object, so it is safe off the main thread.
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

            /// <summary>One result of the producer, in the order it happened.</summary>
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
                forcesOpaque = !settings.hasAlpha && !settings.isSourceOpaque;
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

                    // The main thread reads the step times once it takes End, so they stop first.
                    packTime.Stop();
                    items.Add(new Item { kind = ItemKind.End });
                    return false;
                }

                // Each block row is padded and scanned while its pixels are still in the core's cache.
                Parallel.For(0, header.height / FrameVideoBlockMap.BlockPixels, PackingOptions, blockRow =>
                {
                    PadBlockRow(contentPixels, header.contentWidth, header.contentHeight, header.width, forcesOpaque, paddedPixels, blockRow);
                    FrameVideoBlockMap.FindStoredBlocks(paddedPixels, header.width, header.height, settings.hasAlpha, settings.blackThreshold, storedBlocks, blockRow, 1);
                });

                FrameVideoPackedFrame packed = packer.AddFrame(paddedPixels, header.width, header.height, storedBlocks, AddChunk);

                // The writer keeps a frame until the chunk its last blocks went into fills, so it gets the frame's runs,
                // which are few for a mostly empty frame, and gives them back once the frame is written.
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
            /// Returns a free chunk buffer. Makes a new one while fewer than <see cref="MaxChunkBuffers"/> exist,
            /// then waits for the main thread to give one back, which holds a background producer to a few chunks ahead.
            /// </summary>
            byte[] TakeBuffer()
            {
                if (freeBuffers.TryTake(out byte[] buffer))
                    return buffer;

                // Without a background thread, the main thread compresses a frame's chunks only after the frame is packed,
                // so a frame bigger than every buffer together would wait for itself. It gets new buffers instead.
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
            }

            /// <summary>Time spent cutting chunks into frames and writing them.</summary>
            public readonly Stopwatch writeTime = new Stopwatch();

            readonly FrameVideoStreamWriter streamWriter;
            readonly FrameVideoBlockSlicer slicer;
            readonly Action<List<int>> recycleRuns;
            readonly string sourceName;
            readonly BlockingCollection<Item> items = new BlockingCollection<Item>();
            readonly BlockingCollection<byte[]> freeBlockBuffers = new BlockingCollection<byte[]>();
            Thread thread;
            volatile Exception failure;
            volatile bool isStopping;

            /// <param name="streamWriter">The stream the frames go to.</param>
            /// <param name="blockSize">The size of one compressed block: 8 for BC1, 16 for BC7.</param>
            /// <param name="chunkBlockBytes">The size of one chunk's compressed blocks, for <see cref="TakeBlockBuffer"/>.</param>
            /// <param name="recycleRuns">Receives each frame's block runs once the frame is written.</param>
            /// <param name="sourceName">The source's name, for errors.</param>
            public FrameWriter(FrameVideoStreamWriter streamWriter, int blockSize, int chunkBlockBytes, Action<List<int>> recycleRuns, string sourceName)
            {
                this.streamWriter = streamWriter;
                this.recycleRuns = recycleRuns;
                this.sourceName = sourceName;
                slicer = new FrameVideoBlockSlicer(blockSize);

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
                        // After a failure or a stop, chunk buffers still go back, so the main thread never waits for one forever.
                        bool isSkipped = failure != null || isStopping;
                        if (isSkipped)
                        {
                            if (item.kind == ItemKind.Chunk)
                                freeBlockBuffers.Add(item.blocks);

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

            /// <summary>Adds the next chunk's compressed blocks, in a buffer from <see cref="TakeBlockBuffer"/>, which goes back once cut.</summary>
            public void AddChunk(byte[] blocks, int blockCount)
            {
                Add(new Item { kind = ItemKind.Chunk, blocks = blocks, blockCount = blockCount });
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
                if (thread == null)
                    return;

                isStopping = true;
                items.CompleteAdding();
                thread.Join();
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
                            break;

                        case ItemKind.Chunk:
                            try
                            {
                                slicer.AddCompressedChunk(item.blocks, 0, item.blockCount);
                            }
                            finally
                            {
                                freeBlockBuffers.Add(item.blocks);
                            }

                            break;

                        case ItemKind.End:
                            WriteReadyFrames();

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

            void WriteReadyFrames()
            {
                while (slicer.TryTakeFrame(out List<int> blockRuns, out byte[] blockData, out int offset))
                {
                    streamWriter.WriteFrame(blockRuns, blockData, offset);
                    recycleRuns(blockRuns);
                }
            }
        }

        /// <summary>
        /// Hashes bake inputs with Unity's native 128-bit hash, which reads gigabytes per second, where managed SHA-256 reads about 11 MB per second
        /// in the editor. The hash only detects changes, so it needs no cryptographic strength.
        /// </summary>
        sealed class BakeHasher
        {
            Hash128 hash;

            public void Append(string text)
            {
                Append(Encoding.UTF8.GetBytes(text + "\n"));
            }

            public void Append(byte[] bytes)
            {
                hash.Append(bytes, 0, bytes.Length);
            }

            /// <summary>
            /// Adds the rest of <paramref name="stream"/>, read in pieces, as <see cref="Append(byte[])"/> would add all of it at once.
            /// Calls <paramref name="isCanceledAfter"/> with each piece's byte count, and returns false, with the stream part read,
            /// once it returns true.
            /// </summary>
            public bool Append(Stream stream, Func<int, bool> isCanceledAfter)
            {
                byte[] buffer = new byte[1024 * 1024];
                int count;

                while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hash.Append(buffer, 0, count);

                    if (isCanceledAfter(count))
                        return false;
                }

                return true;
            }

            public string Finish()
            {
                return hash.ToString();
            }
        }
    }
}
