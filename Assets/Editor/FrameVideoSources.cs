using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Video;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds and makes the frame videos baked from a source: a video file, which is any file Unity imports as a <see cref="VideoClip"/>,
    /// or a folder of PNG or JPG images.
    /// </summary>
    public static class FrameVideoSources
    {
        /// <summary>The suffix of a frame video's asset name: <c>Embers.mp4</c> makes <c>Embers_FrameVideo.asset</c>.</summary>
        const string AssetSuffix = "_FrameVideo.asset";

        /// <summary>True when the asset at <paramref name="assetPath"/> is a file Unity imports as a video clip.</summary>
        public static bool IsVideoFile(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            return AssetDatabase.GetMainAssetTypeAtPath(assetPath) == typeof(VideoClip);
        }

        /// <summary>True when <paramref name="assetPath"/> is a folder that holds at least one PNG or JPG image.</summary>
        public static bool IsImageFolder(string assetPath)
        {
            bool isFolder = !string.IsNullOrEmpty(assetPath) && AssetDatabase.IsValidFolder(assetPath);
            if (!isFolder)
                return false;

            return FrameVideoBaker.ListImages(assetPath).Count > 0;
        }

        /// <summary>True when a frame video can bake from the asset at <paramref name="assetPath"/>: a video file or a folder of images.</summary>
        public static bool IsSource(string assetPath)
        {
            return IsVideoFile(assetPath) || IsImageFolder(assetPath);
        }

        /// <summary>
        /// Returns the full file system path of the asset or folder at <paramref name="assetPath"/>, inside a package too.
        /// </summary>
        public static string PhysicalPath(string assetPath)
        {
            return Path.GetFullPath(FileUtil.GetPhysicalPath(assetPath));
        }

        /// <summary>
        /// Returns every frame video asset in the project and its packages, ordered by asset path.
        /// </summary>
        public static List<FrameVideo> FindAll()
        {
            string[] guids = AssetDatabase.FindAssets("t:" + nameof(FrameVideo));
            List<string> paths = new List<string>(guids.Length);

            for (int i = 0; i < guids.Length; i++)
            {
                paths.Add(AssetDatabase.GUIDToAssetPath(guids[i]));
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
        /// Returns the first frame video, by asset path, baked from the source at <paramref name="sourcePath"/>, or null when there is none.
        /// </summary>
        public static FrameVideo FindBySource(string sourcePath)
        {
            string sourceGuid = AssetDatabase.AssetPathToGUID(sourcePath);
            List<FrameVideo> videos = FindAll();

            for (int i = 0; i < videos.Count; i++)
            {
                if (videos[i].sourceGuid == sourceGuid)
                    return videos[i];
            }

            return null;
        }

        /// <summary>
        /// Makes a new frame video asset beside the source at <paramref name="sourcePath"/>, named &lt;Source&gt;_FrameVideo.asset,
        /// with a number added when that name is taken. A video file's frame video keeps the video's own frame rate.
        /// Doesn't bake it.
        /// </summary>
        public static FrameVideo Create(string sourcePath)
        {
            bool isVideoFile = IsVideoFile(sourcePath);

            // A folder keeps its whole name, which may hold dots. A video file drops its extension.
            string sourceName = Path.GetFileName(sourcePath);
            if (isVideoFile)
                sourceName = Path.GetFileNameWithoutExtension(sourcePath);

            string parent = Path.GetDirectoryName(sourcePath).Replace('\\', '/');
            string assetPath = AssetDatabase.GenerateUniqueAssetPath($"{parent}/{sourceName}{AssetSuffix}");

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.sourceGuid = AssetDatabase.AssetPathToGUID(sourcePath);
            if (isVideoFile)
                video.frameRate = 0;

            AssetDatabase.CreateAsset(video, assetPath);
            return video;
        }

        /// <summary>
        /// Returns the frame video baked from the source at <paramref name="sourcePath"/>.
        /// When there is none, makes one beside the source and bakes it.
        /// A canceled or failed bake still returns the new frame video, unbaked, as Assets > Create > Frame Video leaves it.
        /// </summary>
        public static FrameVideo FindOrCreate(string sourcePath)
        {
            FrameVideo existing = FindBySource(sourcePath);
            if (existing != null)
                return existing;

            FrameVideo created = Create(sourcePath);
            FrameVideoBaker.Bake(created);
            return created;
        }

        /// <summary>
        /// Returns the asset path of the source, a video file or a folder, among <paramref name="objects"/>, or null when none is one.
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
