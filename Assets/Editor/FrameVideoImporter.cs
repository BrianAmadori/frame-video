using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Imports a video file as a frame video: the import bakes the video's frames, and the file's main object is a <see cref="FrameVideo"/>.
    /// It is the importer of every file in a format Unity doesn't import, such as .mkv, which bakes on import up to <see cref="FrameVideoImports.bakeOnImportLimitBytes"/>.
    /// A file Unity imports, such as an .mp4 or a .gif, uses it once its importer is set to Frame Video, in the importer dropdown of its inspector,
    /// with Assets > Create > Frame Video, or with <see cref="AssetDatabase.SetImporterOverride{T}"/>.
    /// The bake settings live in the video's .meta file, and the stream file in Unity's import results.
    /// </summary>
    // FrameVideoSources reads both lists from this attribute, so the two can't drift apart. ffmpeg decodes every format, so any of them bakes the same way.
    // .ts is left out: projects hold TypeScript files with that extension. Rename an MPEG-TS video to .m2ts, or remux it with ffmpeg -i in.ts -c copy out.m2ts.
    [ScriptedImporter(ImporterVersion,
        new[] { "mkv", "flv", "m2ts", "mxf", "apng" },                          // Unity imports none of these
        new[] { "asf", "avi", "dv", "m4v", "mov", "mp4", "mpg", "mpeg",
                "ogv", "vp8", "webm", "wmv", "gif" })]                          // Unity imports these: opt in per file
    public sealed class FrameVideoImporter : ScriptedImporter
    {
        /// <summary>The extensions, without the dot, of the formats Unity doesn't import, whose files this importer imports by default.</summary>
        internal static readonly string[] DefaultExtensions = typeof(FrameVideoImporter).GetCustomAttribute<ScriptedImporterAttribute>().fileExtensions ?? new string[0];

        /// <summary>The extensions, without the dot, of the formats Unity imports, whose files this importer imports once the user sets it.</summary>
        internal static readonly string[] OverrideExtensions = typeof(FrameVideoImporter).GetCustomAttribute<ScriptedImporterAttribute>().overrideFileExtensions ?? new string[0];

        /// <summary>
        /// Changes whenever an import writes different frames from the same video and settings, so Unity bakes every frame video again.
        /// It follows the version a stream without motion is written as, so a new format for those re-bakes every stream. Version 5 only adds motion,
        /// which bakes when a video's settings turn it on, so it re-bakes nothing. Raise the last digits for a bake change within one format.
        /// </summary>
        const int ImporterVersion = FrameVideoStreamFormat.VersionWithoutMotion * 1000 + 3;

        /// <summary>The identifier of the frame video among the import's objects.</summary>
        const string VideoIdentifier = "video";

        [Tooltip("The largest width or height of a baked frame. A larger video scales down to fit, keeping its aspect.")]
        [Min(4)]
        public int maxSize = 2048;

        [Tooltip("The frames per second the baked frames play at. 0 keeps the video's own frame rate, or the images' rate for a video encoded from images.")]
        [Min(0)]
        public float frameRate;

        [Tooltip("The compressed format of the baked frames. Auto picks BC7 when the video has alpha, otherwise BC1.")]
        public FrameVideoFormat format = FrameVideoFormat.Auto;

        [Tooltip("How the frame texture samples between pixels.")]
        public FilterMode filterMode = FilterMode.Bilinear;

        [Tooltip("In an opaque video, a 4x4 block whose every channel is at or below this value counts as black and isn't stored.")]
        [Range(0, 255)]
        public int blackThreshold;

        [Tooltip("What the video shows past its last frame: Hold keeps the last frame, Loop starts again from the first.")]
        public FrameVideoWrap wrap = FrameVideoWrap.Hold;

        [Tooltip("How the bake packs each frame without loss. Auto packs with Boludin and with LZ4, and keeps the smaller.")]
        public FrameVideoLosslessPass losslessPass = FrameVideoLosslessPass.Auto;

        [Tooltip("Trades a little picture quality for a smaller file, using RDO compression. 0 = off. 8 = barely noticeable. 16 = a good default for filmed footage. Artifacts may show on large smooth gradients, such as skies. Higher values shrink the file more and show more. Any value above 0 makes bakes slower. BC7 videos ignore it.")]
        [Min(0)]
        public int compressionStrength;

        [Tooltip("Bakes every Nth frame plus a small motion field per pair, and plays the frames between them by warping and blending the stored ones. "
                 + "Suits smoke, liquid, caustics and filmed motion. Sparks and small particles gain nothing, so leave it off for them.")]
        public bool interpolateMotion;

        [Tooltip("How much better motion must rebuild the real frames than a crossfade before a block keeps it, in percent. "
                 + "0 keeps motion wherever it is better. Positive values favor crossfade, safer on particles; negative values favor motion.")]
        [Range(-50, 50)]
        public int motionBias;

        [Tooltip("The longest motion between two stored frames the bake looks for. 32 finds faster motion and takes about 2 to 4 times longer.")]
        public FrameVideoMotionSearchRange motionSearchRange = FrameVideoMotionSearchRange.Pixels16;

        [Tooltip("The size of the blocks that each get one motion vector. 16 makes a field a quarter the size, and follows motion less closely.")]
        public FrameVideoMotionBlockSize motionBlockSize = FrameVideoMotionBlockSize.Pixels8;

        [Tooltip("Keeps every Nth decoded frame. With a Frame Rate of 30 and 2, the file stores 15 frames per second and the shader rebuilds the rest.")]
        [Range(FrameVideoMotion.MinInterval, FrameVideoMotion.MaxInterval)]
        public int storedFrameInterval = FrameVideoMotion.MinInterval;

        [Tooltip("The GUID of the image folder this video was encoded from, or empty when it was a video from the start.")]
        public string encodedFromGuid;

        [Tooltip("The H.264 CRF this video was encoded at from its image folder: lower is better quality and a larger file.")]
        public int encodeQuality;

        [Tooltip("The frames per second this video was encoded at from its image folder: the rate the images play at.")]
        public float encodeFrameRate;

        [Tooltip("Stops of light added to an EXR folder's images before they become 8-bit color: +1 doubles the light, -1 halves it. "
                 + "Light still above 1 clips to white. Other images ignore it.")]
        public float encodeExposure;

        [Tooltip("True once the user asked for this video's bake, with Bake, Apply or Create > Frame Video. It then bakes on every import, "
                 + "on a fresh clone too, even when it is over the bake-on-import limit.")]
        [HideInInspector]
        public bool bakeApproved;

        [Tooltip("True once a GIF's wrap was set from its loop count, on its first import as a frame video. A wrap the user picks afterwards stays.")]
        [HideInInspector]
        public bool wrapSettled;

        /// <summary>Every bake setting, as the frame video the import makes keeps them.</summary>
        internal FrameVideoBakeSettings bakeSettings => new FrameVideoBakeSettings
        {
            maxSize = maxSize,
            frameRate = frameRate,
            format = format,
            filterMode = filterMode,
            blackThreshold = blackThreshold,
            wrap = wrap,
            losslessPass = losslessPass,
            compressionStrength = compressionStrength,
            interpolateMotion = interpolateMotion,
            motionBias = motionBias,
            motionSearchRange = motionSearchRange,
            motionBlockSize = motionBlockSize,
            storedFrameInterval = storedFrameInterval,
            encodedFromGuid = encodedFromGuid,
            encodeQuality = encodeQuality,
            encodeFrameRate = encodeFrameRate,
            encodeExposure = encodeExposure,
        };

        /// <summary>
        /// True when the asset at <paramref name="assetPath"/> is a video file that imports as a frame video: one in a format Unity doesn't import,
        /// unless another importer is set for it, or one whose importer is set to Frame Video.
        /// </summary>
        public static bool IsImportedBy(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            Type importerOverride = AssetDatabase.GetImporterOverride(assetPath);
            if (importerOverride != null)
                return importerOverride == typeof(FrameVideoImporter);

            return HasDefaultExtension(assetPath);
        }

        /// <summary>True when <paramref name="path"/> names a file in a format Unity doesn't import, which this importer imports by default.</summary>
        public static bool HasDefaultExtension(string path)
        {
            string extension = Path.GetExtension(path ?? "").TrimStart('.').ToLowerInvariant();
            return Array.IndexOf(DefaultExtensions, extension) >= 0;
        }

        /// <summary>
        /// True when the video file at <paramref name="assetPath"/> is in a format this importer imports by default
        /// and larger than <see cref="FrameVideoImports.bakeOnImportLimitBytes"/>.
        /// </summary>
        public static bool IsOverBakeOnImportLimit(string assetPath)
        {
            if (!HasDefaultExtension(assetPath))
                return false;

            FileInfo file = new FileInfo(FrameVideoSources.PhysicalPath(assetPath));
            return file.Exists && file.Length > FrameVideoImports.bakeOnImportLimitBytes;
        }

        /// <summary>
        /// True when the import of the video file at <paramref name="assetPath"/> leaves it unbaked for its size: it is over the bake-on-import limit,
        /// and the user hasn't asked for its bake yet. Its inspector's Bake bakes it, and from then on every import bakes it.
        /// </summary>
        public static bool IsHeldByBakeOnImportLimit(string assetPath)
        {
            bool isApproved = AssetImporter.GetAtPath(assetPath) is FrameVideoImporter importer && importer.bakeApproved;
            return !isApproved && IsOverBakeOnImportLimit(assetPath);
        }

        /// <summary>
        /// Writes the .meta file of the video file at <paramref name="videoFile"/>, not yet imported, so its first import uses this importer
        /// instead of Unity's video importer. Returns the GUID it gave the file.
        /// </summary>
        /// <param name="videoFile">The video file's full path, inside the project's Assets folder.</param>
        internal static string WriteMeta(string videoFile)
        {
            // Unity names an importer override as assembly:namespace:type, and ignores any other form.
            Type type = typeof(FrameVideoImporter);
            string guid = GUID.Generate().ToString();
            File.WriteAllText(videoFile + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nimporterOverride: {type.Assembly.GetName().Name}:{type.Namespace}:{type.Name}\n");
            return guid;
        }

        public override void OnImportAsset(AssetImportContext ctx)
        {
            string guid = AssetDatabase.AssetPathToGUID(ctx.assetPath);
            bool hasFfmpeg = FrameVideoFfmpeg.TryFind(out string ffmpegPath, out string ffprobePath, out FrameVideoFfmpeg.Location _);

            // The probe runs on every import, so a video that doesn't bake, as one over the bake-on-import limit, shows its rate too.
            float sourceFramesPerSecond = 0;
            if (hasFfmpeg)
                sourceFramesPerSecond = ProbeFramesPerSecond(ffprobePath, ctx.assetPath);

            FrameVideo MakeUnbaked()
            {
                FrameVideo made = ScriptableObject.CreateInstance<FrameVideo>();
                made.name = Path.GetFileNameWithoutExtension(ctx.assetPath);
                made.ApplySettings(bakeSettings);
                made.sourceFramesPerSecond = sourceFramesPerSecond;
                made.streamId = guid;
                return made;
            }

            FrameVideo video = MakeUnbaked();
            if (!hasFfmpeg)
            {
                ctx.LogImportWarning($"{ctx.assetPath} isn't baked: ffmpeg wasn't found. Install it from the video's inspector, or set its path in Preferences > Frame Video.");
            }
            else if (FrameVideoImports.NeedsWrapFromSource(ctx.assetPath, this))
            {
                // A GIF's first import as a frame video waits for its wrap: FrameVideoGifWrap sets it from the loop count right after this import,
                // and the import that follows bakes it once. A bake the user asked for stays asked for until then.
            }
            else if (guid == FrameVideoImports.deferredBakeGuid)
            {
                // The caller sets this new video's settings next, and the import that follows bakes it once, with them.
            }
            else if (!FrameVideoImports.CanBake(guid, out bool isForced))
            {
                ctx.LogImportWarning($"{ctx.assetPath} isn't baked: a bake was canceled in this editor session, so imports don't bake. Click Bake in the video's inspector.");
            }
            else if (!isForced && !bakeApproved && IsOverBakeOnImportLimit(ctx.assetPath))
            {
                // A large file the user only dropped into the project waits for its Bake button, which the inspector shows beside the limit.
                // Once the user asked for its bake, bakeApproved in the .meta keeps every later import baking it.
            }
            else
            {
                // The bake writes a temp file, which becomes the import's stream only once every frame is baked,
                // so a canceled or failed bake leaves the import without one.
                string tempPath = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());

                try
                {
                    FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, FrameVideoSources.PhysicalPath(ctx.assetPath), tempPath);
                    if (result == FrameVideoBakeResult.Canceled)
                    {
                        FrameVideoImports.isBakingPaused = true;
                        ctx.LogImportWarning($"{ctx.assetPath} isn't baked: its bake was canceled, so imports in this editor session don't bake. Click Bake in the video's inspector.");
                    }

                    if (result == FrameVideoBakeResult.Baked)
                    {
                        string outputPath = ctx.GetOutputArtifactFilePath(FrameVideoStreamFormat.FileExtension.TrimStart('.'));
                        FrameVideoFileRetry.WhileLocked(() => File.Copy(tempPath, outputPath, true));

                        // Measured on the file the build copies, once every pass has run, so a pass added later can't make it stale.
                        video.streamBytes = new FileInfo(outputPath).Length;
                    }
                }
                catch (Exception exception)
                {
                    // An exception that left the import would leave the video file with no main object, so every reference to its frame video
                    // would read Missing. The import keeps an unbaked frame video instead.
                    ctx.LogImportError($"{ctx.assetPath} isn't baked: {exception.GetType().Name}: {exception.Message}");
                    DestroyImmediate(video);
                    video = MakeUnbaked();
                }
                finally
                {
                    FrameVideoFileRetry.DeleteLeftover(tempPath);
                }
            }

            ctx.AddObjectToAsset(VideoIdentifier, video);
            ctx.SetMainObject(video);
        }

        /// <summary>
        /// Returns the source's own frame rate, as the bake reads it, or 0 when ffprobe can't read the file. The bake that follows logs why.
        /// </summary>
        static float ProbeFramesPerSecond(string ffprobePath, string assetPath)
        {
            try
            {
                return FrameVideoBaker.ProbeSource(ffprobePath, FrameVideoSources.PhysicalPath(assetPath)).framesPerSecond;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// Forgets the stream files found for frame videos once any asset imports, since an import writes its stream to a new file.
    /// An edit-mode surface then reads the new frames on its next update.
    /// </summary>
    class FrameVideoImportWatcher : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            FrameVideoArtifacts.ForgetAll();
            EditorApplication.QueuePlayerLoopUpdate();
        }
    }
}
