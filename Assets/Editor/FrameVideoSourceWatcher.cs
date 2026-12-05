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
            string guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (!string.IsNullOrEmpty(guid))
                ChangedGuids.Add(guid);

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

            for (int i = 0; i < videos.Count; i++)
            {
                FrameVideo video = videos[i];
                bool needsBake = changedGuids.Contains(video.sourceGuid) && !toBake.Contains(video) && IsStale(video);

                if (needsBake)
                {
                    Debug.Log($"Frame video '{video.name}' re-bakes: its source changed.", video);
                    toBake.Add(video);
                }
            }

            for (int i = 0; i < toBake.Count; i++)
            {
                FrameVideoBaker.Bake(toBake[i], offersFfmpegInstall: false);
            }
        }

        /// <summary>
        /// Returns the copies among frame videos that share a stream ID. In each group, a copy is a member with no stream file beside it,
        /// as Ctrl+D copies only the asset. When that doesn't tell them apart, the copies are the members imported in this batch.
        /// When that doesn't either, the first member by path keeps the stream ID.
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
                    copies.AddRange(withoutStream);
                else if (isToldApartByImport)
                    copies.AddRange(imported);
                else
                    copies.AddRange(group.GetRange(1, group.Count - 1));
            }

            return copies;
        }

        /// <summary>
        /// True when <paramref name="video"/>'s bake no longer matches its source and settings, or its stream file is missing.
        /// False when its source is gone, since there is nothing to bake from.
        /// </summary>
        static bool IsStale(FrameVideo video)
        {
            List<string> sourceFiles = FrameVideoBaker.ListSourceFiles(AssetDatabase.GUIDToAssetPath(video.sourceGuid));
            if (sourceFiles == null)
                return false;

            if (!File.Exists(video.streamPath))
                return true;

            return FrameVideoBaker.CombineBakeHash(video, FrameVideoBaker.ComputeSourceHash(sourceFiles)) != video.bakeHash;
        }
    }
}
