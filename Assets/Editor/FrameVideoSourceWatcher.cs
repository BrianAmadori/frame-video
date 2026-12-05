using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Re-bakes a frame video when its source changes: the video file reimports, or an image in the source folder is added, changed,
    /// moved or deleted. Also gives a duplicated frame video its own stream ID and its own bake, so two assets never share a stream.
    /// Changes from one import batch become one re-bake per frame video, after the import finishes.
    /// </summary>
    class FrameVideoSourceWatcher : AssetPostprocessor
    {
        /// <summary>The GUIDs of assets that changed since the last check, plus the GUIDs of folders whose images changed.</summary>
        static readonly HashSet<string> ChangedGuids = new HashSet<string>();

        /// <summary>The paths of .asset files imported since the last check, which may be duplicated frame videos.</summary>
        static readonly HashSet<string> ImportedAssetPaths = new HashSet<string>();

        static bool IsCheckQueued;

        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            for (int i = 0; i < importedAssets.Length; i++)
            {
                AddChange(importedAssets[i]);

                if (importedAssets[i].EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                    ImportedAssetPaths.Add(importedAssets[i]);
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

            bool hasChanges = ChangedGuids.Count > 0 || ImportedAssetPaths.Count > 0;
            bool needsCheck = hasChanges && !IsCheckQueued;
            if (!needsCheck)
                return;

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
        /// Re-bakes every frame video whose source changed and whose bake is stale, and every duplicated frame video.
        /// </summary>
        static void CheckFrameVideos()
        {
            IsCheckQueued = false;

            HashSet<string> changedGuids = new HashSet<string>(ChangedGuids);
            HashSet<string> importedAssetPaths = new HashSet<string>(ImportedAssetPaths);
            ChangedGuids.Clear();
            ImportedAssetPaths.Clear();

            List<FrameVideo> videos = FrameVideoSources.FindAll();
            List<FrameVideo> toBake = FindDuplicates(videos, importedAssetPaths);

            for (int i = 0; i < toBake.Count; i++)
            {
                // The copy gets its own stream ID now, so it stays apart even when its bake fails.
                toBake[i].streamId = Guid.NewGuid().ToString("N");
                EditorUtility.SetDirty(toBake[i]);
                AssetDatabase.SaveAssetIfDirty(toBake[i]);
                Debug.Log($"Frame video '{toBake[i].name}' is a copy of another frame video, so it gets its own stream and bake.", toBake[i]);
            }

            try
            {
                for (int i = 0; i < videos.Count; i++)
                {
                    FrameVideo video = videos[i];
                    bool isCandidate = changedGuids.Contains(video.sourceGuid) && !toBake.Contains(video);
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
        /// Returns the copies among frame videos that share a stream ID. In each group, a copy is a member with no stream file beside it,
        /// as Ctrl+D copies only the asset. When that doesn't tell them apart, the copies are the members imported in this batch.
        /// When that doesn't either, the member with the oldest stream file keeps the stream ID.
        /// </summary>
        static List<FrameVideo> FindDuplicates(List<FrameVideo> videos, HashSet<string> importedAssetPaths)
        {
            List<FrameVideo> copies = new List<FrameVideo>();
            if (importedAssetPaths.Count == 0)
                return copies;

            Dictionary<string, List<FrameVideo>> videosByStreamId = new Dictionary<string, List<FrameVideo>>();

            for (int i = 0; i < videos.Count; i++)
            {
                string streamId = videos[i].streamId;
                if (string.IsNullOrEmpty(streamId))
                    continue;

                if (!videosByStreamId.TryGetValue(streamId, out List<FrameVideo> group))
                {
                    group = new List<FrameVideo>();
                    videosByStreamId[streamId] = group;
                }

                group.Add(videos[i]);
            }

            foreach (List<FrameVideo> group in videosByStreamId.Values)
            {
                if (group.Count < 2)
                    continue;

                List<FrameVideo> withoutStream = group.FindAll(video => !File.Exists(video.streamPath));
                List<FrameVideo> imported = group.FindAll(video => importedAssetPaths.Contains(AssetDatabase.GetAssetPath(video)));

                bool isToldApartByStream = withoutStream.Count > 0 && withoutStream.Count < group.Count;
                bool isToldApartByImport = imported.Count > 0 && imported.Count < group.Count;

                if (isToldApartByStream)
                {
                    copies.AddRange(withoutStream);
                }
                else if (isToldApartByImport)
                {
                    copies.AddRange(imported);
                }
                else
                {
                    // A path order can't tell the original: "Ember_FrameVideo 1.asset" sorts before "Ember_FrameVideo.asset".
                    List<FrameVideo> byStreamAge = new List<FrameVideo>(group);
                    byStreamAge.Sort(CompareStreamAge);
                    copies.AddRange(byStreamAge.GetRange(1, byStreamAge.Count - 1));
                }
            }

            return copies;
        }

        /// <summary>
        /// Orders frame videos oldest stream file first: by last write time, then by creation time,
        /// since a Windows file copy keeps the last write time but gets a new creation time. A missing stream sorts last.
        /// </summary>
        static int CompareStreamAge(FrameVideo videoA, FrameVideo videoB)
        {
            FileInfo streamA = new FileInfo(videoA.streamPath);
            FileInfo streamB = new FileInfo(videoB.streamPath);

            int existenceOrder = streamB.Exists.CompareTo(streamA.Exists);
            if (existenceOrder != 0)
                return existenceOrder;

            int writeOrder = streamA.LastWriteTimeUtc.CompareTo(streamB.LastWriteTimeUtc);
            if (writeOrder != 0)
                return writeOrder;

            return streamA.CreationTimeUtc.CompareTo(streamB.CreationTimeUtc);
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
