using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Keeps the editor's baked stream files in Library/FrameVideos in step with the project's frame videos:
    /// each frame video's stream ID equals its asset GUID, every baked frame video has its stream on this machine,
    /// and no stream is left that no frame video names.
    /// </summary>
    public static class FrameVideoStreams
    {
        const string SweepCanceledKey = "Brian.FrameVideo.SweepCanceled";
        const string SweepFailedKey = "Brian.FrameVideo.SweepFailedStreamIds";

        /// <summary>The stream IDs of the image-folder frame videos the sweep warned about, so each warning shows once per script reload.</summary>
        static readonly HashSet<string> WarnedImageFolderSources = new HashSet<string>();

        /// <summary>
        /// The bake <see cref="Sweep"/> runs for a frame video whose stream is missing. Tests replace it to count the bakes it asks for.
        /// </summary>
        internal static Func<FrameVideo, FrameVideoBakeResult> BakeMissing = video => FrameVideoBaker.Bake(video, offersFfmpegInstall: false);

        /// <summary>
        /// True once the user canceled a sweep's bake in this editor session. Later sweeps then bake nothing on their own,
        /// and each unbaked frame video's inspector offers its Bake button instead.
        /// </summary>
        public static bool isSweepCanceled
        {
            get => SessionState.GetBool(SweepCanceledKey, false);
            set => SessionState.SetBool(SweepCanceledKey, value);
        }

        /// <summary>
        /// The stream IDs whose bake failed in a sweep in this editor session, each followed by '|'.
        /// Later sweeps don't bake them again, so a source that can't bake doesn't stall every import. The inspector's Bake button still bakes them.
        /// </summary>
        internal static string sweepFailedStreamIds
        {
            get => SessionState.GetString(SweepFailedKey, "");
            set => SessionState.SetString(SweepFailedKey, value);
        }

        /// <summary>
        /// The extension of the bake record beside each stream file, &lt;streamId&gt;.fvbake, which names the bake the stream holds.
        /// </summary>
        const string BakeRecordExtension = ".fvbake";

        /// <summary>
        /// True when <paramref name="video"/> was baked, on some machine, but this machine has no stream of that bake:
        /// its stream file is missing, as after a clone, or holds another bake, as after a pull of a bake made elsewhere.
        /// </summary>
        public static bool IsMissingHere(FrameVideo video)
        {
            if (!video.isBaked)
                return false;

            string path = video.streamPath;
            if (path == null || !File.Exists(path))
                return true;

            return ReadBakeRecord(path, out string _) != video.bakeHash;
        }

        /// <summary>
        /// Records, beside the stream file at <paramref name="streamPath"/>, that it holds the bake <paramref name="bakeHash"/>
        /// of the source files whose <paramref name="sourceSignature"/> is given. Logs a warning instead of throwing when it can't write the record:
        /// the stream then counts as missing, and bakes again.
        /// </summary>
        /// <param name="streamPath">The stream file's full path.</param>
        /// <param name="bakeHash">The <see cref="FrameVideo.bakeHash"/> the stream was baked with.</param>
        /// <param name="sourceSignature">The source files' signature when they were baked, or empty when it isn't known.</param>
        public static void WriteBakeRecord(string streamPath, string bakeHash, string sourceSignature)
        {
            string recordPath = BakeRecordPathOf(streamPath);

            try
            {
                FrameVideoFileRetry.WhileLocked(() => File.WriteAllText(recordPath, bakeHash + "\n" + sourceSignature));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Debug.LogWarning($"Frame Video couldn't record which bake {streamPath} holds, so it bakes again later: {exception.Message}");
            }
        }

        /// <summary>
        /// Returns the bake hash recorded beside the stream file at <paramref name="streamPath"/>, and the source files' signature at that bake,
        /// or null and an empty signature when there is no readable record.
        /// </summary>
        public static string ReadBakeRecord(string streamPath, out string sourceSignature)
        {
            sourceSignature = "";
            string recordPath = BakeRecordPathOf(streamPath);

            try
            {
                if (!File.Exists(recordPath))
                    return null;

                string record = File.ReadAllText(recordPath);
                int lineEnd = record.IndexOf('\n');
                if (lineEnd < 0)
                    return record;

                sourceSignature = record.Substring(lineEnd + 1);
                return record.Substring(0, lineEnd);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Deletes the bake record beside the stream file at <paramref name="streamPath"/>. Call it before replacing the stream,
        /// so a bake cut short never leaves the old bake's record beside new frames: the stream then counts as missing until a bake records it.
        /// </summary>
        public static void DeleteBakeRecord(string streamPath)
        {
            FrameVideoFileRetry.DeleteLeftover(BakeRecordPathOf(streamPath));
        }

        static string BakeRecordPathOf(string streamPath)
        {
            return Path.ChangeExtension(streamPath, BakeRecordExtension);
        }

        /// <summary>
        /// Sets <paramref name="video"/>'s stream ID to its asset GUID and saves the asset, when they differ.
        /// A stream already baked under the old ID is copied to the new name, so a duplicated frame video starts with the original's frames
        /// and the original keeps its own. Returns true when the ID changed.
        /// </summary>
        public static bool SyncStreamId(FrameVideo video)
        {
            string assetStreamId = video.assetStreamId;
            bool isInSync = assetStreamId == null || video.streamId == assetStreamId;
            if (isInSync)
                return false;

            string oldPath = video.streamPath;
            video.streamId = assetStreamId;
            string newPath = video.streamPath;

            bool canCopyOldStream = oldPath != null && File.Exists(oldPath) && !File.Exists(newPath);
            if (canCopyOldStream)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newPath));
                File.Copy(oldPath, newPath);

                string bakeHash = ReadBakeRecord(oldPath, out string sourceSignature);
                if (bakeHash != null)
                    WriteBakeRecord(newPath, bakeHash, sourceSignature);
            }

            EditorUtility.SetDirty(video);
            AssetDatabase.SaveAssetIfDirty(video);
            return true;
        }

        /// <summary>
        /// Moves a stream file that an older version of the package baked beside the asset, &lt;Asset&gt;.fvstream, into Library/FrameVideos,
        /// so a project that updates the package keeps its bakes. Returns true when it moved one.
        /// </summary>
        public static bool MoveStreamFromBesideAsset(FrameVideo video)
        {
            string assetPath = AssetDatabase.GetAssetPath(video);
            if (string.IsNullOrEmpty(assetPath))
                return false;

            string besideAssetPath = Path.ChangeExtension(assetPath, FrameVideoStreamFormat.FileExtension);
            string besideFile = Path.GetFullPath(FileUtil.GetPhysicalPath(besideAssetPath));
            if (!File.Exists(besideFile))
                return false;

            // A clone that never ran git lfs pull holds a small pointer file in place of the stream. It isn't moved, so the sweep bakes instead.
            // A file that stays beside a package's frame video is versioned with it, so it replaces a Library copy of another bake.
            FrameVideoStreamHeader header = ReadHeaderOrNull(besideFile);
            bool isStream = header != null && MatchesBakeResult(video, header);
            string libraryPath = video.streamPath;
            bool needsCopy = !File.Exists(libraryPath) || ReadBakeRecord(libraryPath, out string _) != video.bakeHash;
            if (isStream && needsCopy)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(libraryPath));
                File.Copy(besideFile, libraryPath, true);
                video.streamRevision++;

                // The file beside the asset was versioned with it, so it holds the bake the asset names.
                WriteBakeRecord(libraryPath, video.bakeHash, "");
            }

            // A frame video in a read-only package keeps the file beside it, and reads its Library copy.
            if (!AssetDatabase.DeleteAsset(besideAssetPath))
                return false;

            if (isStream)
                Debug.Log($"Frame video '{video.name}': moved its stream file from {besideAssetPath} into {FrameVideo.LibraryStreamFolder}.", video);
            else
                Debug.Log($"Frame video '{video.name}': deleted {besideAssetPath}, which isn't a stream file of the asset's bake, such as a Git LFS pointer that was never pulled.", video);

            return true;
        }

        /// <summary>
        /// Records the stream file of <paramref name="video"/> as the asset's bake when an older version of the package baked it,
        /// so it has no bake record, and its header matches the asset's bake result. Returns true when it recorded the stream.
        /// Call it only for a frame video that can't bake again, as one whose source is still an image folder or whose bake failed:
        /// a frame video that can bake bakes again instead, since the stream may hold an older bake of the same size.
        /// </summary>
        public static bool AdoptUnrecordedStream(FrameVideo video)
        {
            if (!video.isBaked)
                return false;

            string path = video.streamPath;
            bool isUnrecorded = path != null && File.Exists(path) && ReadBakeRecord(path, out string _) == null;
            if (!isUnrecorded)
                return false;

            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!MatchesBakeResult(video, FrameVideoStreamFormat.ReadHeader(stream)))
                        return false;
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException)
            {
                return false;
            }

            WriteBakeRecord(path, video.bakeHash, "");
            return true;
        }

        /// <summary>True when a stream's <paramref name="header"/> holds the frame size, frame count, frame rate and format <paramref name="video"/>'s bake result names.</summary>
        public static bool MatchesBakeResult(FrameVideo video, FrameVideoStreamHeader header)
        {
            return header.frameCount == video.frameCount && header.width == video.width && header.height == video.height
                   && header.contentWidth == video.contentWidth && header.contentHeight == video.contentHeight
                   && header.framesPerSecond == video.framesPerSecond && header.textureFormat == (int)video.textureFormat;
        }

        static FrameVideoStreamHeader ReadHeaderOrNull(string path)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    return FrameVideoStreamFormat.ReadHeader(stream);
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
            {
                return null;
            }
        }

        /// <summary>
        /// Brings every frame video in <paramref name="videos"/> in step with this machine:
        /// syncs each stream ID, moves streams baked beside their assets into Library, bakes each baked frame video whose stream is missing,
        /// then deletes the streams in <paramref name="streamFolder"/> that no frame video names.
        /// A canceled bake stops the sweep's bakes for the rest of the editor session, and a failed one stops that frame video's.
        /// A stream an older version of the package baked counts as the asset's bake when the frame video can't bake again.
        /// </summary>
        /// <param name="videos">Every frame video in the project. A stream no frame video in the list names is deleted.</param>
        /// <param name="streamFolder">The folder of baked streams: the full path of Library/FrameVideos.</param>
        /// <param name="skippedVideos">Frame videos among <paramref name="videos"/> the sweep doesn't bake, because a caller just baked them. May be null.</param>
        /// <returns>The frame videos whose stream was missing, which it asked to bake.</returns>
        public static List<FrameVideo> Sweep(IReadOnlyList<FrameVideo> videos, string streamFolder, ICollection<FrameVideo> skippedVideos = null)
        {
            List<FrameVideo> toBake = new List<FrameVideo>();
            HashSet<string> streamIds = new HashSet<string>();

            for (int i = 0; i < videos.Count; i++)
            {
                FrameVideo video = videos[i];

                try
                {
                    SyncStreamId(video);
                    MoveStreamFromBesideAsset(video);

                    if (BakesFromImageFolder(video))
                        AdoptUnrecordedStream(video);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    Debug.LogException(exception, video);
                }

                if (!string.IsNullOrEmpty(video.streamId))
                    streamIds.Add(video.streamId);

                bool isSkipped = skippedVideos != null && skippedVideos.Contains(video);
                if (isSkipped || !IsMissingHere(video))
                    continue;

                if (BakesFromImageFolder(video))
                    WarnImageFolderSourceOnce(video);
                else
                    toBake.Add(video);
            }

            if (!isSweepCanceled)
            {
                for (int i = 0; i < toBake.Count; i++)
                {
                    FrameVideo video = toBake[i];
                    if (HasSweepBakeFailed(video))
                        continue;

                    Debug.Log($"Frame video '{video.name}' bakes: this machine has no stream file of its latest bake yet.", video);
                    FrameVideoBakeResult result;

                    // A bake that throws counts as failed, so the other frame videos still bake and the orphans still go.
                    try
                    {
                        result = BakeMissing(video);
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception, video);
                        result = FrameVideoBakeResult.Failed;
                    }

                    // A bake whose record couldn't be written still counts as missing, and would bake again on every sweep.
                    bool hasFailed = result == FrameVideoBakeResult.Failed || (result == FrameVideoBakeResult.Baked && IsMissingHere(video));
                    if (hasFailed)
                        sweepFailedStreamIds += video.streamId + "|";

                    if (result == FrameVideoBakeResult.Failed)
                        KeepOlderStreamOfFailedBake(video);

                    if (result == FrameVideoBakeResult.Canceled)
                    {
                        isSweepCanceled = true;
                        break;
                    }
                }
            }

            DeleteOrphans(streamFolder, streamIds);
            return toBake;
        }

        /// <summary>
        /// Keeps the stream an older version of the package baked for <paramref name="video"/>, whose bake just failed, as the asset's bake,
        /// so a source or ffmpeg missing on this machine doesn't stop a good stream shipping.
        /// </summary>
        internal static void KeepOlderStreamOfFailedBake(FrameVideo video)
        {
            if (AdoptUnrecordedStream(video))
                Debug.LogWarning($"Frame video '{video.name}' keeps the frames an older version of the package baked, since baking it again failed.", video);
        }

        static bool HasSweepBakeFailed(FrameVideo video)
        {
            return sweepFailedStreamIds.Contains(video.streamId + "|");
        }

        /// <summary>
        /// True when <paramref name="video"/>'s source is a folder of images, as an older version of the package baked from.
        /// The bake reads only video files now, so the folder needs encoding first: Encode Images to Video in the frame video's inspector.
        /// </summary>
        public static bool BakesFromImageFolder(FrameVideo video)
        {
            if (string.IsNullOrEmpty(video.sourceGuid))
                return false;

            return AssetDatabase.IsValidFolder(AssetDatabase.GUIDToAssetPath(video.sourceGuid));
        }

        static void WarnImageFolderSourceOnce(FrameVideo video)
        {
            if (!WarnedImageFolderSources.Add(video.streamId))
                return;

            Debug.LogWarning($"Frame video '{video.name}' isn't baked on this machine and can't bake: its source is an image folder, "
                             + "and the bake reads only video files. Click Encode Images to Video in its inspector.", video);
        }

        /// <summary>
        /// Deletes every .fvstream file and bake record in <paramref name="folder"/> whose name isn't one of <paramref name="streamIds"/>.
        /// </summary>
        public static void DeleteOrphans(string folder, ICollection<string> streamIds)
        {
            if (!Directory.Exists(folder))
                return;

            List<string> files = new List<string>(Directory.GetFiles(folder, "*" + FrameVideoStreamFormat.FileExtension));
            files.AddRange(Directory.GetFiles(folder, "*" + BakeRecordExtension));

            for (int i = 0; i < files.Count; i++)
            {
                string streamId = Path.GetFileNameWithoutExtension(files[i]);
                if (streamIds.Contains(streamId))
                    continue;

                try
                {
                    File.Delete(files[i]);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    // A reader can hold the file open. The next sweep tries again.
                    Debug.LogWarning($"Frame Video couldn't delete the unused file {files[i]}: {exception.Message}");
                }
            }
        }
    }
}
