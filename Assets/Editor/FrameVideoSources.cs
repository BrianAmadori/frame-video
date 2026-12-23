using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds and makes the frame videos of a source, a video file or an image folder.
    /// </summary>
    /// <remarks>
    /// A frame video is the main object of a video file once <see cref="FrameVideoImporter"/> imports it.
    /// A video file is any file with an extension that <see cref="FrameVideoImporter"/> takes.
    /// An image folder is first encoded into a video file beside it.
    /// </remarks>
    public static class FrameVideoSources
    {
        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".tga", ".tif", ".tiff", ".exr" };

        /// <summary>The file extensions, with the dot, that <see cref="FrameVideoImporter"/> takes, read from its importer attribute.</summary>
        static readonly string[] VideoExtensions = WithDots(FrameVideoImporter.DefaultExtensions, FrameVideoImporter.OverrideExtensions);

        /// <summary>
        /// True when the asset at <paramref name="assetPath"/> is a file with an extension that <see cref="FrameVideoImporter"/> takes.
        /// </summary>
        /// <remarks>
        /// A GIF counts too. So does a video that Unity fails to import, such as one under 48x48 pixels on Windows, because ffmpeg decodes it for the bake.
        /// </remarks>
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

        static string[] WithDots(string[] first, string[] second)
        {
            List<string> extensions = new List<string>(first.Length + second.Length);

            foreach (string extension in first)
                extensions.Add("." + extension);

            foreach (string extension in second)
                extensions.Add("." + extension);

            return extensions.ToArray();
        }

        /// <summary>True when <paramref name="assetPath"/> is a folder that holds at least one image file.</summary>
        public static bool IsImageFolder(string assetPath)
        {
            bool isFolder = !string.IsNullOrEmpty(assetPath) && AssetDatabase.IsValidFolder(assetPath);
            if (!isFolder)
                return false;

            return ListImages(assetPath).Count > 0;
        }

        /// <summary>True when a frame video can come from the asset at <paramref name="assetPath"/>, a video file or an image folder.</summary>
        public static bool IsSource(string assetPath)
        {
            return IsVideoFile(assetPath) || IsImageFolder(assetPath);
        }

        /// <summary>True when <paramref name="path"/> names a PNG, JPG, TGA, TIFF or EXR file, the images that an image folder holds.</summary>
        public static bool IsImageFile(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(ImageExtensions, extension) >= 0;
        }

        /// <summary>
        /// Lists the image files of the folder at <paramref name="folderPath"/>, in natural order, as full paths.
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
        /// Returns <see cref="ImageColor.Linear"/> when the first of <paramref name="images"/> is an EXR, and <see cref="ImageColor.Srgb"/> otherwise.
        /// </summary>
        public static ImageColor ImageColorOf(IReadOnlyList<string> images)
        {
            if (images.Count == 0)
                return ImageColor.Srgb;

            // Check only the extension, as only EXR images hold linear floats.
            bool isExr = string.Equals(Path.GetExtension(images[0]), ".exr", StringComparison.OrdinalIgnoreCase);
            if (isExr)
                return ImageColor.Linear;

            return ImageColor.Srgb;
        }

        /// <summary>
        /// Returns the full file system path of the asset or folder at <paramref name="assetPath"/>, packages included.
        /// </summary>
        public static string PhysicalPath(string assetPath)
        {
            return Path.GetFullPath(FileUtil.GetPhysicalPath(assetPath));
        }

        /// <summary>
        /// Returns, by asset path, the frame video of every video file that <see cref="FrameVideoImporter"/> imports, packages included.
        /// </summary>
        public static List<FrameVideo> FindAll()
        {
            string[] guids = AssetDatabase.FindAssets("t:" + nameof(FrameVideo));
            List<string> paths = new List<string>(guids.Length);

            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (FrameVideoImporter.IsImportedBy(path))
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
        /// Returns the first frame video, by asset path, that was encoded from <paramref name="folderPath"/>, or null when there is none.
        /// </summary>
        public static FrameVideo FindEncodedFrom(string folderPath)
        {
            string folderGuid = AssetDatabase.AssetPathToGUID(folderPath);
            if (string.IsNullOrEmpty(folderGuid))
                return null;

            List<FrameVideo> videos = FindAll();

            for (int i = 0; i < videos.Count; i++)
            {
                if (videos[i].encodedFromGuid == folderGuid)
                    return videos[i];
            }

            return null;
        }

        /// <summary>
        /// Hands <paramref name="onReady"/> the frame video of the source at <paramref name="sourcePath"/>, and makes it when needed.
        /// </summary>
        /// <remarks>
        /// A video file is its own frame video. Its importer is set to <see cref="FrameVideoImporter"/> when needed, and it bakes at once unless it's baked.
        /// An image folder without an encoded frame video opens <see cref="FrameVideoEncodeWizard"/>,
        /// which calls <paramref name="onReady"/> once the encode and the bake are done.
        /// A canceled or failed bake still hands over the frame video, unbaked. A canceled wizard never calls <paramref name="onReady"/>.
        /// </remarks>
        public static void FindOrCreate(string sourcePath, Action<FrameVideo> onReady)
        {
            if (AssetDatabase.IsValidFolder(sourcePath))
            {
                FrameVideo encoded = FindEncodedFrom(sourcePath);
                if (encoded != null)
                    onReady(encoded);
                else
                    FrameVideoEncodeWizard.Open(sourcePath, onReady);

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
        /// Returns the asset path of the first source among <paramref name="objects"/>, or null when there is none.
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
