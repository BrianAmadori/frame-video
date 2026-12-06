using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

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
        const int BakeVersion = 2;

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
        public static FrameVideoBakeResult BakeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, string streamPath)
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
                    };

                    return BakeFrames(video, settings, ReadFrame, sourceHash, streamPath, videoName, expectedFrameCount);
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
        }

        /// <summary>
        /// Bakes every frame <paramref name="readFrame"/> gives into a stream file at <paramref name="streamPath"/>,
        /// and writes the bake result, with <paramref name="sourceHash"/>, into <paramref name="video"/>.
        /// Writes temp files first and replaces the stream only when every frame is baked.
        /// Shows a progress bar the user can cancel. Doesn't save the asset, and logs why a bake failed.
        /// </summary>
        /// <param name="video">The frame video that receives the bake result.</param>
        /// <param name="settings">The frames' size, rate and format.</param>
        /// <param name="readFrame">Gives the frames in order.</param>
        /// <param name="sourceHash">The hash of the source the frames come from, for <see cref="CombineBakeHash"/>.</param>
        /// <param name="streamPath">The stream file to write.</param>
        /// <param name="sourceName">The source's name, for the progress bar.</param>
        /// <param name="expectedFrameCount">About how many frames there are, for the progress bar, or 0 when unknown.</param>
        internal static FrameVideoBakeResult BakeFrames(FrameVideo video, FrameSettings settings, FrameReader readFrame, string sourceHash, string streamPath, string sourceName, int expectedFrameCount)
        {
            string tempPath = streamPath + "~";
            string frameDataPath = streamPath + ".frames~";

            try
            {
                FrameEncoder encoder = new FrameEncoder(settings);

                using (FileStream file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using (FileStream frameData = new FileStream(frameDataPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                    {
                        FrameVideoStreamWriter writer = new FrameVideoStreamWriter(file, frameData, encoder.header);
                        byte[] contentPixels = new byte[settings.contentWidth * settings.contentHeight * 4];

                        int frame = 0;
                        bool IsCanceled() => EditorUtility.DisplayCancelableProgressBar(ProgressTitle, FrameProgressInfo(sourceName, frame, expectedFrameCount), FrameProgress(frame, expectedFrameCount));

                        while (true)
                        {
                            frame = writer.framesWritten;
                            if (IsCanceled())
                                return FrameVideoBakeResult.Canceled;

                            // The read also asks about Cancel while the source is slow to give the next frame.
                            int read = readFrame(contentPixels, IsCanceled);
                            if (read < 0)
                                return FrameVideoBakeResult.Canceled;

                            if (read == 0)
                                break;

                            encoder.Encode(contentPixels, writer);
                        }

                        if (writer.framesWritten == 0)
                            throw new InvalidDataException($"{sourceName} gave no frames.");

                        writer.Finish();
                    }
                }

                ReplaceStream(tempPath, streamPath);
                ApplyResult(video, encoder, sourceHash);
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
        static void ApplyResult(FrameVideo video, FrameEncoder encoder, string sourceHash)
        {
            FrameVideoStreamHeader header = encoder.header;

            video.width = header.width;
            video.height = header.height;
            video.contentWidth = header.contentWidth;
            video.contentHeight = header.contentHeight;
            video.frameCount = header.frameCount;
            video.framesPerSecond = header.framesPerSecond;
            video.textureFormat = encoder.textureFormat;
            video.bakeHash = CombineBakeHash(video, sourceHash);
        }

        static byte[] Compress(byte[] rgba32, int width, int height, TextureFormat textureFormat, int expectedSize)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            try
            {
                texture.LoadRawTextureData(rgba32);
                EditorUtility.CompressTexture(texture, textureFormat, TextureCompressionQuality.Normal);

                byte[] compressed = texture.GetRawTextureData();
                bool isExpectedFormat = texture.format == textureFormat && compressed.Length == expectedSize;
                if (!isExpectedFormat)
                    throw new InvalidDataException($"Unity compressed a {width}x{height} frame to {texture.format}, {compressed.Length} bytes, instead of {textureFormat}, {expectedSize} bytes.");

                return compressed;
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        /// <summary>
        /// Returns the compressed block that fills a frame's unstored blocks: all black in an opaque video, all transparent in an alpha video.
        /// </summary>
        static byte[] CompressEmptyBlock(TextureFormat textureFormat, bool hasAlpha, int blockSize)
        {
            int blockPixels = FrameVideoBlockMap.BlockPixels;
            byte[] pixels = new byte[blockPixels * blockPixels * 4];

            if (!hasAlpha)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }
            }

            return Compress(pixels, blockPixels, blockPixels, textureFormat, blockSize);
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
        /// Turns one frame of picture pixels at a time into a stored frame: pads it to whole blocks, finds its stored blocks,
        /// compresses it to BC1 or BC7, and writes it.
        /// </summary>
        sealed class FrameEncoder
        {
            /// <summary>The stream header every frame shares. The frame count is left for the writer to fill.</summary>
            public readonly FrameVideoStreamHeader header;

            /// <summary>The compressed format of the frames: BC7 for a video with alpha, BC1 otherwise.</summary>
            public readonly TextureFormat textureFormat;

            readonly bool hasAlpha;
            readonly int blackThreshold;
            readonly byte[] paddedPixels;
            readonly bool[] storedBlocks;

            public FrameEncoder(FrameSettings settings)
            {
                hasAlpha = settings.hasAlpha;
                blackThreshold = settings.blackThreshold;

                textureFormat = TextureFormat.DXT1;
                int blockSize = Bc1BlockSize;
                if (hasAlpha)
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
                    emptyBlock = CompressEmptyBlock(textureFormat, hasAlpha, blockSize),
                };

                paddedPixels = new byte[header.width * header.height * 4];
                storedBlocks = new bool[header.blockCount];
            }

            /// <summary>
            /// Encodes one frame and writes it with <paramref name="writer"/>.
            /// </summary>
            /// <param name="contentPixels">The picture, contentWidth x contentHeight RGBA32 pixels with the bottom row first.</param>
            /// <param name="writer">The writer of the stream file the frame belongs to.</param>
            public void Encode(byte[] contentPixels, FrameVideoStreamWriter writer)
            {
                Pad(contentPixels, header.contentWidth, header.contentHeight, header.width, header.height, hasAlpha, paddedPixels);
                FrameVideoBlockMap.FindStoredBlocks(paddedPixels, header.width, header.height, hasAlpha, blackThreshold, storedBlocks);
                writer.WriteFrame(storedBlocks, Compress(paddedPixels, header.width, header.height, textureFormat, header.expandedFrameSize));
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
