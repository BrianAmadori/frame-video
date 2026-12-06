using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Encodes a folder of PNG or JPG images into one video file beside it, which a frame video then bakes from.
    /// Opaque images become an H.264 .mp4, and images with alpha a VP9 .webm. The images go in natural order, at the frame rate asked for.
    /// The folder itself stays until the user moves it to the trash from <see cref="FrameVideoEncodeReviewWindow"/>.
    /// </summary>
    public static class FrameVideoImageEncoder
    {
        const string ProgressTitle = "Encoding images to video";
        const string QualityPreferenceKey = "Brian.FrameVideo.EncodeQuality";
        const string TempFolder = "Library/FrameVideoEncode";

        /// <summary>The H.264 CRF an encode uses unless Preferences > Frame Video sets another: visually lossless for most effects.</summary>
        public const int DefaultQuality = 12;

        /// <summary>The H.264 CRF a new encode starts at, set in Preferences > Frame Video. Lower is better quality and a larger file.</summary>
        public static int preferredQuality
        {
            get => Mathf.Clamp(EditorPrefs.GetInt(QualityPreferenceKey, DefaultQuality), 0, FfmpegArguments.MaxQuality);
            set => EditorPrefs.SetInt(QualityPreferenceKey, Mathf.Clamp(value, 0, FfmpegArguments.MaxQuality));
        }

        /// <summary>
        /// Encodes the image folder at <paramref name="folderPath"/> into a video file set to import as a frame video, and bakes it.
        /// With <paramref name="video"/>, the frame video of an earlier encode, the new encode replaces that video file and keeps its GUID,
        /// so every reference to its frame video stays. When the images gained or lost alpha, the file is renamed to the other container's extension first.
        /// Without it, the video goes beside the folder as &lt;Folder&gt;.mp4 (or .webm), with a number added when the name is taken.
        /// The encode settings go into the video's importer settings, and a later encode keeps the bake settings the user set.
        /// Shows progress bars the user can cancel. Returns the frame video, baked or not, or null when the encode was canceled or failed.
        /// </summary>
        /// <param name="folderPath">The image folder's asset path.</param>
        /// <param name="frameRate">The frames per second the images play at.</param>
        /// <param name="quality">The H.264 CRF, from 0 to 51.</param>
        /// <param name="video">The frame video of an earlier encode of the folder, or null to make one.</param>
        public static FrameVideo EncodeAndBake(string folderPath, float frameRate, int quality, FrameVideo video)
        {
            List<string> images = FrameVideoSources.ListImages(folderPath);
            if (images.Count == 0)
            {
                Debug.LogError($"{folderPath} holds no PNG or JPG images to encode.");
                return null;
            }

            if (frameRate <= 0)
            {
                Debug.LogError($"{folderPath} can't be encoded at {frameRate} frames per second: the frame rate must be above 0.");
                return null;
            }

            if (!FrameVideoFfmpeg.FindOrOfferInstall(out string ffmpegPath, out string _))
            {
                Debug.LogError($"{folderPath} can't be encoded: ffmpeg wasn't found. Install it, or set its path in Preferences > Frame Video.");
                return null;
            }

            bool? hasAlpha = FindAlpha(images);
            if (hasAlpha == null)
                return null;

            string extension = VideoExtension(hasAlpha.Value);
            string previousVideoPath = EncodedVideoPathOf(video);

            // The encode goes to a scratch file first, so a canceled or failed encode leaves the earlier video file as it was.
            string scratchFile = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject()) + extension;

            try
            {
                if (!Encode(ffmpegPath, images, frameRate, quality, hasAlpha.Value, scratchFile))
                    return null;

                string videoPath = previousVideoPath;
                if (videoPath == null)
                {
                    videoPath = AssetDatabase.GenerateUniqueAssetPath(folderPath + extension);
                    string videoFile = FrameVideoSources.PhysicalPath(videoPath);
                    File.Copy(scratchFile, videoFile);

                    // A .meta written before the first import makes that import a frame video's, never a VideoClip's,
                    // and its bake waits for the encode settings below, so the video bakes once.
                    FrameVideoImports.deferredBakeGuid = FrameVideoImporter.WriteMeta(videoFile);

                    try
                    {
                        AssetDatabase.ImportAsset(videoPath);
                    }
                    finally
                    {
                        FrameVideoImports.deferredBakeGuid = null;
                    }
                }
                else
                {
                    videoPath = RenameToExtension(previousVideoPath, extension);
                    if (videoPath == null)
                        return null;

                    FrameVideoFileRetry.WhileLocked(() => File.Copy(scratchFile, FrameVideoSources.PhysicalPath(videoPath), true));
                }

                return ImportWithEncodeSettings(videoPath, AssetDatabase.AssetPathToGUID(folderPath), quality, frameRate);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Debug.LogError($"The encode of {folderPath} couldn't be stored as a video file: {exception.Message}");
                return null;
            }
            finally
            {
                FrameVideoFileRetry.DeleteLeftover(scratchFile);
            }
        }

        /// <summary>
        /// Renames the video file at <paramref name="videoPath"/> to <paramref name="extension"/> when its extension differs, keeping its GUID and .meta,
        /// and returns its new asset path. Returns null, and logs why, when the rename fails.
        /// </summary>
        static string RenameToExtension(string videoPath, string extension)
        {
            bool hasExtension = string.Equals(Path.GetExtension(videoPath), extension, StringComparison.OrdinalIgnoreCase);
            if (hasExtension)
                return videoPath;

            string renamedPath = AssetDatabase.GenerateUniqueAssetPath(Path.ChangeExtension(videoPath, extension).Replace('\\', '/'));
            string error = AssetDatabase.MoveAsset(videoPath, renamedPath);
            if (!string.IsNullOrEmpty(error))
            {
                Debug.LogError($"{videoPath} couldn't be renamed to {renamedPath} for its new encode: {error}");
                return null;
            }

            return renamedPath;
        }

        /// <summary>
        /// Records the encode settings in the importer settings of the video file at <paramref name="videoPath"/>, then imports it, which bakes it,
        /// even while baking is paused. Returns its frame video, baked or not.
        /// </summary>
        static FrameVideo ImportWithEncodeSettings(string videoPath, string folderGuid, int quality, float frameRate)
        {
            // Set through SerializedObject, since a field set directly never reaches the .meta.
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(videoPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.encodedFromGuid)).stringValue = folderGuid;
            settings.FindProperty(nameof(FrameVideoImporter.encodeQuality)).intValue = quality;
            settings.FindProperty(nameof(FrameVideoImporter.encodeFrameRate)).floatValue = frameRate;
            settings.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.WriteImportSettingsIfDirty(videoPath);

            FrameVideoImports.forcedBakeGuid = AssetDatabase.AssetPathToGUID(videoPath);

            try
            {
                AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
            }
            finally
            {
                FrameVideoImports.forcedBakeGuid = null;
            }

            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>
        /// Encodes <paramref name="images"/>, in their order, into the video file at <paramref name="videoFile"/>, replacing it only once
        /// the encode succeeds. Returns false when the encode is canceled or fails, and logs why it failed.
        /// </summary>
        public static bool Encode(string ffmpegPath, IReadOnlyList<string> images, float frameRate, int quality, bool hasAlpha, string videoFile)
        {
            string extension = Path.GetExtension(images[0]).ToLowerInvariant();
            string tempFolder = Path.GetFullPath(Path.Combine(TempFolder, Guid.NewGuid().ToString("N")));
            string tempVideo = Path.Combine(tempFolder, "encoded" + Path.GetExtension(videoFile));

            try
            {
                Directory.CreateDirectory(tempFolder);

                // ffmpeg reads an image sequence by a numbered name, so the images are copied under their place in the natural order.
                for (int i = 0; i < images.Count; i++)
                {
                    bool isSameKind = IsSameImageKind(Path.GetExtension(images[i]).ToLowerInvariant(), extension);
                    if (!isSameKind)
                        throw new InvalidDataException($"The folder mixes image types: {Path.GetFileName(images[0])} and {Path.GetFileName(images[i])}. Convert them to one type first.");

                    if (EditorUtility.DisplayCancelableProgressBar(ProgressTitle, "Gathering the images", 0.1f * i / images.Count))
                        return false;

                    File.Copy(images[i], Path.Combine(tempFolder, i.ToString("D6") + extension));
                }

                ReadImageSize(images[0], out int width, out int height);
                // ffmpeg reads every % in the pattern as part of the number format, so a % in the project's path is doubled.
                string pattern = Path.Combine(tempFolder.Replace("%", "%%"), "%06d" + extension);
                string arguments = FfmpegArguments.EncodeImages(pattern, width, height, FfmpegArguments.FormatFrameRate(frameRate), quality, hasAlpha, tempVideo, FfmpegArguments.HostRules);

                using (FfmpegProcess ffmpeg = new FfmpegProcess(ffmpegPath, arguments))
                {
                    bool IsCanceled(int framesDone)
                    {
                        string info = $"{Path.GetFileName(videoFile)}: frame {framesDone} of {images.Count}";
                        return EditorUtility.DisplayCancelableProgressBar(ProgressTitle, info, 0.1f + 0.9f * framesDone / images.Count);
                    }

                    if (!ffmpeg.ReadProgressToEnd(IsCanceled))
                        return false;
                }

                FrameVideoFileRetry.WhileLocked(() => File.Copy(tempVideo, videoFile, true));
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"Encoding {Path.GetFileName(videoFile)} failed: {exception.Message}");
                return false;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                FrameVideoFileRetry.DeleteLeftover(tempFolder);
            }
        }

        /// <summary>
        /// Returns whether any of <paramref name="images"/> has a pixel that isn't fully opaque, or null when the user canceled the check.
        /// An image saved without an alpha channel counts as opaque without reading its pixels.
        /// </summary>
        public static bool? FindAlpha(IReadOnlyList<string> images)
        {
            Texture2D decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            try
            {
                for (int i = 0; i < images.Count; i++)
                {
                    if (EditorUtility.DisplayCancelableProgressBar(ProgressTitle, $"Checking alpha, image {i + 1} of {images.Count}", (float)i / images.Count))
                        return null;

                    if (!decoded.LoadImage(File.ReadAllBytes(images[i])))
                        throw new InvalidDataException($"{images[i]} isn't a PNG or JPG image Unity can read.");

                    // LoadImage decodes an image without an alpha channel to RGB24.
                    if (decoded.format == TextureFormat.RGB24)
                        continue;

                    Color32[] pixels = decoded.GetPixels32();

                    for (int pixel = 0; pixel < pixels.Length; pixel++)
                    {
                        if (pixels[pixel].a < 255)
                            return true;
                    }
                }

                return false;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Object.DestroyImmediate(decoded);
            }
        }

        static void ReadImageSize(string image, out int width, out int height)
        {
            Texture2D decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            try
            {
                if (!decoded.LoadImage(File.ReadAllBytes(image)))
                    throw new InvalidDataException($"{image} isn't a PNG or JPG image Unity can read.");

                width = decoded.width;
                height = decoded.height;
            }
            finally
            {
                Object.DestroyImmediate(decoded);
            }
        }

        /// <summary>The extension of an encoded video: .webm for images with alpha, since only VP9 there keeps alpha, otherwise .mp4.</summary>
        public static string VideoExtension(bool hasAlpha)
        {
            if (hasAlpha)
                return ".webm";

            return ".mp4";
        }

        /// <summary>
        /// Returns the asset path of the video file <paramref name="video"/> is the frame video of, when an earlier encode made it,
        /// or null when there is none.
        /// </summary>
        static string EncodedVideoPathOf(FrameVideo video)
        {
            bool wasEncoded = video != null && !string.IsNullOrEmpty(video.encodedFromGuid);
            if (!wasEncoded)
                return null;

            string videoPath = AssetDatabase.GetAssetPath(video);
            if (!FrameVideoImporter.IsImportedBy(videoPath))
                return null;

            return videoPath;
        }

        static bool IsSameImageKind(string extensionA, string extensionB)
        {
            bool isJpegA = extensionA == ".jpg" || extensionA == ".jpeg";
            bool isJpegB = extensionB == ".jpg" || extensionB == ".jpeg";
            if (isJpegA && isJpegB)
                return true;

            return extensionA == extensionB;
        }
    }
}
