using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Encodes an image folder into one video file beside it, which a frame video bakes.
    /// </summary>
    /// <remarks>
    /// Opaque images become an H.264 .mp4, and images with alpha a VP9 .webm. The images go in natural order.
    /// EXR images go through an exposure and the sRGB curve first.
    /// The folder stays until the user moves it to the trash from <see cref="FrameVideoEncodeReviewWindow"/>.
    /// </remarks>
    public static class FrameVideoImageEncoder
    {
        const string ProgressTitle = "Encoding images to video";
        const string QualityPreferenceKey = "Brian.FrameVideo.EncodeQuality";
        const string TempFolder = "Library/FrameVideoEncode";

        /// <summary>Why an EXR folder can't encode with an ffmpeg that lacks zscale.</summary>
        internal const string NoZscaleMessage = "This ffmpeg has no zscale filter, which EXR images need. "
                                                + "Install ffmpeg " + FrameVideoFfmpeg.Version + " from Preferences > Frame Video, or point it at a build with libzimg.";

        /// <summary>The highest exposure that the user can set, in stops either way.</summary>
        public const float MaxExposure = 8;

        /// <summary>Counts the ffmpeg decodes that <see cref="FindAlpha"/> starts, so a test can check that it skips them.</summary>
        internal static int alphaDecodeCount;

        /// <summary>The longest ffmpeg command line that an encode passes, under the 32,767 characters that Windows allows.</summary>
        /// <remarks>The list of repeated images to leave out makes it long, at about 12 characters per image.</remarks>
        const int MaxArgumentsLength = 30000;

        /// <summary>The default H.264 CRF of an encode, visually lossless for most effects.</summary>
        public const int DefaultQuality = 12;

        /// <summary>The H.264 CRF that a new encode starts at, set in Preferences > Frame Video. Lower is better and larger.</summary>
        public static int preferredQuality
        {
            get => Mathf.Clamp(EditorPrefs.GetInt(QualityPreferenceKey, DefaultQuality), 0, FfmpegArguments.MaxQuality);
            set => EditorPrefs.SetInt(QualityPreferenceKey, Mathf.Clamp(value, 0, FfmpegArguments.MaxQuality));
        }

        /// <summary>
        /// Encodes the image folder at <paramref name="folderPath"/> into a video file, and bakes it.
        /// </summary>
        /// <remarks>
        /// With <paramref name="video"/>, the new encode replaces its video file and keeps its GUID, so references to the frame video stay.
        /// When the images gained or lost alpha, the file first takes the other container's extension.
        /// Without it, the video goes beside the folder as &lt;Folder&gt;.mp4 or .webm, numbered when the name is taken.
        /// The encode settings go into the video's importer settings. The bake settings that the user set stay.
        /// Shows progress bars that the user can cancel.
        /// </remarks>
        /// <returns>The frame video, baked or not, or null when the encode was canceled or failed.</returns>
        /// <param name="folderPath">The image folder's asset path.</param>
        /// <param name="frameRate">The frames per second the images play at.</param>
        /// <param name="quality">The H.264 CRF, from 0 to 51.</param>
        /// <param name="exposure">Stops of light added to EXR images before they become 8-bit color. Other images ignore it.</param>
        /// <param name="video">The frame video of an earlier encode of the folder, or null to make one.</param>
        public static FrameVideo EncodeAndBake(string folderPath, float frameRate, int quality, float exposure, FrameVideo video)
        {
            List<string> images = FrameVideoSources.ListImages(folderPath);
            if (images.Count == 0)
            {
                Debug.LogError($"{folderPath} holds no images to encode.");
                return null;
            }

            if (frameRate <= 0)
            {
                Debug.LogError($"{folderPath} can't be encoded at {frameRate} frames per second: the frame rate must be above 0.");
                return null;
            }

            if (!FrameVideoFfmpeg.FindOrOfferInstall(out string ffmpegPath, out string ffprobePath))
            {
                Debug.LogError($"{folderPath} can't be encoded: ffmpeg wasn't found. Install it, or set its path in Preferences > Frame Video.");
                return null;
            }

            bool? hasAlpha;

            try
            {
                hasAlpha = FindAlpha(ffmpegPath, ffprobePath, images);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Debug.LogError($"{folderPath} can't be encoded: {exception.Message}");
                return null;
            }

            if (hasAlpha == null)
                return null;

            string extension = VideoExtension(hasAlpha.Value);
            string previousVideoPath = EncodedVideoPathOf(video);
            string folderGuid = AssetDatabase.AssetPathToGUID(folderPath);

            // Pick the path first, so progress and errors name the final file.
            string videoPath;
            if (previousVideoPath == null)
                videoPath = AssetDatabase.GenerateUniqueAssetPath(folderPath + extension);
            else if (string.Equals(Path.GetExtension(previousVideoPath), extension, StringComparison.OrdinalIgnoreCase))
                videoPath = previousVideoPath;
            else
                videoPath = AssetDatabase.GenerateUniqueAssetPath(Path.ChangeExtension(previousVideoPath, extension).Replace('\\', '/'));

            // Encode elsewhere first, so a canceled or failed encode keeps the earlier file.
            string scratchFolder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            string scratchFile = Path.Combine(scratchFolder, Path.GetFileName(videoPath));

            try
            {
                Directory.CreateDirectory(scratchFolder);

                if (!Encode(ffmpegPath, ffprobePath, images, frameRate, quality, hasAlpha.Value, exposure, scratchFile))
                    return null;

                EncodeSettings settings = new EncodeSettings { folderGuid = folderGuid, quality = quality, frameRate = frameRate, exposure = exposure };
                if (previousVideoPath == null)
                    return ImportNewEncode(scratchFile, videoPath, settings);

                return ReplaceEncode(scratchFile, previousVideoPath, videoPath, settings);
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

        /// <summary>The encode settings that a video file's importer settings record.</summary>
        struct EncodeSettings
        {
            public string folderGuid;
            public int quality;
            public float frameRate;
            public float exposure;
        }

        /// <summary>
        /// Imports the new encode as <paramref name="videoPath"/>, bakes it once, and returns its frame video, baked or not.
        /// </summary>
        static FrameVideo ImportNewEncode(string scratchFile, string videoPath, EncodeSettings settings)
        {
            string videoFile = FrameVideoSources.PhysicalPath(videoPath);

            // Write the .meta first, or the file would import as a VideoClip.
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

            // Skip this import's bake, as the next import with the encode settings bakes.
            FrameVideoImports.deferredBakeGuid = guid;

            try
            {
                AssetDatabase.ImportAsset(videoPath);
            }
            finally
            {
                FrameVideoImports.deferredBakeGuid = null;
            }

            return ImportWithEncodeSettings(videoPath, settings, true);
        }

        /// <summary>
        /// Replaces the earlier encode with the new one, and bakes it with the encode settings.
        /// </summary>
        /// <remarks>
        /// Renames the file to <paramref name="videoPath"/> when the container changes, and keeps its GUID, so references to its frame video stay.
        /// When that bake doesn't finish, the earlier encode comes back with its name and its settings.
        /// Returns the frame video, baked or not, or null when the rename fails.
        /// </remarks>
        static FrameVideo ReplaceEncode(string scratchFile, string previousVideoPath, string videoPath, EncodeSettings settings)
        {
            FrameVideoImporter previousImporter = (FrameVideoImporter)AssetImporter.GetAtPath(previousVideoPath);
            EncodeSettings previousSettings = new EncodeSettings
            {
                folderGuid = settings.folderGuid,
                quality = previousImporter.encodeQuality,
                frameRate = previousImporter.encodeFrameRate,
                exposure = previousImporter.encodeExposure,
            };

            // Keep the earlier encode in a backup until the new one bakes.
            string backupFile = scratchFile + ".previous";
            FrameVideoFileRetry.WhileLocked(() => File.Copy(FrameVideoSources.PhysicalPath(previousVideoPath), backupFile, true));

            if (!MoveVideoFile(previousVideoPath, videoPath))
                return null;

            FrameVideoFileRetry.WhileLocked(() => File.Copy(scratchFile, FrameVideoSources.PhysicalPath(videoPath), true));

            FrameVideo encoded = ImportWithEncodeSettings(videoPath, settings, true);
            if (encoded != null && encoded.isBaked)
                return encoded;

            Debug.LogWarning($"The new encode of {videoPath} didn't bake, so the video file goes back to its earlier encode.");

            if (!MoveVideoFile(videoPath, previousVideoPath))
                return encoded;

            FrameVideoFileRetry.WhileLocked(() => File.Copy(backupFile, FrameVideoSources.PhysicalPath(previousVideoPath), true));

            // Don't force this bake, so after a cancel it waits for the Bake button.
            return ImportWithEncodeSettings(previousVideoPath, previousSettings, false);
        }

        /// <summary>
        /// Renames the video file at <paramref name="fromPath"/> to <paramref name="toPath"/> without baking it.
        /// Returns false and logs why when the rename fails.
        /// </summary>
        static bool MoveVideoFile(string fromPath, string toPath)
        {
            if (fromPath == toPath)
                return true;

            // Hold off the bake, as a rename can import the old content.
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

        /// <summary>Records the encode settings in the importer settings, and imports the file to bake it.</summary>
        /// <remarks>
        /// With <paramref name="forcesBake"/>, it bakes even while baking is paused, for an encode the user asked for.
        /// Returns its frame video, baked or not.
        /// </remarks>
        static FrameVideo ImportWithEncodeSettings(string videoPath, EncodeSettings encode, bool forcesBake)
        {
            // Set the fields through SerializedObject, or they never reach the .meta.
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(videoPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.encodedFromGuid)).stringValue = encode.folderGuid;
            settings.FindProperty(nameof(FrameVideoImporter.encodeQuality)).intValue = encode.quality;
            settings.FindProperty(nameof(FrameVideoImporter.encodeFrameRate)).floatValue = encode.frameRate;
            settings.FindProperty(nameof(FrameVideoImporter.encodeExposure)).floatValue = encode.exposure;
            settings.ApplyModifiedPropertiesWithoutUndo();
            settings.Dispose();
            AssetDatabase.WriteImportSettingsIfDirty(videoPath);

            if (forcesBake)
                FrameVideoImports.ForceNextBake(AssetDatabase.AssetPathToGUID(videoPath));

            AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>
        /// Encodes <paramref name="images"/>, in their order, into the video file at <paramref name="videoFile"/>.
        /// Returns false when the encode fails or is canceled.
        /// </summary>
        /// <remarks>
        /// Replaces the file only when the encode succeeds. Logs why a failed encode failed.
        /// Leaves out an image whose file repeats the image before it. The decode fills its place with an exact copy of the frame before,
        /// which the bake stores once.
        /// EXR images go through <paramref name="exposure"/> and the sRGB curve first, which needs an ffmpeg with zscale.
        /// </remarks>
        public static bool Encode(string ffmpegPath, string ffprobePath, IReadOnlyList<string> images, float frameRate, int quality, bool hasAlpha, float exposure, string videoFile)
        {
            string extension = Path.GetExtension(images[0]).ToLowerInvariant();
            string tempFolder = Path.GetFullPath(Path.Combine(TempFolder, Guid.NewGuid().ToString("N")));
            string tempVideo = Path.Combine(tempFolder, "encoded" + Path.GetExtension(videoFile));

            try
            {
                LinearToSrgb color = null;
                if (FrameVideoSources.ImageColorOf(images) == ImageColor.Linear)
                {
                    if (!FrameVideoFfmpeg.HasFilter(ffmpegPath, "zscale"))
                        throw new InvalidDataException(NoZscaleMessage);

                    // Unpremultiply only images with alpha, as opaque ones have nothing to divide.
                    color = new LinearToSrgb { exposure = exposure, unpremultiplies = hasAlpha };
                }

                Directory.CreateDirectory(tempFolder);

                // Write the sRGB table where ffmpeg runs, so lut1d takes a bare name.
                if (color != null)
                    File.WriteAllText(Path.Combine(tempFolder, SrgbCube.FileName), SrgbCube.Text());

                // Copy the images to numbered names, which ffmpeg reads as a sequence.
                for (int i = 0; i < images.Count; i++)
                {
                    bool isSameKind = IsSameImageKind(Path.GetExtension(images[i]).ToLowerInvariant(), extension);
                    if (!isSameKind)
                        throw new InvalidDataException($"The folder mixes image types: {Path.GetFileName(images[0])} and {Path.GetFileName(images[i])}. Convert them to one type first.");

                    if (EditorUtility.DisplayCancelableProgressBar(ProgressTitle, "Gathering the images", 0.1f * i / images.Count))
                        return false;

                    File.Copy(images[i], Path.Combine(tempFolder, i.ToString("D6") + extension));
                }

                ReadImageSize(ffprobePath, images[0], out int width, out int height);
                // Double each % in the path, or ffmpeg reads it as a number format.
                string pattern = Path.Combine(tempFolder.Replace("%", "%%"), "%06d" + extension);
                string encodeFrameRate = FfmpegArguments.FormatFrameRate(frameRate);
                List<int> repeatedImages = FindRepeatedImages(images);
                string arguments = FfmpegArguments.EncodeImages(pattern, width, height, encodeFrameRate, quality, hasAlpha, repeatedImages, color, tempVideo, FfmpegArguments.HostRules);

                if (arguments.Length > MaxArgumentsLength)
                {
                    Debug.LogWarning($"Encoding {Path.GetFileName(videoFile)}: its {repeatedImages.Count} repeated images make the ffmpeg command too long to leave them out, "
                                     + "so they are encoded like the other images, and their frames won't be stored once.");
                    repeatedImages.Clear();
                    arguments = FfmpegArguments.EncodeImages(pattern, width, height, encodeFrameRate, quality, hasAlpha, repeatedImages, color, tempVideo, FfmpegArguments.HostRules);
                }

                // Count only the encoded frames, as ffmpeg's progress skips the repeated images.
                int encodedFrames = images.Count - repeatedImages.Count;

                using (FfmpegProcess ffmpeg = new FfmpegProcess(ffmpegPath, arguments, tempFolder))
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
        /// Returns the index of each image whose bytes repeat the image before it, in rising order.
        /// </summary>
        /// <remarks>
        /// Never lists the last image, so a video that leaves the listed images out keeps its length.
        /// A repeat saved with other bytes for the same pixels isn't found.
        /// </remarks>
        internal static List<int> FindRepeatedImages(IReadOnlyList<string> images)
        {
            List<int> repeated = new List<int>();
            long previousLength = new FileInfo(images[0]).Length;

            // The bytes of the image before, or null while they aren't read.
            byte[] previous = null;

            for (int i = 1; i < images.Count - 1; i++)
            {
                long length = new FileInfo(images[i]).Length;
                byte[] current = null;

                // Read the bytes only when the lengths match, to skip reading most images.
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
        /// Returns whether any image has a pixel that isn't fully opaque, or null when the user cancels.
        /// </summary>
        /// <remarks>
        /// An image saved without an alpha channel counts as opaque without a check of its pixels.
        /// TGA, TIFF and EXR decode in ffmpeg only when the first image's pixel format has alpha, because a sequence from one export shares its format.
        /// Throws <see cref="InvalidDataException"/> when an image can't be read.
        /// </remarks>
        public static bool? FindAlpha(string ffmpegPath, string ffprobePath, IReadOnlyList<string> images)
        {
            if (IsUnityImage(images[0]))
                return FindAlphaInUnity(images);

            FfmpegProbe first = ProbeImage(ffprobePath, images[0]);
            if (!first.hasAlpha)
                return false;

            alphaDecodeCount++;
            string listFolder = Path.GetFullPath(Path.Combine(TempFolder, Guid.NewGuid().ToString("N")));

            try
            {
                Directory.CreateDirectory(listFolder);
                string listPath = Path.Combine(listFolder, "images.ffconcat");
                File.WriteAllText(listPath, FfmpegArguments.ConcatList(images));

                // Decode without the color step, as it leaves alpha as it is.
                string Arguments(string outputPath)
                {
                    return FfmpegArguments.DecodeImages(listPath, null, outputPath, FfmpegArguments.HostRules);
                }

                using (FfmpegProcess decode = FfmpegProcess.StartDecoding(ffmpegPath, Arguments))
                {
                    byte[] frame = new byte[first.width * first.height * 4];

                    for (int i = 0; i < images.Count; i++)
                    {
                        string info = $"Checking alpha, image {i + 1} of {images.Count}";
                        float progress = (float)i / images.Count;
                        int read = decode.ReadFrame(frame, () => EditorUtility.DisplayCancelableProgressBar(ProgressTitle, info, progress));
                        if (read < 0)
                            return null;

                        if (read < frame.Length)
                        {
                            decode.CheckExitCode();
                            throw new InvalidDataException($"ffmpeg decoded {i} of the {images.Count} images, and {Path.GetFileName(images[i])} isn't the size of the first.");
                        }

                        // Check the 8-bit alpha, as 0.999 rounds to 255 and plays as opaque.
                        for (int alpha = 3; alpha < frame.Length; alpha += 4)
                        {
                            if (frame[alpha] < 255)
                                return true;
                        }
                    }
                }

                return false;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                FrameVideoFileRetry.DeleteLeftover(listFolder);
            }
        }

        static bool? FindAlphaInUnity(IReadOnlyList<string> images)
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

        /// <summary>
        /// Reads the size of <paramref name="image"/> in pixels. Throws <see cref="InvalidDataException"/> when the image can't be read.
        /// </summary>
        internal static void ReadImageSize(string ffprobePath, string image, out int width, out int height)
        {
            if (!IsUnityImage(image))
            {
                FfmpegProbe probe = ProbeImage(ffprobePath, image);
                width = probe.width;
                height = probe.height;
                return;
            }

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

        /// <summary>
        /// Probes the TGA, TIFF or EXR file at <paramref name="image"/> with ffprobe.
        /// Throws <see cref="InvalidDataException"/> when ffprobe can't read it or name its pixel format.
        /// </summary>
        internal static FfmpegProbe ProbeImage(string ffprobePath, string image)
        {
            string cantRead = $"{image} isn't an image ffmpeg can read. Export it as 8 or 16-bit TGA, TIFF or PNG, or as EXR.";
            FfmpegProbe probe;

            try
            {
                probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(image, FfmpegArguments.HostRules)));
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"{cantRead} {exception.Message}", exception);
            }

            bool hasPixelFormat = !string.IsNullOrEmpty(probe.pixelFormat) && probe.pixelFormat != "unknown";
            if (!hasPixelFormat)
                throw new InvalidDataException(cantRead);

            return probe;
        }

        /// <summary>True for the image types Unity's LoadImage reads: PNG and JPG.</summary>
        internal static bool IsUnityImage(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return extension == ".png" || extension == ".jpg" || extension == ".jpeg";
        }

        /// <summary>Returns .webm for images with alpha, since only VP9 keeps alpha, and .mp4 otherwise.</summary>
        public static string VideoExtension(bool hasAlpha)
        {
            if (hasAlpha)
                return ".webm";

            return ".mp4";
        }

        /// <summary>Returns the asset path of an encoded <paramref name="video"/>, or null.</summary>
        /// <remarks>Returns null when it wasn't encoded, or no longer imports as a frame video.</remarks>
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
            return KindOf(extensionA) == KindOf(extensionB);
        }

        /// <summary>Returns one extension for each image type: .jpeg is .jpg, and .tiff is .tif.</summary>
        static string KindOf(string extension)
        {
            switch (extension)
            {
                case ".jpeg":
                    return ".jpg";
                case ".tiff":
                    return ".tif";
                default:
                    return extension;
            }
        }
    }
}
