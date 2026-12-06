using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Keeps the frame videos of video files that <see cref="FrameVideoImporter"/> imports baked: pauses their bakes for the session after a cancel,
    /// and offers to bake the ones left unbaked, as by a missing ffmpeg, a cancel or a failed bake.
    /// It offers once per editor session, after ffmpeg is installed, and after its path changes in Preferences.
    /// Video files that Unity's own video importer imports are left alone.
    /// </summary>
    [InitializeOnLoad]
    public static class FrameVideoImports
    {
        const string DialogTitle = "Frame Video";
        const string PausedKey = "Brian.FrameVideo.ImportBakingPaused";
        const string OfferedKey = "Brian.FrameVideo.UnbakedOffered";

        /// <summary>The most frame video names the bake offer lists before it counts the rest.</summary>
        const int MaxListedNames = 5;

        /// <summary>The GUIDs of the video files whose next import bakes even while baking is paused, as the user asked for those bakes.</summary>
        static readonly HashSet<string> ForcedBakeGuids = new HashSet<string>();

        /// <summary>The GUID of the one new video file whose first import doesn't bake, since its settings come next and their import bakes it.</summary>
        internal static string deferredBakeGuid;

        /// <summary>The folder, relative to the project folder, where an older version of the package baked its stream files.</summary>
        const string OldStreamFolder = "Library/FrameVideos";

        static FrameVideoImports()
        {
            EditorApplication.delayCall += DeleteOldStreamFolder;
            EditorApplication.delayCall += OfferOncePerSession;
        }

        /// <summary>Deletes the stream files an older version of the package baked into Library, which nothing reads any more.</summary>
        static void DeleteOldStreamFolder()
        {
            string folder = Path.GetFullPath(OldStreamFolder);
            if (!Directory.Exists(folder))
                return;

            FrameVideoFileRetry.DeleteLeftover(folder);
            Debug.Log($"Frame Video deleted {OldStreamFolder}: an older version of the package baked its stream files there, and nothing reads them any more.");
        }

        /// <summary>
        /// True once the user canceled an import's bake in this editor session. Later imports then leave their frame videos unbaked,
        /// and each one's inspector offers its Bake button instead.
        /// </summary>
        public static bool isBakingPaused
        {
            get => SessionState.GetBool(PausedKey, false);
            set => SessionState.SetBool(PausedKey, value);
        }

        /// <summary>
        /// Makes the next import of the video file <paramref name="guid"/> bake even while baking is paused, for a bake the user asked for,
        /// as with Bake, Apply or an encode.
        /// </summary>
        internal static void ForceNextBake(string guid)
        {
            if (!string.IsNullOrEmpty(guid))
                ForcedBakeGuids.Add(guid);
        }

        /// <summary>
        /// True when the import of the video file <paramref name="guid"/> that calls it bakes: baking isn't paused, or the user asked for this bake.
        /// Uses up the request <see cref="ForceNextBake"/> made.
        /// </summary>
        internal static bool CanBake(string guid)
        {
            bool isForced = ForcedBakeGuids.Remove(guid);
            return isForced || !isBakingPaused;
        }

        /// <summary>
        /// Imports the video file at <paramref name="videoPath"/> as a frame video, setting its importer to <see cref="FrameVideoImporter"/> when needed,
        /// and bakes it even while baking is paused. Returns its frame video, baked or not, or null when the import made none.
        /// Without ffmpeg, a video already imported as a frame video isn't imported again, since that import couldn't bake.
        /// </summary>
        /// <param name="videoPath">The video file's asset path.</param>
        /// <param name="offersFfmpegInstall">True to ask the user to install ffmpeg first when none is found.</param>
        public static FrameVideo ImportAndBake(string videoPath, bool offersFfmpegInstall)
        {
            bool hasFfmpeg;
            if (offersFfmpegInstall)
                hasFfmpeg = FrameVideoFfmpeg.FindOrOfferInstall(out string _, out string _);
            else
                hasFfmpeg = FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _);

            bool isImported = FrameVideoImporter.IsImportedBy(videoPath);
            if (isImported && !hasFfmpeg)
                return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);

            ForceNextBake(AssetDatabase.AssetPathToGUID(videoPath));

            if (isImported)
                AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
            else
                AssetDatabase.SetImporterOverride<FrameVideoImporter>(videoPath);

            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>
        /// Asks the user whether to bake every frame video that isn't baked, naming them, and bakes them on yes.
        /// Asks nothing when every frame video is baked, when ffmpeg is missing, or in batch mode. Call it once ffmpeg is installed or its path changes.
        /// </summary>
        public static void OfferToBakeUnbaked()
        {
            if (Application.isBatchMode)
                return;

            if (!FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _))
                return;

            List<FrameVideo> unbaked = FrameVideoSources.FindAll().FindAll(video => !video.isBaked);
            if (unbaked.Count == 0)
                return;

            List<string> names = new List<string>();

            for (int i = 0; i < unbaked.Count && i < MaxListedNames; i++)
            {
                names.Add(AssetDatabase.GetAssetPath(unbaked[i]));
            }

            if (unbaked.Count > MaxListedNames)
                names.Add($"and {unbaked.Count - MaxListedNames} more");

            string message = $"{unbaked.Count} video files set to import as frame videos aren't baked:\n\n{string.Join("\n", names)}\n\nBake them now?";
            if (!EditorUtility.DisplayDialog(DialogTitle, message, "Bake", "Not Now"))
                return;

            // The user asked for these bakes, so an earlier cancel doesn't hold them back.
            isBakingPaused = false;
            BakeUnbaked();
        }

        /// <summary>
        /// Imports again, without asking, every frame video that isn't baked, since Unity keeps an import's result until its file or settings change.
        /// Stops when the user cancels a bake. Does nothing while baking is paused or ffmpeg is missing.
        /// </summary>
        public static void BakeUnbaked()
        {
            if (isBakingPaused)
                return;

            if (!FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _))
                return;

            List<FrameVideo> videos = FrameVideoSources.FindAll();

            for (int i = 0; i < videos.Count; i++)
            {
                if (videos[i].isBaked)
                    continue;

                string path = AssetDatabase.GetAssetPath(videos[i]);
                Debug.Log($"Frame video '{videos[i].name}' bakes: its last import left it unbaked.", videos[i]);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);

                if (isBakingPaused)
                    return;
            }
        }

        /// <summary>
        /// Calls <see cref="OfferToBakeUnbaked"/> on the first editor update that isn't importing, compiling or in play mode,
        /// since any of those would interrupt the bakes. Call it once ffmpeg is installed or its path changes.
        /// </summary>
        public static void OfferWhenIdle()
        {
            if (IsBusy())
            {
                EditorApplication.delayCall += OfferWhenIdle;
                return;
            }

            OfferToBakeUnbaked();
        }

        static bool IsBusy()
        {
            return EditorApplication.isUpdating || EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode;
        }

        static void OfferOncePerSession()
        {
            if (SessionState.GetBool(OfferedKey, false))
                return;

            if (IsBusy())
            {
                EditorApplication.delayCall += OfferOncePerSession;
                return;
            }

            SessionState.SetBool(OfferedKey, true);

            // A bake the user canceled as the editor loaded counts as their answer for this session.
            if (!isBakingPaused)
                OfferToBakeUnbaked();
        }
    }
}
