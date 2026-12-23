using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Plays the images of an image folder beside the frame video that was encoded from them, as the game shows it,
    /// so the author can check the encode before moving the images to the trash.
    /// One scrub bar, Play button and frame steps drive both sides. The A/B toggle shows one side at a time, larger, to flick between them.
    /// Unity decodes PNG and JPG images, and ffmpeg decodes TGA, TIFF and EXR. EXR images go through the encode's color step at the draft exposure,
    /// so the author sees what clips and can encode again at another exposure.
    /// Opens from the frame video's inspector with Review Against Source Images, or after an image folder's encode.
    /// </summary>
    public class FrameVideoEncodeReviewWindow : EditorWindow
    {
        const float ToolbarHeight = 22;
        const float LabelHeight = 18;
        const float FooterHeight = 56;

        /// <summary>The footer's height with the exposure row of EXR images.</summary>
        const float LinearFooterHeight = 78;

        /// <summary>The folder where ffmpeg decodes TGA, TIFF and EXR images. It also holds the sRGB table for EXR.</summary>
        const string DecodeFolder = "Library/FrameVideoEncode/Review";

        [SerializeField] FrameVideo videoValue;

        /// <summary>The GUID of the video file under review, which finds its frame video again after an import replaces it.</summary>
        [SerializeField] string videoGuid;

        [SerializeField] int frame;
        [SerializeField] bool showsOneSide;
        [SerializeField] bool showsImages = true;

        /// <summary>The exposure that EXR images show at, to preview an encode at it. It starts at the video's own exposure.</summary>
        [SerializeField] float exposureDraftValue;

        List<string> images = new List<string>();
        long imageBytes;
        long videoBytes;
        Texture2D imageTexture;
        int imageTextureFrame = -1;
        float imageTextureExposure;
        bool isLinear;
        Texture2D videoTexture;
        int videoTextureFrame = -1;
        string videoTextureStreamPath;
        FrameVideoReader reader;

        bool isPlaying;
        double playStartTime;
        int playStartFrame;

        /// <summary>The frame video under review.</summary>
        public FrameVideo reviewedVideo => video;

        /// <summary>The exposure that EXR images show at, in stops. Setting it shows the images again at the new exposure. Other images ignore it.</summary>
        public float exposureDraft
        {
            get => exposureDraftValue;
            set
            {
                exposureDraftValue = Mathf.Clamp(value, -FrameVideoImageEncoder.MaxExposure, FrameVideoImageEncoder.MaxExposure);
                Repaint();
            }
        }

        /// <summary>The frame video under review, loaded again from its video file after an import of that file replaced it.</summary>
        FrameVideo video
        {
            get
            {
                bool isReplaced = videoValue == null && !string.IsNullOrEmpty(videoGuid);
                if (isReplaced)
                    videoValue = AssetDatabase.LoadAssetAtPath<FrameVideo>(AssetDatabase.GUIDToAssetPath(videoGuid));

                return videoValue;
            }
            set
            {
                videoValue = value;
                videoGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(value));
            }
        }

        /// <summary>The asset path of the image folder that the frame video was encoded from, or null when that folder is gone.</summary>
        public string folderPath
        {
            get
            {
                if (video == null)
                    return null;

                string path = AssetDatabase.GUIDToAssetPath(video.encodedFromGuid);
                if (!AssetDatabase.IsValidFolder(path))
                    return null;

                return path;
            }
        }

        /// <summary>How many frames both sides have, which is the baked frames or the images, whichever are fewer.</summary>
        public int frameCount
        {
            get
            {
                if (video == null)
                    return 0;

                return Mathf.Min(images.Count, video.frameCount);
            }
        }

        /// <summary>
        /// Opens a review of <paramref name="video"/> against the image folder it was encoded from.
        /// Returns null, and opens nothing, when the frame video isn't baked or its image folder is gone.
        /// </summary>
        public static FrameVideoEncodeReviewWindow Open(FrameVideo video)
        {
            bool canReview = video != null && video.isBaked && AssetDatabase.IsValidFolder(AssetDatabase.GUIDToAssetPath(video.encodedFromGuid));
            if (!canReview)
                return null;

            FrameVideoEncodeReviewWindow window = GetWindow<FrameVideoEncodeReviewWindow>("Encode Review");
            window.video = video;
            window.frame = 0;
            window.exposureDraftValue = video.encodeExposure;
            window.Refresh();
            window.Show();
            return window;
        }

        /// <summary>Returns the full path of the image at <paramref name="index"/>, in the encode's order, or null when the index is out of range.</summary>
        public string ImagePathAt(int index)
        {
            bool isInRange = index >= 0 && index < images.Count;
            if (!isInRange)
                return null;

            return images[index];
        }

        /// <summary>
        /// Returns the decoded image of frame <paramref name="index"/>, or null when it can't be read. The window owns the texture.
        /// An EXR image shows at <see cref="exposureDraft"/>.
        /// </summary>
        public Texture2D ImageAt(int index)
        {
            bool isCurrent = imageTextureFrame == index && (!isLinear || imageTextureExposure == exposureDraftValue);
            if (isCurrent)
                return imageTexture;

            string path = ImagePathAt(index);
            if (path == null)
                return null;

            if (imageTexture == null)
                imageTexture = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            imageTextureFrame = -1;
            if (FrameVideoImageEncoder.IsUnityImage(path))
            {
                if (!imageTexture.LoadImage(File.ReadAllBytes(path)))
                    return null;
            }
            else if (!DecodeWithFfmpeg(path))
            {
                return null;
            }

            imageTextureFrame = index;
            imageTextureExposure = exposureDraftValue;
            return imageTexture;
        }

        /// <summary>
        /// Decodes the TGA, TIFF or EXR image at <paramref name="path"/> into the image texture with one ffmpeg run. Returns false when it can't.
        /// An EXR goes through the encode's color step at <see cref="exposureDraft"/>. A failed probe, file write or decode logs why.
        /// </summary>
        bool DecodeWithFfmpeg(string path)
        {
            if (!FrameVideoFfmpeg.TryFind(out string ffmpegPath, out string ffprobePath, out FrameVideoFfmpeg.Location _))
                return false;

            try
            {
                FfmpegProbe probe = FrameVideoImageEncoder.ProbeImage(ffprobePath, path);
                int width = probe.width;
                int height = probe.height;

                string decodeFolder = Path.GetFullPath(DecodeFolder);
                Directory.CreateDirectory(decodeFolder);
                string listPath = Path.Combine(decodeFolder, "image.ffconcat");
                File.WriteAllText(listPath, FfmpegArguments.ConcatList(new[] { path }));

                LinearToSrgb color = null;
                if (isLinear)
                {
                    string table = Path.Combine(decodeFolder, SrgbCube.FileName);
                    if (!File.Exists(table))
                        File.WriteAllText(table, SrgbCube.Text());

                    // Divide the color by alpha in an image with alpha, as the encode does, because EXR stores color premultiplied.
                    color = new LinearToSrgb { exposure = exposureDraftValue, unpremultiplies = probe.hasAlpha };
                }

                string Arguments(string outputPath)
                {
                    return FfmpegArguments.DecodeImages(listPath, color, outputPath, FfmpegArguments.HostRules);
                }

                byte[] pixels = new byte[width * height * 4];
                using (FfmpegProcess decode = FfmpegProcess.StartDecoding(ffmpegPath, Arguments, decodeFolder))
                {
                    if (decode.ReadFrame(pixels, () => false) < pixels.Length)
                    {
                        decode.CheckExitCode();
                        return false;
                    }
                }

                imageTexture.Reinitialize(width, height, TextureFormat.RGBA32, false);
                imageTexture.LoadRawTextureData(pixels);
                imageTexture.Apply(false);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException)
            {
                Debug.LogWarning($"{Path.GetFileName(path)} couldn't be shown: {exception.Message}", video);
                return false;
            }
        }

        /// <summary>
        /// Returns frame <paramref name="index"/> of the frame video, read from its stream file as a surface reads it, or null when it can't be read.
        /// The texture holds the whole padded frame. The window owns it.
        /// </summary>
        public Texture2D VideoFrameAt(int index)
        {
            // Compare the stream path too, because a new encode writes its frames to a new stream file.
            string streamPath = video.streamPath;
            bool isCurrent = videoTextureFrame == index && videoTextureStreamPath == streamPath && videoTexture != null;
            if (isCurrent)
                return videoTexture;

            if (reader == null)
                reader = new FrameVideoReader();

            byte[] pixels = reader.Take(video, index);
            if (pixels == null)
                return null;

            bool fits = videoTexture != null && videoTexture.width == video.width && videoTexture.height == video.height && videoTexture.format == video.textureFormat;
            if (!fits)
            {
                DestroyImmediate(videoTexture);
                videoTexture = new Texture2D(video.width, video.height, video.textureFormat, false, false) { hideFlags = HideFlags.HideAndDontSave };
            }

            videoTexture.filterMode = video.filterMode;
            videoTexture.LoadRawTextureData(pixels);
            videoTexture.Apply(false);
            videoTextureFrame = index;
            videoTextureStreamPath = streamPath;
            return videoTexture;
        }

        void OnEnable()
        {
            Refresh();
        }

        void OnDisable()
        {
            StopPlaying();
            reader?.Dispose();
            reader = null;
            DestroyImmediate(imageTexture);
            DestroyImmediate(videoTexture);
        }

        /// <summary>Reads the image list again and drops the cached frames, as after a new encode.</summary>
        void Refresh()
        {
            string folder = folderPath;
            images = new List<string>();
            isLinear = false;
            imageBytes = 0;
            videoBytes = 0;

            if (folder != null)
            {
                images = FrameVideoSources.ListImages(folder);
                isLinear = FrameVideoSources.ImageColorOf(images) == ImageColor.Linear;

                for (int i = 0; i < images.Count; i++)
                {
                    imageBytes += new FileInfo(images[i]).Length;
                }

                videoBytes = FileSize(FrameVideoSources.PhysicalPath(AssetDatabase.GetAssetPath(video)));
            }

            imageTextureFrame = -1;
            videoTextureFrame = -1;
            frame = Mathf.Clamp(frame, 0, Mathf.Max(0, frameCount - 1));
            Repaint();
        }

        void OnGUI()
        {
            if (video == null || folderPath == null)
            {
                EditorGUILayout.HelpBox("Nothing to review: the frame video or the image folder it was encoded from is gone.", MessageType.Info);
                return;
            }

            DrawToolbar();

            float footerHeight = isLinear ? LinearFooterHeight : FooterHeight;
            Rect viewArea = new Rect(0, ToolbarHeight, position.width, position.height - ToolbarHeight - footerHeight);
            if (showsOneSide)
            {
                DrawSide(viewArea, showsImages);
            }
            else
            {
                float half = viewArea.width / 2;
                DrawSide(new Rect(viewArea.x, viewArea.y, half, viewArea.height), true);
                DrawSide(new Rect(viewArea.x + half, viewArea.y, half, viewArea.height), false);
            }

            DrawFooter(new Rect(0, position.height - footerHeight, position.width, footerHeight));
        }

        void DrawToolbar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                string playLabel = "Play";
                if (isPlaying)
                    playLabel = "Pause";

                if (GUILayout.Button(playLabel, EditorStyles.toolbarButton, GUILayout.Width(50)))
                    TogglePlaying();

                if (GUILayout.Button("<", EditorStyles.toolbarButton, GUILayout.Width(24)))
                    StepTo(frame - 1);

                int scrubbed = EditorGUILayout.IntSlider(frame, 0, Mathf.Max(0, frameCount - 1));
                if (scrubbed != frame)
                    StepTo(scrubbed);

                if (GUILayout.Button(">", EditorStyles.toolbarButton, GUILayout.Width(24)))
                    StepTo(frame + 1);

                showsOneSide = GUILayout.Toggle(showsOneSide, "A/B", EditorStyles.toolbarButton, GUILayout.Width(40));

                if (showsOneSide)
                {
                    string side = "Showing: Frame Video";
                    if (showsImages)
                        side = "Showing: Images";

                    if (GUILayout.Button(side, EditorStyles.toolbarButton, GUILayout.Width(150)))
                        showsImages = !showsImages;
                }
            }
        }

        void DrawSide(Rect area, bool isImages)
        {
            string label = $"Frame video, as the game shows it ({video.textureFormat})";
            if (isImages)
                label = $"Images: {Path.GetFileName(ImagePathAt(frame))}";

            GUI.Label(new Rect(area.x + 4, area.y, area.width - 8, LabelHeight), label, EditorStyles.boldLabel);
            Rect picture = new Rect(area.x + 4, area.y + LabelHeight, area.width - 8, area.height - LabelHeight - 4);

            if (isImages)
            {
                Texture2D image = ImageAt(frame);
                if (image != null)
                    GUI.DrawTexture(FitRect(picture, image.width, image.height), image, ScaleMode.StretchToFill);

                return;
            }

            Texture2D videoFrame = VideoFrameAt(frame);
            if (videoFrame == null)
            {
                EditorGUI.HelpBox(picture, "The frame video's stream file can't be read. Reimport its video file.", MessageType.Warning);
                return;
            }

            // Show only the content of the padded frame, as a surface crops it.
            Rect content = new Rect(0, 0, (float)video.contentWidth / video.width, (float)video.contentHeight / video.height);
            GUI.DrawTextureWithTexCoords(FitRect(picture, video.contentWidth, video.contentHeight), videoFrame, content);
        }

        void DrawFooter(Rect area)
        {
            GUILayout.BeginArea(area);

            string videoName = Path.GetFileName(AssetDatabase.GetAssetPath(video));
            string encodedAt = $"quality (CRF) {video.encodeQuality}";
            if (isLinear)
                encodedAt += $" and exposure {video.encodeExposure:0.##}";

            EditorGUILayout.LabelField($"{images.Count} images, {Megabytes(imageBytes)} MB. Encoded video {videoName}, {Megabytes(videoBytes)} MB at {encodedAt}.");

            if (isLinear)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUIContent label = new GUIContent("Exposure", "Stops of light added before the EXR images become 8-bit color. The images side shows it now, "
                                                                  + "and the frame video once it is encoded again at it.");
                    float exposure = EditorGUILayout.Slider(label, exposureDraftValue, -FrameVideoImageEncoder.MaxExposure, FrameVideoImageEncoder.MaxExposure);
                    if (exposure != exposureDraftValue)
                        exposureDraft = exposure;

                    using (new EditorGUI.DisabledScope(exposureDraftValue == video.encodeExposure))
                    {
                        if (GUILayout.Button("Encode Again at This Exposure", GUILayout.Width(210)))
                        {
                            EncodeAgainAtDraftExposure();
                            GUIUtility.ExitGUI();
                        }
                    }
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Keep Images"))
                    Close();

                if (GUILayout.Button("Move Images to Trash"))
                {
                    MoveImagesToTrash();
                    GUIUtility.ExitGUI();
                }

                using (new EditorGUI.DisabledScope(video.encodeQuality <= 0))
                {
                    if (GUILayout.Button("Encode Again at Higher Quality"))
                    {
                        EncodeAgain();
                        GUIUtility.ExitGUI();
                    }
                }
            }

            GUILayout.EndArea();
        }

        /// <summary>
        /// Moves the reviewed images to the trash once the user confirms, then closes the window.
        /// Moves the whole folder when it holds nothing else, or else only the images, so the folder's other assets stay.
        /// </summary>
        void MoveImagesToTrash()
        {
            string folder = folderPath;
            int otherEntryCount = CountOtherEntries(folder);

            string message = $"Move {folder} to the trash? It holds {images.Count} images, {Megabytes(imageBytes)} MB. ";
            if (otherEntryCount > 0)
                message = $"Move the {images.Count} images of {folder}, {Megabytes(imageBytes)} MB, to the trash? "
                          + $"The folder stays, with the {otherEntryCount} other files and folders it holds. ";

            message += "The frame video keeps baking from its encoded video.";
            if (!EditorUtility.DisplayDialog("Move images to trash", message, "Move to Trash", "Cancel"))
                return;

            StopPlaying();

            if (otherEntryCount == 0)
            {
                AssetDatabase.MoveAssetToTrash(folder);
            }
            else
            {
                string[] imageAssets = new string[images.Count];

                for (int i = 0; i < images.Count; i++)
                {
                    imageAssets[i] = $"{folder}/{Path.GetFileName(images[i])}";
                }

                List<string> failed = new List<string>();
                if (!AssetDatabase.MoveAssetsToTrash(imageAssets, failed))
                    Debug.LogWarning($"{failed.Count} images of {folder} couldn't move to the trash: {string.Join(", ", failed)}", video);
            }

            Close();
        }

        /// <summary>
        /// Counts the files and folders in <paramref name="folder"/> that Unity imports and that aren't images.
        /// Hidden files, names that start with a dot or end with ~, and .meta files don't count.
        /// </summary>
        static int CountOtherEntries(string folder)
        {
            string[] entries = Directory.GetFileSystemEntries(FrameVideoSources.PhysicalPath(folder));
            int count = 0;

            for (int i = 0; i < entries.Length; i++)
            {
                string name = Path.GetFileName(entries[i]);
                bool isHidden = name.StartsWith(".") || name.EndsWith("~") || (File.GetAttributes(entries[i]) & FileAttributes.Hidden) != 0;
                bool isImage = File.Exists(entries[i]) && FrameVideoSources.IsImageFile(entries[i]);
                bool isMeta = name.EndsWith(".meta", System.StringComparison.OrdinalIgnoreCase);

                bool isOther = !isHidden && !isImage && !isMeta;
                if (isOther)
                    count++;
            }

            return count;
        }

        /// <summary>Encodes the images again one CRF step better at the video's exposure, bakes again, and shows the new frames.</summary>
        void EncodeAgain()
        {
            EncodeAgainAt(video.encodeQuality - 1, video.encodeExposure);
        }

        /// <summary>Encodes the images again at <see cref="exposureDraft"/> and the video's quality, bakes again, and shows the new frames.</summary>
        public void EncodeAgainAtDraftExposure()
        {
            EncodeAgainAt(video.encodeQuality, exposureDraftValue);
        }

        void EncodeAgainAt(int quality, float exposure)
        {
            StopPlaying();

            FrameVideo encoded = FrameVideoImageEncoder.EncodeAndBake(folderPath, video.encodeFrameRate, quality, exposure, video);
            if (encoded != null)
                video = encoded;

            // Set the draft to the video's exposure, which is still the earlier one when the encode failed or was canceled.
            exposureDraftValue = video.encodeExposure;
            Refresh();
        }

        void StepTo(int target)
        {
            StopPlaying();
            frame = Mathf.Clamp(target, 0, Mathf.Max(0, frameCount - 1));
            Repaint();
        }

        void TogglePlaying()
        {
            if (isPlaying)
            {
                StopPlaying();
                return;
            }

            isPlaying = true;
            playStartTime = EditorApplication.timeSinceStartup;
            playStartFrame = frame;
            EditorApplication.update += AdvanceWhilePlaying;
        }

        void StopPlaying()
        {
            isPlaying = false;
            EditorApplication.update -= AdvanceWhilePlaying;
        }

        void AdvanceWhilePlaying()
        {
            int count = frameCount;
            if (count == 0)
            {
                StopPlaying();
                return;
            }

            double elapsed = EditorApplication.timeSinceStartup - playStartTime;
            int next = (playStartFrame + (int)(elapsed * video.framesPerSecond)) % count;
            if (next == frame)
                return;

            frame = next;
            Repaint();
        }

        /// <summary>Returns the largest rectangle inside <paramref name="area"/> with the picture's aspect, centered.</summary>
        static Rect FitRect(Rect area, int pictureWidth, int pictureHeight)
        {
            float scale = Mathf.Min(area.width / pictureWidth, area.height / pictureHeight);
            float width = pictureWidth * scale;
            float height = pictureHeight * scale;
            return new Rect(area.x + (area.width - width) / 2, area.y + (area.height - height) / 2, width, height);
        }

        static long FileSize(string path)
        {
            if (!File.Exists(path))
                return 0;

            return new FileInfo(path).Length;
        }

        static string Megabytes(long bytes)
        {
            return (bytes / 1024.0 / 1024.0).ToString("0.0");
        }
    }
}
