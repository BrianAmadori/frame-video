using System;
using System.Collections.Generic;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The project's Frame Video settings, which Project Settings > Frame Video edits, and each video's Load Type, which the video's inspector edits.
    /// They live in a FrameVideoSettings asset in a Resources folder, so they ship with builds and every teammate shares them.
    /// With no asset, <see cref="Current"/> holds the defaults, where every video is Auto.
    /// </summary>
    public class FrameVideoSettings : ScriptableObject
    {
        /// <summary>The asset's name in a Resources folder.</summary>
        public const string ResourceName = "FrameVideoSettings";

        /// <summary>The tooltip of a video's Load Type, in the video's inspector.</summary>
        internal const string LoadTypeTooltip = "Whether the video plays from disk or from memory. "
            + "Auto loads it once a second surface plays it, if it fits the per-file limit and the budget in Project Settings > Frame Video. "
            + "Streaming plays it from disk, but a surface that opens it after another surface started loading it reads the copy in memory. "
            + "Compressed In Memory loads it when the first surface opens it, whatever its size, and warns when that passes the budget. "
            + "A surface's Compressed In Memory overrides it. "
            + "It's saved in the Frame Video settings asset, not the import settings, so changing it doesn't bake the video again.";

        const long Megabyte = 1024 * 1024;

        [Tooltip("The largest video, in MB, that loads into memory when set to Auto. A larger Auto video always plays from disk. "
                 + "Videos set to Compressed In Memory ignore it.")]
        [Min(0)]
        public int maxAutoFileMegabytes = 32;

        [Tooltip("The most memory, in MB, that every video loaded into memory may hold together. Auto videos stop loading here. "
                 + "Videos set to Compressed In Memory still load past it, with a warning naming the loaded videos.")]
        [Min(0)]
        public int cacheBudgetMegabytes = 64;

        [Tooltip("Each video's Load Type, by the video's GUID. A video with no entry is Auto. The video's inspector edits them.")]
        [SerializeField]
        List<FrameVideoLoadTypeEntry> loadTypes = new List<FrameVideoLoadTypeEntry>();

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

        /// <summary>The Load Type of the video whose GUID is <paramref name="streamId"/>: its entry's, or Auto with no entry.</summary>
        public FrameVideoLoadType LoadTypeOf(string streamId)
        {
            int index = IndexOf(streamId);
            return index < 0 ? FrameVideoLoadType.Auto : loadTypes[index].loadType;
        }

        /// <summary>
        /// Sets the Load Type of the video whose GUID is <paramref name="streamId"/>. Auto removes its entry, so the asset lists only the videos
        /// set otherwise. Returns whether anything changed. Saving the asset is the caller's job.
        /// </summary>
        public bool SetLoadType(string streamId, FrameVideoLoadType loadType)
        {
            if (string.IsNullOrEmpty(streamId))
                throw new ArgumentException("A video's load type needs its stream id.", nameof(streamId));

            int index = IndexOf(streamId);
            if (index >= 0 && loadTypes[index].loadType == loadType)
                return false;

            if (index < 0 && loadType == FrameVideoLoadType.Auto)
                return false;

            if (loadType == FrameVideoLoadType.Auto)
                loadTypes.RemoveAt(index);
            else if (index >= 0)
                loadTypes[index] = new FrameVideoLoadTypeEntry { streamId = streamId, loadType = loadType };
            else
                loadTypes.Add(new FrameVideoLoadTypeEntry { streamId = streamId, loadType = loadType });

            return true;
        }

        int IndexOf(string streamId)
        {
            if (string.IsNullOrEmpty(streamId))
                return -1;

            for (int i = 0; i < loadTypes.Count; i++)
            {
                if (loadTypes[i].streamId == streamId)
                    return i;
            }

            return -1;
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

    /// <summary>One video's Load Type in <see cref="FrameVideoSettings"/>, keyed by the video's GUID, its <see cref="FrameVideo.streamId"/>.</summary>
    [Serializable]
    public struct FrameVideoLoadTypeEntry
    {
        public string streamId;
        public FrameVideoLoadType loadType;
    }
}
