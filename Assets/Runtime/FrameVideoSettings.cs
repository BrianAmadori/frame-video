using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The project's Frame Video settings, which Project Settings > Frame Video edits. They live in a FrameVideoSettings asset in a
    /// Resources folder, so they ship with builds and every teammate shares them. With no asset, <see cref="Current"/> holds the defaults.
    /// </summary>
    public class FrameVideoSettings : ScriptableObject
    {
        /// <summary>The asset's name in a Resources folder.</summary>
        public const string ResourceName = "FrameVideoSettings";

        /// <summary>The tooltip of a video's Load Type, on the importer and on the frame video.</summary>
        internal const string LoadTypeTooltip = "Whether the video plays from disk or from memory. "
            + "Auto loads it once a second surface plays it, if it fits the per-file limit and the budget in Project Settings > Frame Video. "
            + "Streaming plays it from disk, but reads the copy in memory once another surface has loaded it. "
            + "Compressed In Memory loads it when the first surface opens it, whatever its size, and warns when that passes the budget. "
            + "A surface's Compressed In Memory overrides it.";

        const long Megabyte = 1024 * 1024;

        [Tooltip("The largest video, in MB, that loads into memory when set to Auto. A larger Auto video always plays from disk. "
                 + "Videos set to Compressed In Memory ignore it.")]
        [Min(0)]
        public int maxAutoFileMegabytes = 32;

        [Tooltip("The most memory, in MB, that every video loaded into memory may hold together. Auto videos stop loading here. "
                 + "Videos set to Compressed In Memory still load past it, with a warning naming the loaded videos.")]
        [Min(0)]
        public int cacheBudgetMegabytes = 64;

        static FrameVideoSettings current;

        /// <summary>The project's settings: the asset in a Resources folder, or the defaults when there is none.</summary>
        public static FrameVideoSettings Current
        {
            get
            {
                if (current == null)
                    current = Load();

                return current;
            }
        }

        /// <summary>Loads the asset from Resources, or makes an instance with the defaults when there is none.</summary>
        internal static FrameVideoSettings Load()
        {
            FrameVideoSettings asset = Resources.Load<FrameVideoSettings>(ResourceName);
            if (asset != null)
                return asset;

            FrameVideoSettings defaults = CreateInstance<FrameVideoSettings>();
            defaults.name = ResourceName;
            defaults.hideFlags = HideFlags.DontSave;
            return defaults;
        }

        /// <summary>Makes <paramref name="settings"/> the current settings, as the settings page does when it creates the asset.</summary>
        internal static void SetCurrent(FrameVideoSettings settings)
        {
            current = settings;
        }

        /// <summary>
        /// Sets the stream cache's per-file limit and budget from these settings. It runs before the first scene loads in a player and in play mode,
        /// and after each script reload and settings edit in the editor. Code that sets <see cref="FrameVideoStreamCache"/>'s limits afterwards wins.
        /// </summary>
        public void Apply()
        {
            FrameVideoStreamCache.maxStreamSize = maxAutoFileMegabytes * Megabyte;
            FrameVideoStreamCache.maxHeldBytes = cacheBudgetMegabytes * Megabyte;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void ApplyBeforeSceneLoad()
        {
            current = null;
            Current.Apply();
        }

        void OnValidate()
        {
            // An edit in the asset's own inspector applies at once, as one in the settings page does.
            if (this == current)
                Apply();
        }
    }
}
