using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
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
    /// Bakes a frame video from its source video file, which ffmpeg decodes, into its stream file in Library/FrameVideos.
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

        /// <summary>The chunks the compressor may work on at once, while the producer packs the next.</summary>
        const int MaxChunksInFlight = 2;

        /// <summary>The chunk buffers that exist at most: the ones in flight, the one being packed, and one spare.</summary>
        const int MaxChunkBuffers = MaxChunksInFlight + 2;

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

            // A bake the user asked for offers bc7enc_rdo's install. Without it, the bake uses Unity's compressor.
            string bc7encPath;
            if (offersFfmpegInstall)
                bc7encPath = FrameVideoBc7enc.FindOrOfferInstall();
            else
                bc7encPath = FrameVideoBc7enc.TryFind();

            FrameVideoStreams.SyncStreamId(video);
            string streamPath = video.streamPath;
            Directory.CreateDirectory(Path.GetDirectoryName(streamPath));

            FrameVideoBakeResult result = BakeVideoFile(video, ffmpegPath, ffprobePath, FrameVideoSources.PhysicalPath(sourcePath), streamPath, bc7encPath);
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
        /// <param name="bc7encPath">The bc7enc_rdo executable that compresses the frames, or null to use Unity's compressor.</param>
        /// <param name="decodesInBackground">True to decode on a background thread while compressing. False is for comparing the two in tests.</param>
        public static FrameVideoBakeResult BakeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, string streamPath, string bc7encPath = null, bool decodesInBackground = true)
        {
            string videoName = Path.GetFileName(videoPath);

            try
            {
                FfmpegArguments.CommandLineRules rules = FfmpegArguments.HostRules;

                EditorUtility.DisplayProgressBar(ProgressTitle, $"Reading {videoName}", 0);
                FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoPath, rules)));

                string sourceHash = ComputeSourceHash(new[] { videoPath }, progress => EditorUtility.DisplayCancelableProgressBar(ProgressTitle, $"Hashing {videoName}", progress));
                if (sourceHash == null)
                    return FrameVideoBakeResult.Canceled;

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
                string decodeArguments = FfmpegArguments.Decode(videoPath, frameRate, contentWidth, contentHeight, probe.decoder, rules);

                FrameVideoBakeResult BakeWith(string compressorPath)
                {
                    using (FfmpegProcess ffmpeg = new FfmpegProcess(ffmpegPath, decodeArguments))
                    {
                        int ReadFrame(byte[] buffer, Func<bool> isCanceled)
                        {
                            int read = ffmpeg.ReadFully(buffer, isCanceled);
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
                            bc7encPath = compressorPath,
                            decodesInBackground = decodesInBackground,
                        };

                        return BakeFrames(video, settings, ReadFrame, sourceHash, streamPath, videoName, expectedFrameCount);
                    }
                }

                try
                {
                    return BakeWith(bc7encPath);
                }
                catch (Bc7encFailedException exception)
                {
                    FrameVideoBc7enc.ReportFailure(bc7encPath);
                    Debug.LogWarning($"Frame video '{video.name}': bc7enc_rdo failed, so the bake starts again with Unity's compressor, "
                                     + $"as every bake does until the editor restarts or its path changes in Preferences > Frame Video. {exception.Message}", video);
                    return BakeWith(null);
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

            /// <summary>The bc7enc_rdo executable that compresses the chunks, or null to compress them with Unity's compressor.</summary>
            public string bc7encPath;

            /// <summary>
            /// True to read and pack frames on a background thread while the main thread compresses and writes.
            /// False runs every step on the main thread, which writes the same stream, for comparison.
            /// </summary>
            public bool decodesInBackground;
        }

        /// <summary>
        /// Bakes every frame <paramref name="readFrame"/> gives into a stream file at <paramref name="streamPath"/>,
        /// and writes the bake result, with <paramref name="sourceHash"/>, into <paramref name="video"/>.
        /// Writes temp files first and replaces the stream only when every frame is baked.
        /// Shows a progress bar the user can cancel. Doesn't save the asset. Logs how long each step took, or why the bake failed.
        /// </summary>
        /// <param name="video">The frame video that receives the bake result.</param>
        /// <param name="settings">The frames' size, rate and format, and how to compress them.</param>
        /// <param name="readFrame">Gives the frames in order. With <see cref="FrameSettings.decodesInBackground"/>, it runs on a background thread.</param>
        /// <param name="sourceHash">The hash of the source the frames come from, for <see cref="CombineBakeHash"/>.</param>
        /// <param name="streamPath">The stream file to write.</param>
        /// <param name="sourceName">The source's name, for the progress bar.</param>
        /// <param name="expectedFrameCount">About how many frames there are, for the progress bar, or 0 when unknown.</param>
        internal static FrameVideoBakeResult BakeFrames(FrameVideo video, FrameSettings settings, FrameReader readFrame, string sourceHash, string streamPath, string sourceName, int expectedFrameCount)
        {
            string tempPath = streamPath + "~";
            string frameDataPath = streamPath + ".frames~";
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch compressTime = new Stopwatch();
            Stopwatch writeTime = new Stopwatch();

            TextureFormat textureFormat = TextureFormat.DXT1;
            int blockSize = Bc1BlockSize;
            if (settings.hasAlpha)
            {
                textureFormat = TextureFormat.BC7;
                blockSize = Bc7BlockSize;
            }

            FrameVideoStreamHeader header = new FrameVideoStreamHeader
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
                    using (FrameVideoChunkCompressor compressor = FrameVideoChunkCompressor.Create(settings.bc7encPath, textureFormat, blockSize))
                    {
                        using (FileStream file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            using (FileStream frameData = new FileStream(frameDataPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                            {
                                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(file, frameData, header);
                                FrameVideoBlockSlicer slicer = new FrameVideoBlockSlicer(blockSize);

                                bool IsCanceled()
                                {
                                    int frame = producer.framesProduced;
                                    return EditorUtility.DisplayCancelableProgressBar(ProgressTitle, FrameProgressInfo(sourceName, frame, expectedFrameCount), FrameProgress(frame, expectedFrameCount));
                                }

                                void WriteReadyFrames()
                                {
                                    writeTime.Start();
                                    while (slicer.TryTakeFrame(out bool[] storedBlocks, out byte[] blockData, out int offset))
                                    {
                                        writer.WriteFrame(storedBlocks, blockData, offset);
                                    }

                                    writeTime.Stop();
                                }

                                // Returns false when the user canceled while the compressor worked.
                                bool TakeCompressedChunk()
                                {
                                    compressTime.Start();
                                    byte[] blocks = compressor.TakeNext(IsCanceled);
                                    compressTime.Stop();

                                    if (blocks == null)
                                        return false;

                                    slicer.AddCompressedChunk(blocks, 0, blocks.Length / blockSize);
                                    WriteReadyFrames();
                                    return true;
                                }

                                if (settings.decodesInBackground)
                                    producer.StartThread();

                                bool hasEnded = false;
                                while (!hasEnded)
                                {
                                    if (IsCanceled())
                                        return FrameVideoBakeResult.Canceled;

                                    FrameProducer.Item item = producer.TakeNext();
                                    if (item == null)
                                        continue;

                                    switch (item.kind)
                                    {
                                        case FrameProducer.ItemKind.Frame:
                                            slicer.AddFrame(item.storedBlocks, item.blockCount);
                                            WriteReadyFrames();
                                            break;

                                        case FrameProducer.ItemKind.Chunk:
                                            compressTime.Start();
                                            compressor.Submit(item.chunk, producer.RecycleBuffer);
                                            compressTime.Stop();

                                            while (compressor.inFlight > MaxChunksInFlight)
                                            {
                                                if (!TakeCompressedChunk())
                                                    return FrameVideoBakeResult.Canceled;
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

                                while (compressor.inFlight > 0)
                                {
                                    if (!TakeCompressedChunk())
                                        return FrameVideoBakeResult.Canceled;
                                }

                                if (slicer.pendingFrameCount > 0)
                                    throw new InvalidDataException($"{slicer.pendingFrameCount} frames of {sourceName} didn't get all their compressed blocks back.");

                                if (writer.framesWritten == 0)
                                    throw new InvalidDataException($"{sourceName} gave no frames.");

                                writeTime.Start();
                                writer.Finish();
                                writeTime.Stop();

                                string readThread = "";
                                if (settings.decodesInBackground)
                                    readThread = " on a background thread";

                                int frameCount = writer.framesWritten;
                                double seconds = total.Elapsed.TotalSeconds;
                                Debug.Log($"Frame video '{video.name}' baked {frameCount} frames of {sourceName} in {seconds:0.0} s, {seconds * 1000 / frameCount:0.0} ms per frame, with {compressor.name}. "
                                          + $"Steps: read {producer.readTime.Elapsed.TotalSeconds:0.0} s and pack {producer.packTime.Elapsed.TotalSeconds:0.0} s{readThread}, "
                                          + $"compress {compressTime.Elapsed.TotalSeconds:0.0} s, write {writeTime.Elapsed.TotalSeconds:0.0} s.", video);
                            }
                        }
                    }
                }

                ReplaceStream(tempPath, streamPath);
                ApplyResult(video, header, textureFormat, sourceHash);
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

                if (File.Exists(tempPath))
                    File.Delete(tempPath);

                if (File.Exists(frameDataPath))
                    File.Delete(frameDataPath);
            }
        }

        /// <summary>
        /// Returns the hash of the source files' names and contents, in the given order. Pass it to <see cref="CombineBakeHash"/>.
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

            using (BakeHasher hasher = new BakeHasher())
            {
                for (int i = 0; i < sourceFiles.Count; i++)
                {
                    using (FileStream file = new FileStream(sourceFiles[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        hasher.Append($"{Path.GetFileName(sourceFiles[i])} {file.Length}");

                        if (!hasher.Append(file, IsCanceledAfter))
                            return null;
                    }
                }

                string hash = hasher.Finish();
                CacheSourceHash(signature, hash);
                return hash;
            }
        }

        /// <summary>
        /// Returns the <see cref="FrameVideo.bakeHash"/> a bake of <paramref name="video"/> records now:
        /// the source hash plus the settings that change the stream file. A stored hash that differs means the bake is stale.
        /// </summary>
        public static string CombineBakeHash(FrameVideo video, string sourceHash)
        {
            using (BakeHasher hasher = new BakeHasher())
            {
                hasher.Append($"stream format {FrameVideoStreamFormat.Version}");
                hasher.Append($"bake {BakeVersion}");
                hasher.Append($"max size {video.maxSize}");
                hasher.Append($"frame rate {video.frameRate.ToString("R", CultureInfo.InvariantCulture)}");
                hasher.Append($"format {video.format}");
                hasher.Append($"black threshold {video.blackThreshold}");
                hasher.Append($"source {sourceHash}");
                return hasher.Finish();
            }
        }

        /// <summary>
        /// Returns a key that changes whenever a source file is added, removed, renamed, resized or written:
        /// each file's path, size and last write time.
        /// </summary>
        static string SourceSignature(IReadOnlyList<string> sourceFiles)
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
        /// Copies the picture, RGBA32 bytes with the bottom row first, into the bottom-left corner of the padded frame,
        /// and fills the padding on the right and top by repeating the picture's edge pixels.
        /// </summary>
        static void Pad(byte[] pixels, int contentWidth, int contentHeight, int width, int height, bool hasAlpha, byte[] padded)
        {
            // Repeated edges keep bilinear sampling at the crop from blending in black or transparent pixels.
            // The padding is under 4 pixels, so each padding pixel repeats a picture pixel of the same 4x4 block.
            // A block's stored-or-empty decision on the padded frame is therefore the same as on the picture alone.
            for (int y = 0; y < height; y++)
            {
                int sourceRow = Mathf.Min(y, contentHeight - 1) * contentWidth;

                for (int x = 0; x < width; x++)
                {
                    int source = (sourceRow + Mathf.Min(x, contentWidth - 1)) * 4;
                    int target = (y * width + x) * 4;

                    padded[target] = pixels[source];
                    padded[target + 1] = pixels[source + 1];
                    padded[target + 2] = pixels[source + 2];
                    padded[target + 3] = pixels[source + 3];

                    // An opaque video keeps every pixel opaque, so BC1 never encodes punch-through alpha.
                    if (!hasAlpha)
                        padded[target + 3] = 255;
                }
            }
        }

        /// <summary>
        /// Writes the bake result into <paramref name="video"/>: the frame size, frame count, frame rate, texture format and bake hash.
        /// </summary>
        static void ApplyResult(FrameVideo video, FrameVideoStreamHeader header, TextureFormat textureFormat, string sourceHash)
        {
            video.width = header.width;
            video.height = header.height;
            video.contentWidth = header.contentWidth;
            video.contentHeight = header.contentHeight;
            video.frameCount = header.frameCount;
            video.framesPerSecond = header.framesPerSecond;
            video.textureFormat = textureFormat;
            video.bakeHash = CombineBakeHash(video, sourceHash);
        }

        static void ReplaceStream(string tempPath, string streamPath)
        {
            // Replacing works while a reader has the stream open, because readers open it with FileShare.Delete.
            if (File.Exists(streamPath))
                File.Replace(tempPath, streamPath, null);
            else
                File.Move(tempPath, streamPath);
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
                /// <summary>A frame's block flags and its stored block count.</summary>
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
                public bool[] storedBlocks;
                public int blockCount;
                public FrameVideoChunk chunk;
                public Exception exception;
            }

            /// <summary>Time spent waiting for the frame reader.</summary>
            public readonly Stopwatch readTime = new Stopwatch();

            /// <summary>Time spent padding, finding stored blocks and packing.</summary>
            public readonly Stopwatch packTime = new Stopwatch();

            readonly FrameSettings settings;
            readonly FrameVideoStreamHeader header;
            readonly FrameReader readFrame;
            readonly FrameVideoBlockPacker packer;
            readonly byte[] contentPixels;
            readonly byte[] paddedPixels;
            readonly BlockingCollection<Item> items = new BlockingCollection<Item>();
            readonly BlockingCollection<byte[]> freeBuffers = new BlockingCollection<byte[]>();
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

            /// <summary>Gives back a chunk's pixel buffer once its compressor no longer reads it. Safe from any thread.</summary>
            public void RecycleBuffer(byte[] buffer)
            {
                freeBuffers.Add(buffer);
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

                // Each frame gets its own flags, which the slicer keeps until the frame is written.
                bool[] storedBlocks = new bool[header.blockCount];
                Pad(contentPixels, header.contentWidth, header.contentHeight, header.width, header.height, settings.hasAlpha, paddedPixels);
                FrameVideoBlockMap.FindStoredBlocks(paddedPixels, header.width, header.height, settings.hasAlpha, settings.blackThreshold, storedBlocks);
                FrameVideoPackedFrame packed = packer.AddFrame(paddedPixels, header.width, header.height, storedBlocks, AddChunk);
                items.Add(new Item { kind = ItemKind.Frame, storedBlocks = storedBlocks, blockCount = packed.blockCount });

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
            /// then waits for the compressor to give one back, which holds a background producer to a few chunks ahead.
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

                return freeBuffers.Take(cancel.Token);
            }
        }

        sealed class BakeHasher : IDisposable
        {
            readonly SHA256 sha = SHA256.Create();

            public void Append(string text)
            {
                Append(Encoding.UTF8.GetBytes(text + "\n"));
            }

            public void Append(byte[] bytes)
            {
                sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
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
                    sha.TransformBlock(buffer, 0, count, null, 0);

                    if (isCanceledAfter(count))
                        return false;
                }

                return true;
            }

            public string Finish()
            {
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }

            public void Dispose()
            {
                sha.Dispose();
            }
        }
    }
}
