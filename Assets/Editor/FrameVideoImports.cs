using System;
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
        const string BakeOnImportLimitKey = "Brian.FrameVideo.BakeOnImportLimitMegabytes";

        /// <summary>The default of <see cref="bakeOnImportLimitBytes"/>, in megabytes.</summary>
        internal const int DefaultBakeOnImportLimitMegabytes = 64;

        /// <summary>The most frame video names the bake offer lists before it counts the rest.</summary>
        const int MaxListedNames = 5;

        /// <summary>The GUIDs of the video files whose next import bakes even while baking is paused, as the user asked for those bakes.</summary>
        static readonly HashSet<string> ForcedBakeGuids = new HashSet<string>();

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

        /// <summary>
        /// The largest file, in bytes, in a format Unity doesn't import, such as .mkv, that bakes as soon as it lands in the project.
        /// A larger one imports unbaked, and its inspector's Bake bakes it. Set in Preferences > Frame Video, in whole megabytes, for every project
        /// of this user. A change applies to later imports. Files whose importer the user sets to Frame Video always bake, since that is the user asking.
        /// </summary>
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
        /// Makes the next import of the video file <paramref name="guid"/> bake even while baking is paused, for a bake the user asked for,
        /// as with Bake, Apply or an encode.
        /// </summary>
        internal static void ForceNextBake(string guid)
        {
            if (!string.IsNullOrEmpty(guid))
                ForcedBakeGuids.Add(guid);
        }

        /// <summary>
        /// True when the import of the video file <paramref name="guid"/> that calls it may bake: baking isn't paused, or the user asked for this bake.
        /// <paramref name="isForced"/> says whether the user asked, which also bakes a file over <see cref="bakeOnImportLimitBytes"/>.
        /// Uses up the request <see cref="ForceNextBake"/> made.
        /// </summary>
        internal static bool CanBake(string guid, out bool isForced)
        {
            isForced = ForcedBakeGuids.Remove(guid);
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

            string guid = AssetDatabase.AssetPathToGUID(videoPath);

            if (isImported)
            {
                ApproveBake(videoPath);
                ForceNextBake(guid);
                AssetDatabase.ImportAsset(videoPath, ImportAssetOptions.ForceUpdate);
            }
            else
            {
                // A GIF's wrap comes from its loop count on this first import, as when the user picks Frame Video in the importer dropdown.
                ForceNextBake(guid);
                AssetDatabase.SetImporterOverride<FrameVideoImporter>(videoPath);
            }

            return AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        }

        /// <summary>
        /// Records in the .meta of the video file at <paramref name="videoPath"/> that the user asked for its bake, so every later import bakes it,
        /// even over <see cref="bakeOnImportLimitBytes"/>, on a fresh clone too.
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

        /// <summary>
        /// True when the import of the GIF at <paramref name="assetPath"/> by <paramref name="importer"/> is its first as a frame video,
        /// so its wrap still has to come from its loop count.
        /// </summary>
        internal static bool NeedsWrapFromSource(string assetPath, FrameVideoImporter importer)
        {
            return IsGif(assetPath) && !importer.wrapSettled;
        }

        /// <summary>
        /// Sets the wrap of the GIF at <paramref name="gifPath"/> from its loop count, once: Loop for a GIF that loops at least once, Hold for one that plays once.
        /// Records that in its .meta, so a wrap the user picks later stays through re-imports and fresh clones, then imports it again, which bakes it.
        /// </summary>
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

        /// <summary>The wrap that matches the loop count of the GIF at <paramref name="gifPath"/>, or Hold when the file can't be read.</summary>
        static FrameVideoWrap GifWrap(string gifPath)
        {
            try
            {
                using (FileStream file = File.OpenRead(FrameVideoSources.PhysicalPath(gifPath)))
                    return GifTiming.Wrap(GifTiming.Read(file).loopCount);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                // The bake reads the file again, and logs why it fails.
                return FrameVideoWrap.Hold;
            }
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

            // The user asked for these bakes, so an earlier cancel doesn't hold them back.
            isBakingPaused = false;
            BakeUnbaked();
        }

        /// <summary>
        /// Imports again, without asking, every frame video that isn't baked, since Unity keeps an import's result until its file or settings change.
        /// Leaves out the files <see cref="FrameVideoImporter.IsHeldByBakeOnImportLimit"/> holds back, which wait for their own Bake button.
        /// Stops when the user cancels a bake. Does nothing while baking is paused or ffmpeg is missing.
        /// </summary>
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

        /// <summary>
        /// Returns the frame videos that aren't baked and that the offer bakes: every one but those over the bake-on-import limit
        /// whose bake the user hasn't asked for yet.
        /// </summary>
        internal static List<FrameVideo> FindUnbaked()
        {
            return FrameVideoSources.FindAll().FindAll(video => !video.isBaked && !FrameVideoImporter.IsHeldByBakeOnImportLimit(AssetDatabase.GetAssetPath(video)));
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

    /// <summary>
    /// Sets a GIF's wrap from its loop count right after its first import as a frame video, however the importer was set:
    /// with Create > Frame Video or in the importer dropdown of its inspector.
    /// </summary>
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
