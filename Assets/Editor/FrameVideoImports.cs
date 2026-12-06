using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Keeps the frame videos of video files that <see cref="FrameVideoImporter"/> imports baked across editor sessions:
    /// re-imports them when the ffmpeg the bakes use changes, pauses their bakes for the session after a cancel,
    /// and once per session re-imports the ones a canceled or failed bake left unbaked.
    /// </summary>
    [InitializeOnLoad]
    public static class FrameVideoImports
    {
        /// <summary>
        /// The custom dependency every import depends on. Its value names the ffmpeg found, so a new install or a new path in Preferences
        /// imports every frame video again, and the ones that found no ffmpeg bake.
        /// </summary>
        public const string FfmpegDependency = "FrameVideo/ffmpeg";

        const string PausedKey = "Brian.FrameVideo.ImportBakingPaused";
        const string CheckedKey = "Brian.FrameVideo.ImportsChecked";

        /// <summary>The GUID of the one video file whose import bakes while baking is paused, as the Bake button asks.</summary>
        internal static string forcedBakeGuid;

        static FrameVideoImports()
        {
            // The dependency is registered as the scripts load, before Unity imports the project's other files, so a first import already
            // depends on the right value and isn't imported again for it.
            RegisterFfmpegDependency();
            EditorApplication.delayCall += BakeUnbakedOncePerSession;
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
        /// Records the ffmpeg the bakes use at once, then, on the next editor update, imports every frame video whose import depended on another one.
        /// Call it after ffmpeg is installed or its path changes. An import that runs before that update already bakes with the new ffmpeg.
        /// </summary>
        public static void UpdateFfmpegDependency()
        {
            RegisterFfmpegDependency();
            EditorApplication.delayCall += AssetDatabase.Refresh;
        }

        static void RegisterFfmpegDependency()
        {
            FrameVideoFfmpeg.TryFind(out string ffmpegPath, out string _, out FrameVideoFfmpeg.Location _);
            AssetDatabase.RegisterCustomDependency(FfmpegDependency, Hash128.Compute(ffmpegPath ?? ""));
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
        /// Imports again every frame video that a canceled or failed bake left unbaked, since Unity keeps an import's result
        /// until its file or settings change. Does nothing while baking is paused or ffmpeg is missing.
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

        static void BakeUnbakedOncePerSession()
        {
            if (SessionState.GetBool(CheckedKey, false))
                return;

            // An import still running, or a play mode change, would interrupt a bake. The check waits for the next idle update.
            bool isBusy = EditorApplication.isUpdating || EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode;
            if (isBusy)
            {
                EditorApplication.delayCall += BakeUnbakedOncePerSession;
                return;
            }

            SessionState.SetBool(CheckedKey, true);
            BakeUnbaked();
        }
    }
}
