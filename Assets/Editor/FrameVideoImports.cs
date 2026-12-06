using System.Collections.Generic;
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

        /// <summary>The GUID of the one video file whose import bakes while baking is paused, as the Bake button asks.</summary>
        internal static string forcedBakeGuid;

        /// <summary>The GUID of the one new video file whose first import doesn't bake, since its settings come next and their import bakes it.</summary>
        internal static string deferredBakeGuid;

        static FrameVideoImports()
        {
            EditorApplication.delayCall += OfferOncePerSession;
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

        /// <summary>True when an import of the video file <paramref name="guid"/> bakes: baking isn't paused, or the user asked for this one.</summary>
        internal static bool CanBake(string guid)
        {
            return !isBakingPaused || guid == forcedBakeGuid;
        }

        /// <summary>
        /// Imports the video file at <paramref name="videoPath"/> as a frame video, setting its importer to <see cref="FrameVideoImporter"/> when needed,
        /// and bakes it even while baking is paused. Returns its frame video, baked or not, or null when the import made none.
        /// </summary>
        /// <param name="videoPath">The video file's asset path.</param>
        /// <param name="offersFfmpegInstall">True to ask the user to install ffmpeg first when none is found.</param>
        public static FrameVideo ImportAndBake(string videoPath, bool offersFfmpegInstall)
        {
            if (offersFfmpegInstall)
                FrameVideoFfmpeg.FindOrOfferInstall(out string _, out string _);

            forcedBakeGuid = AssetDatabase.AssetPathToGUID(videoPath);

            try
            {
                if (FrameVideoImporter.IsImportedBy(videoPath))
                    AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
                else
                    AssetDatabase.SetImporterOverride<FrameVideoImporter>(videoPath);
            }
            finally
            {
                forcedBakeGuid = null;
            }

            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>Returns the frame video of every video file <see cref="FrameVideoImporter"/> imports, ordered by asset path.</summary>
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
        /// Asks the user whether to bake every frame video that isn't baked, naming them, and bakes them on yes.
        /// Asks nothing when every frame video is baked, when ffmpeg is missing, or in batch mode. Call it once ffmpeg is installed or its path changes.
        /// </summary>
        public static void OfferToBakeUnbaked()
        {
            if (Application.isBatchMode)
                return;

            if (!FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _))
                return;

            List<FrameVideo> unbaked = FindAll().FindAll(video => !video.isBaked);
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

            List<FrameVideo> videos = FindAll();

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

        static void OfferOncePerSession()
        {
            if (SessionState.GetBool(OfferedKey, false))
                return;

            // An import still running, or a play mode change, would interrupt a bake. The offer waits for the next idle update.
            bool isBusy = EditorApplication.isUpdating || EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode;
            if (isBusy)
            {
                EditorApplication.delayCall += OfferOncePerSession;
                return;
            }

            SessionState.SetBool(OfferedKey, true);
            OfferToBakeUnbaked();
        }
    }
}
