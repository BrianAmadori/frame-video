using System;
using System.Collections.Generic;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>Holds the project's Frame Video settings and the Load Type of each video, in an asset in a Resources folder.</summary>
    /// <remarks>
    /// Edit the settings in Project Settings > Frame Video, and a Load Type in the video's inspector.
    /// Builds include the asset, and the whole team shares it. Without it, <see cref="Current"/> returns the defaults, where every video is Auto.
    /// </remarks>
    public class FrameVideoSettings : ScriptableObject
    {
        /// <summary>The asset's name in a Resources folder.</summary>
        public const string ResourceName = "FrameVideoSettings";

        /// <summary>The tooltip of a video's Load Type, in the video's inspector.</summary>
        internal const string LoadTypeTooltip = "Auto: loads the video into memory when several surfaces play it.\n"
            + "Streaming: plays from disk.\n"
            + "Compressed In Memory: always loads into memory. Use it for loops that must not hitch.";

        const long Megabyte = 1024 * 1024;

        [Tooltip("Larger videos play from disk.")]
        [Min(0)]
        public int maxAutoFileMegabytes = 32;

        [Tooltip("Once videos in memory use this much, the rest play from disk.")]
        [Min(0)]
        public int cacheBudgetMegabytes = 64;

        [Tooltip("Load Types set in each video's inspector.")]
        [SerializeField]
        List<FrameVideoLoadTypeEntry> loadTypes = new List<FrameVideoLoadTypeEntry>();

        static FrameVideoSettings current;

        /// <summary>Returns the project's settings, or the defaults when there isn't an asset.</summary>
        public static FrameVideoSettings Current
        {
            get
            {
                if (current == null)
                    current = Load();

                return current;
            }
        }

        /// <summary>Loads the asset from Resources, or creates an instance with the defaults.</summary>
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

        /// <summary>Makes <paramref name="settings"/> the current settings.</summary>
        internal static void SetCurrent(FrameVideoSettings settings)
        {
            current = settings;
        }

        /// <summary>Returns the Load Type of the video with this <paramref name="streamId"/>, or Auto when it has no entry.</summary>
        public FrameVideoLoadType LoadTypeOf(string streamId)
        {
            int index = IndexOf(streamId);
            return index < 0 ? FrameVideoLoadType.Auto : loadTypes[index].loadType;
        }

        /// <summary>
        /// Sets the Load Type of the video with this <paramref name="streamId"/>. Returns true when it changed. The caller has to save the asset.
        /// </summary>
        /// <remarks>Auto removes the video's entry, because a video without one is Auto.</remarks>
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

        /// <summary>Sets the limits of <see cref="FrameVideoStreamCache"/> from these settings.</summary>
        /// <remarks>
        /// It runs before the first scene loads, in a player and in play mode. In the editor, it also runs after a script reload or a settings edit.
        /// To use other limits, set them from code after that.
        /// </remarks>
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
            // Apply edits from the asset's own inspector at once.
            if (this == current)
                Apply();
        }
    }

    /// <summary>The Load Type of one video, the one with the same <see cref="FrameVideo.streamId"/>.</summary>
    [Serializable]
    public struct FrameVideoLoadTypeEntry
    {
        public string streamId;
        public FrameVideoLoadType loadType;
    }
}
