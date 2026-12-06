using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Deletes a frame video's stream file from Library/FrameVideos when the asset is deleted.
    /// Moving or renaming the asset keeps its GUID, so its stream needs nothing.
    /// </summary>
    class FrameVideoAssetProcessor : AssetModificationProcessor
    {
        static AssetDeleteResult OnWillDeleteAsset(string assetPath, RemoveAssetOptions options)
        {
            // A video file's own frame video keeps its stream among the file's import results, which Unity removes itself.
            bool isFrameVideoAsset = AssetDatabase.GetMainAssetTypeAtPath(assetPath) == typeof(FrameVideo) && !FrameVideoImporter.IsImportedBy(assetPath);
            if (!isFrameVideoAsset)
                return AssetDeleteResult.DidNotDelete;

            // A copy whose stream ID isn't synced yet still names the original's stream, which must stay.
            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
            bool ownsItsStream = video != null && video.streamId == AssetDatabase.AssetPathToGUID(assetPath);
            if (!ownsItsStream)
                return AssetDeleteResult.DidNotDelete;

            string streamPath = video.streamPath;
            bool hasStream = streamPath != null && File.Exists(streamPath);
            if (!hasStream)
                return AssetDeleteResult.DidNotDelete;

            try
            {
                File.Delete(streamPath);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // The next sweep deletes it once no frame video names it.
                Debug.LogWarning($"The stream file {streamPath} of {assetPath} wasn't deleted with it: {exception.Message}");
            }

            return AssetDeleteResult.DidNotDelete;
        }
    }
}
