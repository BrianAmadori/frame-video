using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds and makes the frame videos baked from a source. A frame video bakes from a video file, which is any file with an extension
    /// Unity's video importer takes. A folder of PNG or JPG images counts as a source too: it is first encoded into a video beside it.
    /// </summary>
    public static class FrameVideoSources
    {
        /// <summary>The suffix of a frame video's asset name: <c>Embers.mp4</c> makes <c>Embers_FrameVideo.asset</c>.</summary>
        const string AssetSuffix = "_FrameVideo.asset";

        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg" };

        /// <summary>The file extensions Unity's video importer takes.</summary>
        static readonly string[] VideoExtensions = { ".asf", ".avi", ".dv", ".m4v", ".mov", ".mp4", ".mpg", ".mpeg", ".ogv", ".vp8", ".webm", ".wmv" };

        /// <summary>
        /// True when the asset at <paramref name="assetPath"/> is a video file: a file whose extension Unity's video importer takes.
        /// A video Unity fails to import counts too, such as one under 48x48 pixels on Windows, since ffmpeg decodes it for the bake.
        /// </summary>
        public static bool IsVideoFile(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            string extension = Path.GetExtension(assetPath).ToLowerInvariant();
            bool hasVideoExtension = Array.IndexOf(VideoExtensions, extension) >= 0;
            if (!hasVideoExtension)
                return false;

            return File.Exists(PhysicalPath(assetPath));
        }

        /// <summary>True when <paramref name="assetPath"/> is a folder that holds at least one PNG or JPG image.</summary>
        public static bool IsImageFolder(string assetPath)
        {
            bool isFolder = !string.IsNullOrEmpty(assetPath) && AssetDatabase.IsValidFolder(assetPath);
            if (!isFolder)
                return false;

            return ListImages(assetPath).Count > 0;
        }

        /// <summary>
        /// True when a frame video can come from the asset at <paramref name="assetPath"/>: a video file, or a folder of images to encode first.
        /// </summary>
        public static bool IsSource(string assetPath)
        {
            return IsVideoFile(assetPath) || IsImageFolder(assetPath);
        }

        /// <summary>True when <paramref name="path"/> names a PNG or JPG file, the images an image folder holds.</summary>
        public static bool IsImageFile(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(ImageExtensions, extension) >= 0;
        }

        /// <summary>
        /// Lists the PNG and JPG files of the folder at <paramref name="folderPath"/>, in natural order, as full paths.
        /// </summary>
        public static List<string> ListImages(string folderPath)
        {
            List<string> images = new List<string>();
            string fullFolder = PhysicalPath(folderPath);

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

        /// <summary>
        /// Returns the full file system path of the asset or folder at <paramref name="assetPath"/>, inside a package too.
        /// </summary>
        public static string PhysicalPath(string assetPath)
        {
            return Path.GetFullPath(FileUtil.GetPhysicalPath(assetPath));
        }

        /// <summary>
        /// Returns every frame video asset file in the project and its packages, ordered by asset path.
        /// A video file's own frame video, which <see cref="FrameVideoImporter"/> bakes in the file's import, isn't listed.
        /// </summary>
        public static List<FrameVideo> FindAll()
        {
            string[] guids = AssetDatabase.FindAssets("t:" + nameof(FrameVideo));
            List<string> paths = new List<string>(guids.Length);

            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (!FrameVideoImporter.IsImportedBy(path))
                    paths.Add(path);
            }

            paths.Sort(string.CompareOrdinal);

            List<FrameVideo> videos = new List<FrameVideo>(paths.Count);

            for (int i = 0; i < paths.Count; i++)
            {
                FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(paths[i]);
                if (video != null)
                    videos.Add(video);
            }

            return videos;
        }

        /// <summary>
        /// Returns the first frame video that comes from the source at <paramref name="sourcePath"/>: baked from that video file,
        /// or encoded from that image folder. A video file's own frame video comes first, then frame video asset files, each by asset path.
        /// Returns null when there is none.
        /// </summary>
        public static FrameVideo FindBySource(string sourcePath)
        {
            string sourceGuid = AssetDatabase.AssetPathToGUID(sourcePath);
            if (string.IsNullOrEmpty(sourceGuid))
                return null;

            List<FrameVideo> videos = FrameVideoImports.FindAll();
            videos.AddRange(FindAll());

            for (int i = 0; i < videos.Count; i++)
            {
                bool isFromSource = videos[i].sourceGuid == sourceGuid || videos[i].encodedFromGuid == sourceGuid;
                if (isFromSource)
                    return videos[i];
            }

            return null;
        }

        /// <summary>
        /// Makes a new frame video asset beside the video file at <paramref name="videoPath"/>, named &lt;Video&gt;_FrameVideo.asset,
        /// with a number added when that name is taken. It keeps the video's own frame rate. Doesn't bake it.
        /// </summary>
        public static FrameVideo Create(string videoPath)
        {
            string parent = Path.GetDirectoryName(videoPath).Replace('\\', '/');
            string assetPath = AssetDatabase.GenerateUniqueAssetPath($"{parent}/{Path.GetFileNameWithoutExtension(videoPath)}{AssetSuffix}");

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.sourceGuid = AssetDatabase.AssetPathToGUID(videoPath);
            video.frameRate = 0;

            AssetDatabase.CreateAsset(video, assetPath);
            FrameVideoStreams.SyncStreamId(video);
            return video;
        }

        /// <summary>
        /// Hands <paramref name="onReady"/> the frame video that comes from the source at <paramref name="sourcePath"/>.
        /// A video file is its own frame video: its importer is set to <see cref="FrameVideoImporter"/> when needed, and it bakes at once unless it's baked.
        /// An image folder hands over the frame video encoded from it, or opens <see cref="FrameVideoEncodeWizard"/> when there is none,
        /// which calls <paramref name="onReady"/> once the encode and the bake are done.
        /// A canceled or failed bake still hands over the frame video, unbaked. A canceled wizard never calls <paramref name="onReady"/>.
        /// </summary>
        public static void FindOrCreate(string sourcePath, Action<FrameVideo> onReady)
        {
            if (AssetDatabase.IsValidFolder(sourcePath))
            {
                FrameVideo encoded = FindBySource(sourcePath);
                if (encoded != null)
                    onReady(encoded);
                else
                    FrameVideoEncodeWizard.Open(sourcePath, null, onReady);

                return;
            }

            FrameVideo own = AssetDatabase.LoadAssetAtPath<FrameVideo>(sourcePath);
            bool isBaked = FrameVideoImporter.IsImportedBy(sourcePath) && own != null && own.isBaked;
            if (!isBaked)
                own = FrameVideoImports.ImportAndBake(sourcePath, offersFfmpegInstall: true);

            if (own != null)
                onReady(own);
        }

        /// <summary>
        /// Returns the asset path of the source, a video file or an image folder, among <paramref name="objects"/>, or null when none is one.
        /// </summary>
        public static string FindSource(IReadOnlyList<UnityEngine.Object> objects)
        {
            if (objects == null)
                return null;

            for (int i = 0; i < objects.Count; i++)
            {
                string path = AssetDatabase.GetAssetPath(objects[i]);
                if (IsSource(path))
                    return path;
            }

            return null;
        }
    }
}
