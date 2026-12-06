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
    /// Bakes a frame video from its source into its stream file in Library/FrameVideos.
    /// The source is a video file, which ffmpeg decodes, or a folder of images read in natural order.
    /// </summary>
    public static class FrameVideoBaker
    {
        const string ProgressTitle = "Baking frame video";
        const int Bc1BlockSize = 8;
        const int Bc7BlockSize = 16;

        /// <summary>Changes whenever the bake writes different bytes from the same source and settings, so older bakes show as stale.</summary>
        const int BakeVersion = 2;

        const int MaxCachedSourceHashes = 32;

        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg" };

        /// <summary>Source hashes by <see cref="SourceSignature"/>, so hashing the same unchanged files again reads nothing.</summary>
        static readonly Dictionary<string, string> SourceHashBySignature = new Dictionary<string, string>();

        /// <summary>
        /// Bakes <paramref name="video"/> from the video file or image folder its <see cref="FrameVideo.sourceGuid"/> names,
        /// replaces its stream file in Library/FrameVideos, and saves the asset.
        /// Shows a progress bar the user can cancel, and logs why a bake failed.
        /// </summary>
        /// <param name="video">The frame video to bake.</param>
        /// <param name="offersFfmpegInstall">
        /// True to ask the user to install ffmpeg when a video file needs it and none is found.
        /// Pass false for a bake the user didn't ask for, such as one a source change starts.
        /// </param>
        public static FrameVideoBakeResult Bake(FrameVideo video, bool offersFfmpegInstall = true)
        {
            if (video.assetStreamId == null)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: it isn't saved as an asset.", video);
                return FrameVideoBakeResult.Failed;
            }

            FrameVideoStreams.SyncStreamId(video);
            string streamPath = video.streamPath;
            Directory.CreateDirectory(Path.GetDirectoryName(streamPath));

            string sourcePath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
            FrameVideoBakeResult result;

            if (AssetDatabase.IsValidFolder(sourcePath))
            {
                result = BakeImages(video, ListImages(sourcePath), streamPath);
            }
            else if (FrameVideoSources.IsVideoFile(sourcePath))
            {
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

                result = BakeVideoFile(video, ffmpegPath, ffprobePath, FrameVideoSources.PhysicalPath(sourcePath), streamPath);
            }
            else
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: its source, a video file or a folder of images, is missing.", video);
                return FrameVideoBakeResult.Failed;
            }

            if (result != FrameVideoBakeResult.Baked)
                return result;

            EditorUtility.SetDirty(video);
            AssetDatabase.SaveAssetIfDirty(video);

            // An edit-mode surface shows the new frames on its next update.
            EditorApplication.QueuePlayerLoopUpdate();
            return FrameVideoBakeResult.Baked;
        }

        /// <summary>
        /// Returns the full paths of the files a frame video bakes from the source at <paramref name="sourcePath"/>:
        /// the images of a folder in natural order, or the one video file. Returns null when the source is neither.
        /// </summary>
        public static List<string> ListSourceFiles(string sourcePath)
        {
            if (string.IsNullOrEmpty(sourcePath))
                return null;

            if (AssetDatabase.IsValidFolder(sourcePath))
                return ListImages(sourcePath);

            if (FrameVideoSources.IsVideoFile(sourcePath))
                return new List<string> { FrameVideoSources.PhysicalPath(sourcePath) };

            return null;
        }

        /// <summary>
        /// Lists the PNG and JPG files of <paramref name="folder"/>, in natural order, as full paths.
        /// </summary>
        public static List<string> ListImages(string folder)
        {
            List<string> images = new List<string>();
            string fullFolder = FrameVideoSources.PhysicalPath(folder);

            if (!Directory.Exists(fullFolder))
                return images;

            string[] files = Directory.GetFiles(fullFolder);

            for (int i = 0; i < files.Length; i++)
            {
                if (IsImageFile(files[i]))
                    images.Add(files[i]);
            }

            ImageSequenceOrder.Sort(images);
            return images;
        }

        /// <summary>True when <paramref name="path"/> names a PNG or JPG file, the images a folder source bakes from.</summary>
        public static bool IsImageFile(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(ImageExtensions, extension) >= 0;
        }

        /// <summary>
        /// Bakes <paramref name="imagePaths"/>, one image per frame, into a stream file at <paramref name="streamPath"/>,
        /// with <paramref name="video"/>'s bake settings, and writes the bake result into <paramref name="video"/>.
        /// Writes a temp file first and replaces the stream only when every frame is baked.
        /// Doesn't save the asset, and logs why a bake failed.
        /// </summary>
        public static FrameVideoBakeResult BakeImages(FrameVideo video, IReadOnlyList<string> imagePaths, string streamPath)
        {
            if (imagePaths.Count == 0)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: its source folder holds no PNG or JPG images.", video);
                return FrameVideoBakeResult.Failed;
            }

            if (video.frameRate <= 0)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: an image folder needs a frame rate above 0.", video);
                return FrameVideoBakeResult.Failed;
            }

            string tempPath = streamPath + "~";
            Texture2D decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            try
            {
                LoadImage(decoded, imagePaths[0], File.ReadAllBytes(imagePaths[0]));
                FrameVideoSize.Fit(decoded.width, decoded.height, video.maxSize, out int contentWidth, out int contentHeight);

                bool hasAlpha;
                if (video.format == FrameVideoFormat.Auto)
                {
                    bool isChecked = TryFindAlpha(imagePaths, decoded, out hasAlpha);
                    if (!isChecked)
                        return FrameVideoBakeResult.Canceled;
                }
                else
                {
                    hasAlpha = video.format == FrameVideoFormat.BC7;
                }

                FrameEncoder encoder = new FrameEncoder(contentWidth, contentHeight, video.frameRate, hasAlpha, video.blackThreshold);
                FrameVideoStreamHeader header = encoder.header;
                header.frameCount = imagePaths.Count;

                string sourceSignature = SourceSignature(imagePaths);
                string sourceHash;

                using (BakeHasher sourceHasher = new BakeHasher())
                {
                    using (FileStream file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        FrameVideoStreamWriter writer = new FrameVideoStreamWriter(file, header);
                        byte[] contentPixels = new byte[contentWidth * contentHeight * 4];

                        for (int frame = 0; frame < imagePaths.Count; frame++)
                        {
                            string info = $"Frame {frame + 1} of {imagePaths.Count}";
                            bool isCanceled = EditorUtility.DisplayCancelableProgressBar(ProgressTitle, info, BakeProgress(video, frame, imagePaths.Count));
                            if (isCanceled)
                                return FrameVideoBakeResult.Canceled;

                            byte[] bytes = File.ReadAllBytes(imagePaths[frame]);
                            AppendSourceFile(sourceHasher, imagePaths[frame], bytes);
                            LoadImage(decoded, imagePaths[frame], bytes);

                            Color32[] pixels = decoded.GetPixels32();
                            bool needsResize = decoded.width != contentWidth || decoded.height != contentHeight;
                            if (needsResize)
                                pixels = Resize(pixels, decoded.width, decoded.height, contentWidth, contentHeight);

                            CopyToBytes(pixels, contentPixels);
                            encoder.Encode(contentPixels, writer);
                        }

                        writer.Finish();
                    }

                    sourceHash = sourceHasher.Finish();
                }

                ReplaceStream(tempPath, streamPath);
                CacheSourceHash(sourceSignature, sourceHash);
                ApplyResult(video, encoder, sourceHash);
                return FrameVideoBakeResult.Baked;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"Frame video '{video.name}' failed to bake: {exception.Message}", video);
                return FrameVideoBakeResult.Failed;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Object.DestroyImmediate(decoded);

                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }

        /// <summary>
        /// Bakes the video file at <paramref name="videoPath"/> into a stream file at <paramref name="streamPath"/>,
        /// with <paramref name="video"/>'s bake settings, and writes the bake result into <paramref name="video"/>.
        /// ffprobe reads the video's size, frame rate and alpha. ffmpeg decodes it at the frame rate and size the settings ask for,
        /// and the bake reads its raw frames one at a time.
        /// A <see cref="FrameVideo.frameRate"/> of 0 keeps the video's own frame rate.
        /// Writes temp files first and replaces the stream only when every frame is baked.
        /// Doesn't save the asset, and logs why a bake failed.
        /// </summary>
        public static FrameVideoBakeResult BakeVideoFile(FrameVideo video, string ffmpegPath, string ffprobePath, string videoPath, string streamPath)
        {
            string tempPath = streamPath + "~";
            string frameDataPath = streamPath + ".frames~";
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

                FrameEncoder encoder = new FrameEncoder(contentWidth, contentHeight, framesPerSecond, hasAlpha, video.blackThreshold);
                int expectedFrameCount = (int)Math.Ceiling(probe.duration * framesPerSecond);
                string decodeArguments = FfmpegArguments.Decode(videoPath, frameRate, contentWidth, contentHeight, probe.decoder, rules);

                using (FfmpegProcess ffmpeg = new FfmpegProcess(ffmpegPath, decodeArguments))
                {
                    using (FileStream file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        using (FileStream frameData = new FileStream(frameDataPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                        {
                            FrameVideoStreamWriter writer = new FrameVideoStreamWriter(file, frameData, encoder.header);
                            byte[] contentPixels = new byte[contentWidth * contentHeight * 4];

                            int frame = 0;
                            bool IsCanceled() => EditorUtility.DisplayCancelableProgressBar(ProgressTitle, VideoProgressInfo(videoName, frame, expectedFrameCount), VideoProgress(frame, expectedFrameCount));

                            while (true)
                            {
                                frame = writer.framesWritten;
                                if (IsCanceled())
                                    return FrameVideoBakeResult.Canceled;

                                // The read also asks about Cancel while ffmpeg is slow to write the next frame.
                                int read = ffmpeg.ReadFully(contentPixels, IsCanceled);
                                if (read < 0)
                                    return FrameVideoBakeResult.Canceled;

                                if (read == 0)
                                    break;

                                if (read < contentPixels.Length)
                                {
                                    ffmpeg.CheckExitCode();
                                    throw new InvalidDataException($"ffmpeg ended inside frame {frame} of {videoName}.");
                                }

                                encoder.Encode(contentPixels, writer);
                            }

                            ffmpeg.CheckExitCode();

                            if (writer.framesWritten == 0)
                                throw new InvalidDataException($"ffmpeg decoded no frames from {videoName}.");

                            writer.Finish();
                        }
                    }
                }

                ReplaceStream(tempPath, streamPath);
                ApplyResult(video, encoder, sourceHash);
                return FrameVideoBakeResult.Baked;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"Frame video '{video.name}' failed to bake {videoName}: {exception.Message}", video);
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
        /// Returns the hash of the source files' names and contents, in the given order: the images of a folder, or one video file.
        /// Pass it to <see cref="CombineBakeHash"/>.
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

        /// <summary>
        /// Adds a source file's name, size and contents to <paramref name="hasher"/>, the same way <see cref="ComputeSourceHash"/> does.
        /// </summary>
        static void AppendSourceFile(BakeHasher hasher, string path, byte[] bytes)
        {
            hasher.Append($"{Path.GetFileName(path)} {bytes.Length}");
            hasher.Append(bytes);
        }

        static float BakeProgress(FrameVideo video, int frame, int frameCount)
        {
            // With Auto format, the alpha check takes the first half of the progress bar.
            float progress = (float)frame / frameCount;
            if (video.format != FrameVideoFormat.Auto)
                return progress;

            return 0.5f + progress * 0.5f;
        }

        static string VideoProgressInfo(string videoName, int frame, int expectedFrameCount)
        {
            if (expectedFrameCount <= 0)
                return $"{videoName}: frame {frame + 1}";

            return $"{videoName}: frame {frame + 1} of about {expectedFrameCount}";
        }

        static float VideoProgress(int frame, int expectedFrameCount)
        {
            // ffprobe's duration only estimates the frame count, so the bar stops short of full until ffmpeg ends.
            if (expectedFrameCount <= 0)
                return 0;

            return Mathf.Min(0.99f, (float)frame / expectedFrameCount);
        }

        static bool TryFindAlpha(IReadOnlyList<string> imagePaths, Texture2D decoded, out bool hasAlpha)
        {
            hasAlpha = false;

            for (int frame = 0; frame < imagePaths.Count; frame++)
            {
                string info = $"Checking alpha, frame {frame + 1} of {imagePaths.Count}";
                bool isCanceled = EditorUtility.DisplayCancelableProgressBar(ProgressTitle, info, 0.5f * frame / imagePaths.Count);
                if (isCanceled)
                    return false;

                LoadImage(decoded, imagePaths[frame], File.ReadAllBytes(imagePaths[frame]));

                // LoadImage decodes an image without an alpha channel to RGB24.
                if (decoded.format == TextureFormat.RGB24)
                    continue;

                Color32[] pixels = decoded.GetPixels32();

                for (int i = 0; i < pixels.Length; i++)
                {
                    if (pixels[i].a < 255)
                    {
                        hasAlpha = true;
                        return true;
                    }
                }
            }

            return true;
        }

        static void LoadImage(Texture2D decoded, string imagePath, byte[] bytes)
        {
            if (!decoded.LoadImage(bytes))
                throw new InvalidDataException($"{imagePath} isn't a PNG or JPG image Unity can read.");
        }

        /// <summary>
        /// Resizes an image by averaging the source pixels each target pixel covers.
        /// </summary>
        static Color32[] Resize(Color32[] source, int sourceWidth, int sourceHeight, int width, int height)
        {
            // Colors are weighted by alpha as well as coverage, so transparent pixels don't darken the edges of what they surround.
            Color32[] target = new Color32[width * height];
            float scaleX = (float)sourceWidth / width;
            float scaleY = (float)sourceHeight / height;

            for (int y = 0; y < height; y++)
            {
                float top = y * scaleY;
                float bottom = top + scaleY;
                int firstRow = Mathf.Clamp(Mathf.FloorToInt(top), 0, sourceHeight - 1);
                int lastRow = Mathf.Clamp(Mathf.CeilToInt(bottom) - 1, 0, sourceHeight - 1);

                for (int x = 0; x < width; x++)
                {
                    float left = x * scaleX;
                    float right = left + scaleX;
                    int firstColumn = Mathf.Clamp(Mathf.FloorToInt(left), 0, sourceWidth - 1);
                    int lastColumn = Mathf.Clamp(Mathf.CeilToInt(right) - 1, 0, sourceWidth - 1);

                    float red = 0;
                    float green = 0;
                    float blue = 0;
                    float alpha = 0;
                    float coverage = 0;

                    for (int row = firstRow; row <= lastRow; row++)
                    {
                        float rowCoverage = Mathf.Min(bottom, row + 1) - Mathf.Max(top, row);

                        for (int column = firstColumn; column <= lastColumn; column++)
                        {
                            float weight = rowCoverage * (Mathf.Min(right, column + 1) - Mathf.Max(left, column));
                            Color32 pixel = source[row * sourceWidth + column];
                            float alphaWeight = weight * pixel.a;

                            red += pixel.r * alphaWeight;
                            green += pixel.g * alphaWeight;
                            blue += pixel.b * alphaWeight;
                            alpha += alphaWeight;
                            coverage += weight;
                        }
                    }

                    Color32 averaged = new Color32(0, 0, 0, 0);
                    if (alpha > 0)
                    {
                        averaged.r = (byte)Mathf.RoundToInt(red / alpha);
                        averaged.g = (byte)Mathf.RoundToInt(green / alpha);
                        averaged.b = (byte)Mathf.RoundToInt(blue / alpha);
                        averaged.a = (byte)Mathf.RoundToInt(alpha / coverage);
                    }

                    target[y * width + x] = averaged;
                }
            }

            return target;
        }

        static void CopyToBytes(Color32[] pixels, byte[] rgba32)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 pixel = pixels[i];
                int target = i * 4;

                rgba32[target] = pixel.r;
                rgba32[target + 1] = pixel.g;
                rgba32[target + 2] = pixel.b;
                rgba32[target + 3] = pixel.a;
            }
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
            /// <summary>The stream header every frame shares. The frame count is left for the caller or the writer to fill.</summary>
            public readonly FrameVideoStreamHeader header;

            /// <summary>The compressed format of the frames: BC7 for a video with alpha, BC1 otherwise.</summary>
            public readonly TextureFormat textureFormat;

            readonly bool hasAlpha;
            readonly int blackThreshold;
            readonly byte[] paddedPixels;
            readonly bool[] storedBlocks;

            public FrameEncoder(int contentWidth, int contentHeight, float framesPerSecond, bool hasAlpha, int blackThreshold)
            {
                this.hasAlpha = hasAlpha;
                this.blackThreshold = blackThreshold;

                textureFormat = TextureFormat.DXT1;
                int blockSize = Bc1BlockSize;
                if (hasAlpha)
                {
                    textureFormat = TextureFormat.BC7;
                    blockSize = Bc7BlockSize;
                }

                header = new FrameVideoStreamHeader
                {
                    width = FrameVideoPadding.PadToBlock(contentWidth),
                    height = FrameVideoPadding.PadToBlock(contentHeight),
                    contentWidth = contentWidth,
                    contentHeight = contentHeight,
                    framesPerSecond = framesPerSecond,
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
