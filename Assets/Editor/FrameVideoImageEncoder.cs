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
        /// Encodes the image folder at <paramref name="folderPath"/> into a video and bakes a frame video from it.
        /// With <paramref name="video"/>, that frame video moves onto the new video file, which replaces its earlier encode when there is one.
        /// Without it, the video goes beside the folder as &lt;Folder&gt;.mp4 (or .webm), with a number added when the name is taken,
        /// and a new frame video is made for it.
        /// Shows progress bars the user can cancel. Returns the frame video, baked or not, or null when the encode was canceled or failed.
        /// </summary>
        /// <param name="folderPath">The image folder's asset path.</param>
        /// <param name="frameRate">The frames per second the images play at.</param>
        /// <param name="quality">The H.264 CRF, from 0 to 51.</param>
        /// <param name="video">The frame video to move onto the encode, or null to make one.</param>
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

            string videoPath = EncodedVideoPathOf(video, hasAlpha.Value);
            if (videoPath == null)
                videoPath = AssetDatabase.GenerateUniqueAssetPath(folderPath + VideoExtension(hasAlpha.Value));

            bool isEncoded = Encode(ffmpegPath, images, frameRate, quality, hasAlpha.Value, FrameVideoSources.PhysicalPath(videoPath));
            if (!isEncoded)
                return null;

            AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);

            if (video == null)
                video = FrameVideoSources.FindBySource(videoPath);

            if (video == null)
                video = FrameVideoSources.Create(videoPath);

            video.sourceGuid = AssetDatabase.AssetPathToGUID(videoPath);
            video.encodedFromGuid = AssetDatabase.AssetPathToGUID(folderPath);
            video.encodeQuality = quality;
            video.frameRate = 0;
            EditorUtility.SetDirty(video);
            AssetDatabase.SaveAssetIfDirty(video);

            FrameVideoBaker.Bake(video);
            return video;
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
                string pattern = Path.Combine(tempFolder, "%06d" + extension);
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

                File.Copy(tempVideo, videoFile, true);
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

                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, true);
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
        /// Returns the asset path of the video <paramref name="video"/> was encoded into before, when an encode with
        /// <paramref name="hasAlpha"/> can replace it in place. Returns null when there is none, or when the container must change.
        /// </summary>
        static string EncodedVideoPathOf(FrameVideo video, bool hasAlpha)
        {
            bool wasEncoded = video != null && !string.IsNullOrEmpty(video.encodedFromGuid);
            if (!wasEncoded)
                return null;

            string videoPath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
            bool canReplace = FrameVideoSources.IsVideoFile(videoPath)
                              && string.Equals(Path.GetExtension(videoPath), VideoExtension(hasAlpha), StringComparison.OrdinalIgnoreCase);
            if (!canReplace)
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
