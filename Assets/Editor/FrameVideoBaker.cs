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
    /// <summary>
    /// Bakes a frame video from its source, a folder of images read in natural order, into the stream file beside the asset.
    /// </summary>
    public static class FrameVideoBaker
    {
        const string ProgressTitle = "Baking frame video";
        const int Bc1BlockSize = 8;
        const int Bc7BlockSize = 16;

        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg" };

        /// <summary>
        /// Bakes <paramref name="video"/> from the folder its <see cref="FrameVideo.sourceGuid"/> names,
        /// replaces the stream file beside the asset, and saves the asset.
        /// Shows a progress bar the user can cancel. Returns false when the bake is canceled or fails, and logs why it failed.
        /// </summary>
        public static bool Bake(FrameVideo video)
        {
            string folder = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
            if (!AssetDatabase.IsValidFolder(folder))
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: its source folder is missing.", video);
                return false;
            }

            string streamAssetPath = video.streamAssetPath;
            if (streamAssetPath == null)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: it isn't saved as an asset.", video);
                return false;
            }

            List<string> images = ListImages(folder);
            bool isBaked = BakeImages(video, images, Path.GetFullPath(streamAssetPath));
            if (!isBaked)
                return false;

            if (string.IsNullOrEmpty(video.streamId))
                video.streamId = Guid.NewGuid().ToString("N");

            EditorUtility.SetDirty(video);
            AssetDatabase.SaveAssetIfDirty(video);
            AssetDatabase.ImportAsset(streamAssetPath);
            return true;
        }

        /// <summary>
        /// Lists the PNG and JPG files of <paramref name="folder"/>, in natural order, as full paths.
        /// </summary>
        public static List<string> ListImages(string folder)
        {
            List<string> images = new List<string>();
            string fullFolder = Path.GetFullPath(folder);

            if (!Directory.Exists(fullFolder))
                return images;

            string[] files = Directory.GetFiles(fullFolder);

            for (int i = 0; i < files.Length; i++)
            {
                string extension = Path.GetExtension(files[i]).ToLowerInvariant();
                bool isImage = Array.IndexOf(ImageExtensions, extension) >= 0;

                if (isImage)
                    images.Add(files[i]);
            }

            ImageSequenceOrder.Sort(images);
            return images;
        }

        /// <summary>
        /// Bakes <paramref name="imagePaths"/>, one image per frame, into a stream file at <paramref name="streamPath"/>,
        /// with <paramref name="video"/>'s bake settings, and writes the bake result into <paramref name="video"/>.
        /// Writes a temp file first and replaces the stream only when every frame is baked.
        /// Doesn't save the asset. Returns false when the bake is canceled or fails, and logs why it failed.
        /// </summary>
        public static bool BakeImages(FrameVideo video, IReadOnlyList<string> imagePaths, string streamPath)
        {
            if (imagePaths.Count == 0)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: its source folder holds no PNG or JPG images.", video);
                return false;
            }

            if (video.frameRate <= 0)
            {
                Debug.LogError($"Frame video '{video.name}' can't bake: an image folder needs a frame rate above 0.", video);
                return false;
            }

            string tempPath = streamPath + "~";
            Texture2D decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            try
            {
                LoadImage(decoded, imagePaths[0], File.ReadAllBytes(imagePaths[0]));
                FitToMaxSize(decoded.width, decoded.height, video.maxSize, out int contentWidth, out int contentHeight);
                int width = FrameVideoPadding.PadToBlock(contentWidth);
                int height = FrameVideoPadding.PadToBlock(contentHeight);

                bool hasAlpha;
                if (video.format == FrameVideoFormat.Auto)
                {
                    bool isChecked = TryFindAlpha(imagePaths, decoded, out hasAlpha);
                    if (!isChecked)
                        return false;
                }
                else
                {
                    hasAlpha = video.format == FrameVideoFormat.BC7;
                }

                TextureFormat textureFormat = TextureFormat.DXT1;
                int blockSize = Bc1BlockSize;
                if (hasAlpha)
                {
                    textureFormat = TextureFormat.BC7;
                    blockSize = Bc7BlockSize;
                }

                FrameVideoStreamHeader header = new FrameVideoStreamHeader
                {
                    width = width,
                    height = height,
                    contentWidth = contentWidth,
                    contentHeight = contentHeight,
                    frameCount = imagePaths.Count,
                    framesPerSecond = video.frameRate,
                    textureFormat = (int)textureFormat,
                    blockSize = blockSize,
                    emptyBlock = CompressEmptyBlock(textureFormat, hasAlpha, blockSize),
                };

                string sourceHash;

                using (BakeHasher sourceHasher = new BakeHasher())
                {
                    using (FileStream file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        FrameVideoStreamWriter writer = new FrameVideoStreamWriter(file, header);
                        byte[] paddedPixels = new byte[width * height * 4];
                        bool[] storedBlocks = new bool[header.blockCount];

                        for (int frame = 0; frame < imagePaths.Count; frame++)
                        {
                            string info = $"Frame {frame + 1} of {imagePaths.Count}";
                            bool isCanceled = EditorUtility.DisplayCancelableProgressBar(ProgressTitle, info, BakeProgress(video, frame, imagePaths.Count));
                            if (isCanceled)
                                return false;

                            byte[] bytes = File.ReadAllBytes(imagePaths[frame]);
                            AppendSourceImage(sourceHasher, imagePaths[frame], bytes);
                            LoadImage(decoded, imagePaths[frame], bytes);

                            Color32[] pixels = decoded.GetPixels32();
                            bool needsResize = decoded.width != contentWidth || decoded.height != contentHeight;
                            if (needsResize)
                                pixels = Resize(pixels, decoded.width, decoded.height, contentWidth, contentHeight);

                            Pad(pixels, contentWidth, contentHeight, width, height, hasAlpha, paddedPixels);
                            FrameVideoBlockMap.FindStoredBlocks(paddedPixels, width, height, hasAlpha, video.blackThreshold, storedBlocks);
                            writer.WriteFrame(storedBlocks, Compress(paddedPixels, width, height, textureFormat, header.expandedFrameSize));
                        }

                        writer.Finish();
                    }

                    sourceHash = sourceHasher.Finish();
                }

                ReplaceStream(tempPath, streamPath);

                video.width = width;
                video.height = height;
                video.contentWidth = contentWidth;
                video.contentHeight = contentHeight;
                video.frameCount = imagePaths.Count;
                video.framesPerSecond = video.frameRate;
                video.textureFormat = textureFormat;
                video.bakeHash = CombineBakeHash(video, sourceHash);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"Frame video '{video.name}' failed to bake: {exception.Message}", video);
                return false;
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
        /// Returns the hash of the source images' names and contents, in the given order.
        /// Pass it to <see cref="CombineBakeHash"/>. Reads every image.
        /// </summary>
        public static string ComputeSourceHash(IReadOnlyList<string> imagePaths)
        {
            using (BakeHasher hasher = new BakeHasher())
            {
                for (int i = 0; i < imagePaths.Count; i++)
                {
                    AppendSourceImage(hasher, imagePaths[i], File.ReadAllBytes(imagePaths[i]));
                }

                return hasher.Finish();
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
                hasher.Append($"max size {video.maxSize}");
                hasher.Append($"frame rate {video.frameRate.ToString("R", CultureInfo.InvariantCulture)}");
                hasher.Append($"format {video.format}");
                hasher.Append($"black threshold {video.blackThreshold}");
                hasher.Append($"source {sourceHash}");
                return hasher.Finish();
            }
        }

        static void AppendSourceImage(BakeHasher hasher, string imagePath, byte[] bytes)
        {
            hasher.Append($"{Path.GetFileName(imagePath)} {bytes.Length}");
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

        static void FitToMaxSize(int sourceWidth, int sourceHeight, int maxSize, out int width, out int height)
        {
            float scale = Mathf.Min(1f, (float)maxSize / Mathf.Max(sourceWidth, sourceHeight));
            width = Mathf.Max(1, Mathf.RoundToInt(sourceWidth * scale));
            height = Mathf.Max(1, Mathf.RoundToInt(sourceHeight * scale));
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

        /// <summary>
        /// Copies the picture into the bottom-left corner of the padded frame, as RGBA32 bytes.
        /// </summary>
        static void Pad(Color32[] pixels, int contentWidth, int contentHeight, int width, int height, bool hasAlpha, byte[] padded)
        {
            // Padding is transparent black in an alpha video and opaque black in an opaque one, so it never counts as stored.
            // An opaque video keeps every pixel opaque, so BC1 never encodes punch-through alpha.
            byte paddingAlpha = 255;
            if (hasAlpha)
                paddingAlpha = 0;

            for (int i = 0; i < width * height; i++)
            {
                padded[i * 4] = 0;
                padded[i * 4 + 1] = 0;
                padded[i * 4 + 2] = 0;
                padded[i * 4 + 3] = paddingAlpha;
            }

            for (int y = 0; y < contentHeight; y++)
            {
                for (int x = 0; x < contentWidth; x++)
                {
                    Color32 pixel = pixels[y * contentWidth + x];
                    int target = (y * width + x) * 4;

                    padded[target] = pixel.r;
                    padded[target + 1] = pixel.g;
                    padded[target + 2] = pixel.b;
                    padded[target + 3] = pixel.a;

                    if (!hasAlpha)
                        padded[target + 3] = 255;
                }
            }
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
