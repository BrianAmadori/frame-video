using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Plays the images an encoded frame video came from beside the baked frame video, which is what the game shows,
    /// so the author can check the encode before moving the images to the trash.
    /// One scrub bar, Play button and frame steps drive both sides. The A/B toggle shows one side at a time, larger, to flick between them.
    /// Open it from the frame video's inspector with Review Against Source Images, or after an image folder's encode.
    /// </summary>
    public class FrameVideoEncodeReviewWindow : EditorWindow
    {
        const float ToolbarHeight = 22;
        const float LabelHeight = 18;
        const float FooterHeight = 56;

        [SerializeField] FrameVideo videoValue;

        /// <summary>The GUID of the video file under review, which loads its frame video again after an import replaced it.</summary>
        [SerializeField] string videoGuid;

        [SerializeField] int frame;
        [SerializeField] bool showsOneSide;
        [SerializeField] bool showsImages = true;

        List<string> images = new List<string>();
        long imageBytes;
        long videoBytes;
        Texture2D imageTexture;
        int imageTextureFrame = -1;
        Texture2D videoTexture;
        int videoTextureFrame = -1;
        string videoTextureStreamPath;
        FrameVideoReader reader;

        bool isPlaying;
        double playStartTime;
        int playStartFrame;

        /// <summary>The frame video under review.</summary>
        public FrameVideo reviewedVideo => video;

        /// <summary>The frame video under review, loaded again from its video file when an import of that file replaced it.</summary>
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

        /// <summary>The asset path of the image folder the frame video was encoded from, or null when that folder is gone.</summary>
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

        /// <summary>The number of frames both sides have: the baked frames, or the images when there are fewer.</summary>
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
            window.Refresh();
            window.Show();
            return window;
        }

        /// <summary>The full path of the image at <paramref name="index"/>, in the order the encode used, or null past the last one.</summary>
        public string ImagePathAt(int index)
        {
            bool isInRange = index >= 0 && index < images.Count;
            if (!isInRange)
                return null;

            return images[index];
        }

        /// <summary>Returns the image of frame <paramref name="index"/>, decoded, or null when it can't be read. The window owns the texture.</summary>
        public Texture2D ImageAt(int index)
        {
            if (imageTextureFrame == index)
                return imageTexture;

            string path = ImagePathAt(index);
            if (path == null)
                return null;

            if (imageTexture == null)
                imageTexture = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            imageTextureFrame = -1;
            if (!imageTexture.LoadImage(File.ReadAllBytes(path)))
                return null;

            imageTextureFrame = index;
            return imageTexture;
        }

        /// <summary>
        /// Returns frame <paramref name="index"/> of the frame video, read from its stream as a surface reads it, or null when it can't be read.
        /// The texture holds the whole padded frame. The window owns it.
        /// </summary>
        public Texture2D VideoFrameAt(int index)
        {
            // A new encode writes the new frames to a new stream file, so the path tells when the cached frame is out of date.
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
            imageBytes = 0;
            videoBytes = 0;

            if (folder != null)
            {
                images = FrameVideoSources.ListImages(folder);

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

            Rect viewArea = new Rect(0, ToolbarHeight, position.width, position.height - ToolbarHeight - FooterHeight);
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

            DrawFooter(new Rect(0, position.height - FooterHeight, position.width, FooterHeight));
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

            // The padded frame shows only its content, as a surface crops it.
            Rect content = new Rect(0, 0, (float)video.contentWidth / video.width, (float)video.contentHeight / video.height);
            GUI.DrawTextureWithTexCoords(FitRect(picture, video.contentWidth, video.contentHeight), videoFrame, content);
        }

        void DrawFooter(Rect area)
        {
            GUILayout.BeginArea(area);

            string videoName = Path.GetFileName(AssetDatabase.GetAssetPath(video));
            EditorGUILayout.LabelField($"{images.Count} images, {Megabytes(imageBytes)} MB. Encoded video {videoName}, {Megabytes(videoBytes)} MB at quality (CRF) {video.encodeQuality}.");

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Keep PNGs"))
                    Close();

                if (GUILayout.Button("Move PNGs to Trash"))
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
        /// Moves the reviewed images to the trash, after the user confirms: the whole folder when it holds nothing else,
        /// otherwise only the images, so the folder's other assets stay.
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
        /// Counts the assets in the folder at <paramref name="folder"/> that aren't its images: files and folders Unity imports,
        /// so hidden files, names that start with a dot or end with ~, and .meta files don't count.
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

        /// <summary>Encodes the images again one CRF step better, re-bakes, and shows the new frames.</summary>
        void EncodeAgain()
        {
            StopPlaying();

            FrameVideo encoded = FrameVideoImageEncoder.EncodeAndBake(folderPath, video.encodeFrameRate, video.encodeQuality - 1, video.encodeExposure, video);
            if (encoded != null)
                video = encoded;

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
