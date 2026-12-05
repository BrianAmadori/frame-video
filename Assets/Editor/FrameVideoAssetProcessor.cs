using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Keeps a frame video's stream file beside its asset: moving or renaming the asset moves the stream with it,
    /// and deleting the asset deletes the stream.
    /// </summary>
    class FrameVideoAssetProcessor : AssetModificationProcessor
    {
        static AssetMoveResult OnWillMoveAsset(string sourcePath, string destinationPath)
        {
            string sourceStream = StreamOf(sourcePath);
            if (sourceStream == null)
                return AssetMoveResult.DidNotMove;

            string destinationStream = FrameVideo.StreamAssetPathOf(destinationPath);
            string error = AssetDatabase.MoveAsset(sourceStream, destinationStream);

            if (!string.IsNullOrEmpty(error))
                Debug.LogWarning($"The stream file {sourceStream} didn't move with its frame video to {destinationStream}: {error}");

            return AssetMoveResult.DidNotMove;
        }

        static AssetDeleteResult OnWillDeleteAsset(string assetPath, RemoveAssetOptions options)
        {
            string stream = StreamOf(assetPath);
            if (stream == null)
                return AssetDeleteResult.DidNotDelete;

            bool isPermanent = (options & RemoveAssetOptions.DeleteAssets) != 0;
            if (isPermanent)
                AssetDatabase.DeleteAsset(stream);
            else
                AssetDatabase.MoveAssetToTrash(stream);

            return AssetDeleteResult.DidNotDelete;
        }

        /// <summary>
        /// Returns the project path of the stream file beside the frame video at <paramref name="assetPath"/>,
        /// or null when the asset isn't a frame video or has no stream file.
        /// </summary>
        static string StreamOf(string assetPath)
        {
            bool isFrameVideo = AssetDatabase.GetMainAssetTypeAtPath(assetPath) == typeof(FrameVideo);
            if (!isFrameVideo)
                return null;

            string stream = FrameVideo.StreamAssetPathOf(assetPath);
            if (!File.Exists(FileUtil.GetPhysicalPath(stream)))
                return null;

            return stream;
        }
    }
}
