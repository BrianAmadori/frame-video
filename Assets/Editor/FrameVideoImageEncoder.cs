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

        /// <summary>
        /// The longest ffmpeg command line an encode passes, safely under the 32,767 characters Windows allows.
        /// The list of repeated images to leave out is what makes it long: about 12 characters per image.
        /// </summary>
        const int MaxArgumentsLength = 30000;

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
            string folderGuid = AssetDatabase.AssetPathToGUID(folderPath);

            // The video's asset path is chosen first, so the encode's progress bar and errors name the file the user will see.
            string videoPath;
            if (previousVideoPath == null)
                videoPath = AssetDatabase.GenerateUniqueAssetPath(folderPath + extension);
            else if (string.Equals(Path.GetExtension(previousVideoPath), extension, StringComparison.OrdinalIgnoreCase))
                videoPath = previousVideoPath;
            else
                videoPath = AssetDatabase.GenerateUniqueAssetPath(Path.ChangeExtension(previousVideoPath, extension).Replace('\\', '/'));

            // The encode goes to a scratch folder first, so a canceled or failed encode leaves the earlier video file as it was.
            string scratchFolder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            string scratchFile = Path.Combine(scratchFolder, Path.GetFileName(videoPath));

            try
            {
                Directory.CreateDirectory(scratchFolder);

                if (!Encode(ffmpegPath, images, frameRate, quality, hasAlpha.Value, scratchFile))
                    return null;

                if (previousVideoPath == null)
                    return ImportNewEncode(scratchFile, videoPath, folderGuid, quality, frameRate);

                return ReplaceEncode(scratchFile, previousVideoPath, videoPath, folderGuid, quality, frameRate);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Debug.LogError($"The encode of {folderPath} couldn't be stored as {videoPath}: {exception.Message}");
                return null;
            }
            finally
            {
                FrameVideoFileRetry.DeleteLeftover(scratchFolder);
            }
        }

        /// <summary>
        /// Moves the new encode at <paramref name="scratchFile"/> into the project as <paramref name="videoPath"/>, a video file set to import as a frame video,
        /// and bakes it once, with the encode settings. Returns its frame video, baked or not.
        /// </summary>
        static FrameVideo ImportNewEncode(string scratchFile, string videoPath, string folderGuid, int quality, float frameRate)
        {
            string videoFile = FrameVideoSources.PhysicalPath(videoPath);

            // The .meta goes first, since a video file in Assets without one would import as a VideoClip.
            string guid = FrameVideoImporter.WriteMeta(videoFile);

            try
            {
                FrameVideoFileRetry.WhileLocked(() => File.Copy(scratchFile, videoFile));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                FrameVideoFileRetry.DeleteLeftover(videoFile);
                FrameVideoFileRetry.DeleteLeftover(videoFile + ".meta");
                throw;
            }

            // The first import doesn't bake: the encode settings come next, and their import bakes the video once, with them.
            FrameVideoImports.deferredBakeGuid = guid;

            try
            {
                AssetDatabase.ImportAsset(videoPath);
            }
            finally
            {
                FrameVideoImports.deferredBakeGuid = null;
            }

            return ImportWithEncodeSettings(videoPath, folderGuid, quality, frameRate, true);
        }

        /// <summary>
        /// Replaces the earlier encode at <paramref name="previousVideoPath"/> with the new one at <paramref name="scratchFile"/>, renaming the file to
        /// <paramref name="videoPath"/> when the container changes, so its GUID and every reference to its frame video stay. Bakes it with the encode settings.
        /// When that bake doesn't finish, the earlier encode, its name and its settings come back. Returns the frame video, baked or not.
        /// </summary>
        static FrameVideo ReplaceEncode(string scratchFile, string previousVideoPath, string videoPath, string folderGuid, int quality, float frameRate)
        {
            FrameVideoImporter previousSettings = (FrameVideoImporter)AssetImporter.GetAtPath(previousVideoPath);
            int previousQuality = previousSettings.encodeQuality;
            float previousFrameRate = previousSettings.encodeFrameRate;

            // The earlier encode stays in a backup until the new one bakes.
            string backupFile = scratchFile + ".previous";
            FrameVideoFileRetry.WhileLocked(() => File.Copy(FrameVideoSources.PhysicalPath(previousVideoPath), backupFile, true));

            if (!MoveVideoFile(previousVideoPath, videoPath))
                return null;

            FrameVideoFileRetry.WhileLocked(() => File.Copy(scratchFile, FrameVideoSources.PhysicalPath(videoPath), true));

            FrameVideo encoded = ImportWithEncodeSettings(videoPath, folderGuid, quality, frameRate, true);
            if (encoded != null && encoded.isBaked)
                return encoded;

            Debug.LogWarning($"The new encode of {videoPath} didn't bake, so the video file goes back to its earlier encode.");

            if (!MoveVideoFile(videoPath, previousVideoPath))
                return encoded;

            FrameVideoFileRetry.WhileLocked(() => File.Copy(backupFile, FrameVideoSources.PhysicalPath(previousVideoPath), true));

            // A bake the user just canceled isn't started again: after a cancel, the earlier encode waits for Bake.
            return ImportWithEncodeSettings(previousVideoPath, folderGuid, previousQuality, previousFrameRate, false);
        }

        /// <summary>
        /// Renames the video file at <paramref name="fromPath"/> to <paramref name="toPath"/>, keeping its GUID and .meta, without baking its content.
        /// Returns true when the paths are the same or the rename worked, and logs why it failed otherwise.
        /// </summary>
        static bool MoveVideoFile(string fromPath, string toPath)
        {
            if (fromPath == toPath)
                return true;

            // A rename can import the file again, which would bake the content it holds before its new encode is copied in.
            FrameVideoImports.deferredBakeGuid = AssetDatabase.AssetPathToGUID(fromPath);
            string error;

            try
            {
                error = AssetDatabase.MoveAsset(fromPath, toPath);
            }
            finally
            {
                FrameVideoImports.deferredBakeGuid = null;
            }

            if (string.IsNullOrEmpty(error))
                return true;

            Debug.LogError($"{fromPath} couldn't be renamed to {toPath} for its new encode: {error}");
            return false;
        }

        /// <summary>
        /// Records the encode settings in the importer settings of the video file at <paramref name="videoPath"/>, then imports it, which bakes it.
        /// With <paramref name="forcesBake"/>, it bakes even while baking is paused, for an encode the user asked for.
        /// Returns its frame video, baked or not.
        /// </summary>
        static FrameVideo ImportWithEncodeSettings(string videoPath, string folderGuid, int quality, float frameRate, bool forcesBake)
        {
            // Set through SerializedObject, since a field set directly never reaches the .meta.
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(videoPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.encodedFromGuid)).stringValue = folderGuid;
            settings.FindProperty(nameof(FrameVideoImporter.encodeQuality)).intValue = quality;
            settings.FindProperty(nameof(FrameVideoImporter.encodeFrameRate)).floatValue = frameRate;
            settings.ApplyModifiedPropertiesWithoutUndo();
            settings.Dispose();
            AssetDatabase.WriteImportSettingsIfDirty(videoPath);

            if (forcesBake)
                FrameVideoImports.ForceNextBake(AssetDatabase.AssetPathToGUID(videoPath));

            AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>
        /// Encodes <paramref name="images"/>, in their order, into the video file at <paramref name="videoFile"/>, replacing it only once
        /// the encode succeeds. Returns false when the encode is canceled or fails, and logs why it failed.
        /// An image whose file repeats the image before it is left out, and the decode at <paramref name="frameRate"/> shows the frame before
        /// again in its place: an exact copy, which the bake then stores once. The encoder would change a repeat it encoded.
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
                string encodeFrameRate = FfmpegArguments.FormatFrameRate(frameRate);
                List<int> repeatedImages = FindRepeatedImages(images);
                string arguments = FfmpegArguments.EncodeImages(pattern, width, height, encodeFrameRate, quality, hasAlpha, repeatedImages, tempVideo, FfmpegArguments.HostRules);

                if (arguments.Length > MaxArgumentsLength)
                {
                    Debug.LogWarning($"Encoding {Path.GetFileName(videoFile)}: its {repeatedImages.Count} repeated images make the ffmpeg command too long to leave them out, "
                                     + "so they are encoded like the other images, and their frames won't be stored once.");
                    repeatedImages.Clear();
                    arguments = FfmpegArguments.EncodeImages(pattern, width, height, encodeFrameRate, quality, hasAlpha, repeatedImages, tempVideo, FfmpegArguments.HostRules);
                }

                // ffmpeg reports progress in encoded frames, which leave out the repeated images.
                int encodedFrames = images.Count - repeatedImages.Count;

                using (FfmpegProcess ffmpeg = new FfmpegProcess(ffmpegPath, arguments))
                {
                    bool IsCanceled(int framesDone)
                    {
                        string info = $"{Path.GetFileName(videoFile)}: frame {framesDone} of {encodedFrames}";
                        return EditorUtility.DisplayCancelableProgressBar(ProgressTitle, info, 0.1f + 0.9f * framesDone / encodedFrames);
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
        /// Returns the index of each of <paramref name="images"/> whose file holds the same bytes as the image before it, in rising order.
        /// The last image is never listed, so a video that leaves the listed images out keeps its length.
        /// A repeat saved with other bytes for the same pixels isn't found, and is encoded like any other image.
        /// Only an image whose file length matches the image before it is read, so a folder without repeats costs one length lookup per image.
        /// </summary>
        internal static List<int> FindRepeatedImages(IReadOnlyList<string> images)
        {
            List<int> repeated = new List<int>();
            long previousLength = new FileInfo(images[0]).Length;

            // The previous image's bytes, or null while it hasn't been read.
            byte[] previous = null;

            for (int i = 1; i < images.Count - 1; i++)
            {
                long length = new FileInfo(images[i]).Length;
                byte[] current = null;

                if (length == previousLength)
                {
                    if (previous == null)
                        previous = File.ReadAllBytes(images[i - 1]);

                    current = File.ReadAllBytes(images[i]);
                    if (AreSameBytes(current, previous))
                        repeated.Add(i);
                }

                previous = current;
                previousLength = length;
            }

            return repeated;
        }

        static bool AreSameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }

            return true;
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
