using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Pauses import bakes for the session after a cancel, and offers to bake the frame videos left unbaked.
    /// </summary>
    /// <remarks>
    /// The offer comes once per editor session, after ffmpeg is installed, and after its path changes in Preferences.
    /// Leaves alone the video files that <see cref="FrameVideoImporter"/> doesn't import.
    /// </remarks>
    [InitializeOnLoad]
    public static class FrameVideoImports
    {
        const string DialogTitle = "Frame Video";
        const string PausedKey = "Brian.FrameVideo.ImportBakingPaused";
        const string OfferedKey = "Brian.FrameVideo.UnbakedOffered";
        const string BakeOnImportLimitKey = "Brian.FrameVideo.BakeOnImportLimitMegabytes";

        /// <summary>The default of <see cref="bakeOnImportLimitBytes"/>, in megabytes.</summary>
        internal const int DefaultBakeOnImportLimitMegabytes = 64;

        /// <summary>How many names the bake offer lists before it counts the rest.</summary>
        const int MaxListedNames = 5;

        /// <summary>The GUIDs of the video files whose next import bakes even while baking is paused.</summary>
        static readonly HashSet<string> ForcedBakeGuids = new HashSet<string>();

        /// <summary>The GUID of a video file that must not bake until its new settings or content are in. Reset it to null then.</summary>
        internal static string deferredBakeGuid;

        static FrameVideoImports()
        {
            EditorApplication.delayCall += OfferOncePerSession;
        }

        /// <summary>True once the user cancels a bake in this editor session. Imports then only bake when the user asks for it.</summary>
        public static bool isBakingPaused
        {
            get => SessionState.GetBool(PausedKey, false);
            set => SessionState.SetBool(PausedKey, value);
        }

        /// <summary>
        /// The largest file, in bytes, that bakes as soon as it lands in the project. A larger one waits for its Bake button.
        /// </summary>
        /// <remarks>
        /// Only applies to the formats that Unity doesn't import, such as .mkv. The others bake at any size, because the user sets their importer.
        /// Preferences > Frame Video sets it for every project of this user, in whole megabytes. A change applies to later imports.
        /// </remarks>
        public static long bakeOnImportLimitBytes
        {
            get => bakeOnImportLimitMegabytes * 1024L * 1024L;
            set => bakeOnImportLimitMegabytes = (int)(value / (1024 * 1024));
        }

        /// <summary><see cref="bakeOnImportLimitBytes"/> in megabytes, as Preferences > Frame Video shows it.</summary>
        public static int bakeOnImportLimitMegabytes
        {
            get => EditorPrefs.GetInt(BakeOnImportLimitKey, DefaultBakeOnImportLimitMegabytes);
            set => EditorPrefs.SetInt(BakeOnImportLimitKey, Math.Max(0, value));
        }

        /// <summary>
        /// Makes the next import of <paramref name="guid"/> bake, even while baking is paused or over <see cref="bakeOnImportLimitBytes"/>.
        /// </summary>
        /// <remarks>Call it only for a bake that the user asked for.</remarks>
        internal static void ForceNextBake(string guid)
        {
            if (!string.IsNullOrEmpty(guid))
                ForcedBakeGuids.Add(guid);
        }

        /// <summary>
        /// Returns true when an import of the video file <paramref name="guid"/> may bake. Uses up the request of <see cref="ForceNextBake"/>.
        /// </summary>
        /// <remarks>
        /// Call it once per import. <paramref name="isForced"/> is true when the user asked for the bake,
        /// which also lets a file over <see cref="bakeOnImportLimitBytes"/> bake.
        /// </remarks>
        internal static bool CanBake(string guid, out bool isForced)
        {
            isForced = ForcedBakeGuids.Remove(guid);
            return isForced || !isBakingPaused;
        }

        /// <summary>
        /// Imports the video file at <paramref name="videoPath"/> as a frame video and bakes it, even while baking is paused.
        /// </summary>
        /// <remarks>
        /// Sets its importer to <see cref="FrameVideoImporter"/> when it has another one.
        /// Returns the frame video, baked or not, or null when the import made none.
        /// Without ffmpeg, doesn't import a frame video again, because that couldn't bake it.
        /// </remarks>
        /// <param name="videoPath">The video file's asset path.</param>
        /// <param name="offersFfmpegInstall">True to ask the user to install ffmpeg when none is found.</param>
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

            string guid = AssetDatabase.AssetPathToGUID(videoPath);

            if (isImported)
            {
                ApproveBake(videoPath);
                ForceNextBake(guid);
                AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
            }
            else
            {
                // A GIF's first import doesn't bake, because SettleGifWrap imports it again with its wrap.
                ForceNextBake(guid);
                AssetDatabase.SetImporterOverride<FrameVideoImporter>(videoPath);
            }

            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>
        /// Records in the .meta that the user asked for this video's bake, so later imports bake it even over <see cref="bakeOnImportLimitBytes"/>.
        /// </summary>
        static void ApproveBake(string videoPath)
        {
            FrameVideoImporter importer = AssetImporter.GetAtPath(videoPath) as FrameVideoImporter;
            bool needsApproval = importer != null && !importer.bakeApproved;
            if (!needsApproval)
                return;

            importer.bakeApproved = true;
            EditorUtility.SetDirty(importer);
            AssetDatabase.WriteImportSettingsIfDirty(videoPath);
        }

        /// <summary>Returns true for a GIF whose wrap hasn't been set from its loop count yet.</summary>
        internal static bool NeedsWrapFromSource(string assetPath, FrameVideoImporter importer)
        {
            return IsGif(assetPath) && !importer.wrapSettled;
        }

        /// <summary>Sets a GIF's wrap from its loop count, then imports it again to bake it.</summary>
        /// <remarks>
        /// Works once per GIF, and does nothing for other files.
        /// Records it in the .meta, so a wrap that the user picks later stays, on a fresh clone too.
        /// </remarks>
        internal static void SettleGifWrap(string gifPath)
        {
            FrameVideoImporter importer = AssetImporter.GetAtPath(gifPath) as FrameVideoImporter;
            if (importer == null || !NeedsWrapFromSource(gifPath, importer))
                return;

            importer.wrap = GifWrap(gifPath);
            importer.wrapSettled = true;
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
        }

        static bool IsGif(string path)
        {
            return string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Returns the wrap for a GIF's loop count, or Hold for an unreadable file.</summary>
        static FrameVideoWrap GifWrap(string gifPath)
        {
            try
            {
                using (FileStream file = File.OpenRead(FrameVideoSources.PhysicalPath(gifPath)))
                    return GifTiming.Wrap(GifTiming.Read(file).loopCount);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                // Don't log, because the bake hits the same failure and logs it.
                return FrameVideoWrap.Hold;
            }
        }

        /// <summary>Offers to bake the frame videos that <see cref="FindUnbaked"/> returns, and bakes them on yes.</summary>
        /// <remarks>
        /// A yes also ends the pause of <see cref="isBakingPaused"/>.
        /// Asks nothing when there are none, when ffmpeg is missing, or in batch mode.
        /// </remarks>
        public static void OfferToBakeUnbaked()
        {
            if (Application.isBatchMode)
                return;

            if (!FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _))
                return;

            List<FrameVideo> unbaked = FindUnbaked();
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

            // End the pause, because the user just asked for these bakes.
            isBakingPaused = false;
            BakeUnbaked();
        }

        /// <summary>Imports again every frame video that <see cref="FindUnbaked"/> returns, without asking.</summary>
        /// <remarks>
        /// Unity doesn't do it on its own, because it keeps the result of an import until the file or its settings change.
        /// Stops when the user cancels a bake. Does nothing while baking is paused or ffmpeg is missing.
        /// </remarks>
        public static void BakeUnbaked()
        {
            if (isBakingPaused)
                return;

            if (!FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _))
                return;

            List<FrameVideo> videos = FindUnbaked();

            for (int i = 0; i < videos.Count; i++)
            {
                string path = AssetDatabase.GetAssetPath(videos[i]);
                Debug.Log($"Frame video '{videos[i].name}' bakes: its last import left it unbaked.", videos[i]);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);

                if (isBakingPaused)
                    return;
            }
        }

        /// <summary>Returns the unbaked frame videos, except for those over the bake-on-import limit that wait for their Bake button.</summary>
        internal static List<FrameVideo> FindUnbaked()
        {
            return FrameVideoSources.FindAll().FindAll(video => !video.isBaked && !FrameVideoImporter.IsHeldByBakeOnImportLimit(AssetDatabase.GetAssetPath(video)));
        }

        /// <summary>
        /// Calls <see cref="OfferToBakeUnbaked"/> once the editor isn't importing, compiling or in play mode, as those would interrupt the bakes.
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

            // Don't ask after a cancel, because that was the user's answer for this session.
            if (!isBakingPaused)
                OfferToBakeUnbaked();
        }
    }

    /// <summary>Sets a GIF's wrap after its first import as a frame video.</summary>
    /// <remarks>Runs after every import, so it covers both Create > Frame Video and the importer dropdown of the inspector.</remarks>
    class FrameVideoGifWrap : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            for (int i = 0; i < importedAssets.Length; i++)
            {
                FrameVideoImports.SettleGifWrap(importedAssets[i]);
            }
        }
    }
}
