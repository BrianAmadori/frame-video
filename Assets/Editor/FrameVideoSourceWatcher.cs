using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Keeps every frame video's stream file current on this machine. After the editor loads, and after each import batch,
    /// it runs <see cref="FrameVideoStreams.Sweep"/>, which bakes the streams this machine is missing.
    /// It also re-bakes a frame video when its source changes: the video file reimports, or an image in the source folder is added,
    /// changed, moved or deleted. Changes from one import batch become one re-bake per frame video, after the import finishes.
    /// </summary>
    [InitializeOnLoad]
    class FrameVideoSourceWatcher : AssetPostprocessor
    {
        /// <summary>The GUIDs of sources that changed since the last check: video files, and folders whose images changed.</summary>
        static readonly HashSet<string> ChangedGuids = new HashSet<string>();

        static bool IsCheckQueued;

        static FrameVideoSourceWatcher()
        {
            QueueCheck();
        }

        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            bool hasFrameVideoImport = false;

            for (int i = 0; i < importedAssets.Length; i++)
            {
                AddChange(importedAssets[i]);

                // A pulled or copied frame video arrives without its stream on this machine.
                bool isFrameVideo = importedAssets[i].EndsWith(".asset", StringComparison.OrdinalIgnoreCase)
                                    && AssetDatabase.GetMainAssetTypeAtPath(importedAssets[i]) == typeof(FrameVideo);
                if (isFrameVideo)
                    hasFrameVideoImport = true;
            }

            for (int i = 0; i < movedAssets.Length; i++)
            {
                AddChange(movedAssets[i]);
            }

            // A deleted or moved-away image changes the folder it left. The image itself has no GUID any more.
            for (int i = 0; i < deletedAssets.Length; i++)
            {
                AddImageFolderChange(deletedAssets[i]);
            }

            for (int i = 0; i < movedFromAssetPaths.Length; i++)
            {
                AddImageFolderChange(movedFromAssetPaths[i]);
            }

            bool hasChanges = ChangedGuids.Count > 0 || hasFrameVideoImport || deletedAssets.Length > 0;
            if (hasChanges)
                QueueCheck();
        }

        static void QueueCheck()
        {
            if (IsCheckQueued)
                return;

            // The check saves assets and bakes, which can't run inside an import.
            IsCheckQueued = true;
            EditorApplication.delayCall += CheckFrameVideos;
        }

        static void AddChange(string assetPath)
        {
            // Only a video file or a folder can be a source, so other imports never load the frame videos.
            bool canBeSource = FrameVideoSources.IsVideoFile(assetPath) || AssetDatabase.IsValidFolder(assetPath);
            if (canBeSource)
                ChangedGuids.Add(AssetDatabase.AssetPathToGUID(assetPath));

            AddImageFolderChange(assetPath);
        }

        static void AddImageFolderChange(string assetPath)
        {
            if (!FrameVideoBaker.IsImageFile(assetPath))
                return;

            string folder = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string folderGuid = AssetDatabase.AssetPathToGUID(folder);

            if (!string.IsNullOrEmpty(folderGuid))
                ChangedGuids.Add(folderGuid);
        }

        /// <summary>
        /// Sweeps the streams, then re-bakes every frame video whose source changed and whose bake is stale.
        /// </summary>
        static void CheckFrameVideos()
        {
            IsCheckQueued = false;

            // An import still running, or a play mode change, would interrupt a bake. The check waits for the next idle update.
            bool isBusy = EditorApplication.isUpdating || EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode;
            if (isBusy)
            {
                QueueCheck();
                return;
            }

            HashSet<string> changedGuids = new HashSet<string>(ChangedGuids);
            ChangedGuids.Clear();

            List<FrameVideo> videos = FrameVideoSources.FindAll();
            List<FrameVideo> swept = FrameVideoStreams.Sweep(videos, Path.GetFullPath(FrameVideo.LibraryStreamFolder));
            List<FrameVideo> toBake = new List<FrameVideo>();

            try
            {
                for (int i = 0; i < videos.Count; i++)
                {
                    FrameVideo video = videos[i];
                    bool isCandidate = changedGuids.Contains(video.sourceGuid) && !swept.Contains(video);
                    if (!isCandidate)
                        continue;

                    try
                    {
                        if (IsStale(video))
                        {
                            Debug.Log($"Frame video '{video.name}' re-bakes: its source changed.", video);
                            toBake.Add(video);
                        }
                    }
                    catch (Exception exception)
                    {
                        // One unreadable source doesn't stop the check of the others.
                        Debug.LogException(exception, video);
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            for (int i = 0; i < toBake.Count; i++)
            {
                try
                {
                    FrameVideoBaker.Bake(toBake[i], offersFfmpegInstall: false);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, toBake[i]);
                }
            }
        }

        /// <summary>
        /// True when <paramref name="video"/>'s bake no longer matches its source and settings, or its stream file is missing.
        /// False when its source is gone, since there is nothing to bake from.
        /// A stream written after every source file counts as up to date without reading the source,
        /// so reimporting a whole project reads no video in full.
        /// </summary>
        static bool IsStale(FrameVideo video)
        {
            string sourcePath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
            List<string> sourceFiles = FrameVideoBaker.ListSourceFiles(sourcePath);
            if (sourceFiles == null)
                return false;

            FileInfo stream = new FileInfo(video.streamPath);
            if (!stream.Exists)
                return true;

            // A folder's own write time changes when an image is added, removed or renamed, which the remaining images' times don't show.
            DateTime newestSource = DateTime.MinValue;
            if (AssetDatabase.IsValidFolder(sourcePath))
                newestSource = Directory.GetLastWriteTimeUtc(FrameVideoSources.PhysicalPath(sourcePath));

            for (int i = 0; i < sourceFiles.Count; i++)
            {
                DateTime written = File.GetLastWriteTimeUtc(sourceFiles[i]);
                if (written > newestSource)
                    newestSource = written;
            }

            bool isStreamNewest = stream.LastWriteTimeUtc > newestSource;

            if (isStreamNewest)
                return false;

            string sourceHash = FrameVideoBaker.ComputeSourceHash(sourceFiles, progress => EditorUtility.DisplayCancelableProgressBar("Checking frame video sources", video.name, progress));

            // A canceled check leaves the bake as it is. The inspector still shows whether it is stale.
            if (sourceHash == null)
                return false;

            return FrameVideoBaker.CombineBakeHash(video, sourceHash) != video.bakeHash;
        }
    }
}
