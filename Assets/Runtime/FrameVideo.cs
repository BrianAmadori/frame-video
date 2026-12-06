using System;
using System.IO;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Brian.FrameVideo
{
    /// <summary>
    /// A video baked into BC1 or BC7 frames, which a <see cref="FrameVideoSurface"/> shows.
    /// The frames live in a stream file each machine bakes into its Library folder, so only the source video goes into version control.
    /// Make one with Assets > Create > Frame Video on a video file, or on a folder of images, which is first encoded into a video beside it,
    /// or by dropping either on a frame video field.
    /// </summary>
    public class FrameVideo : ScriptableObject
    {
        [Header("Bake settings")]
        [Tooltip("The largest width or height of a baked frame. A larger source scales down to fit, keeping its aspect.")]
        [Min(4)]
        public int maxSize = 2048;

        [Tooltip("The frames per second the baked frames play at. 0 keeps a video file's own frame rate. A folder of images needs a rate above 0.")]
        [Min(0)]
        public float frameRate = 30;

        [Tooltip("The compressed format of the baked frames. Auto picks BC7 when the source has alpha, otherwise BC1.")]
        public FrameVideoFormat format = FrameVideoFormat.Auto;

        [Tooltip("How the frame texture samples between pixels.")]
        public FilterMode filterMode = FilterMode.Bilinear;

        [Tooltip("In an opaque video, a 4x4 block whose every channel is at or below this value counts as black and isn't stored.")]
        [Range(0, 255)]
        public int blackThreshold;

        [Tooltip("What the video shows past its last frame: Hold keeps the last frame, Loop starts again from the first.")]
        public FrameVideoWrap wrap = FrameVideoWrap.Hold;

        [Header("Bake result")]
        [Tooltip("The frame width in pixels, padded to a multiple of 4.")]
        public int width;

        [Tooltip("The frame height in pixels, padded to a multiple of 4.")]
        public int height;

        [Tooltip("The width of the source picture inside the padded frame.")]
        public int contentWidth;

        [Tooltip("The height of the source picture inside the padded frame.")]
        public int contentHeight;

        [Tooltip("The number of baked frames.")]
        public int frameCount;

        [Tooltip("The frames per second the frames were baked at.")]
        public float framesPerSecond;

        [Tooltip("The compressed texture format of the baked frames.")]
        public TextureFormat textureFormat;

        [Tooltip("The GUID of the video file the frames were baked from.")]
        public string sourceGuid;

        [Tooltip("The GUID of the image folder the source video was encoded from, or empty when the source was a video from the start.")]
        public string encodedFromGuid;

        [Tooltip("The H.264 CRF the source video was encoded at from its image folder: lower is better quality and a larger file.")]
        public int encodeQuality;

        [Tooltip("The frames per second the source video was encoded at from its image folder: the rate the images play at.")]
        public float encodeFrameRate;

        [Tooltip("The name of the stream file, in the Library folder and in a build. The editor keeps it equal to the asset's GUID.")]
        public string streamId;

        [Tooltip("A hash of the source's contents and the bake settings, which tells when the bake is stale.")]
        public string bakeHash;

        /// <summary>
        /// Counts the bakes that replaced the stream file since the editor loaded. A reader reopens the file when it changes,
        /// as after a bake that keeps <see cref="bakeHash"/> but writes new frames.
        /// </summary>
        [NonSerialized]
        public int streamRevision;

        /// <summary>The video's length in seconds.</summary>
        public float length
        {
            get
            {
                if (framesPerSecond <= 0)
                    return 0;

                return frameCount / framesPerSecond;
            }
        }

        /// <summary>A stream file path that replaces <see cref="streamPath"/>, so tests can read a stream baked outside the project.</summary>
        [NonSerialized]
        internal string streamPathOverride;

        /// <summary>True once a bake has written frames for this video.</summary>
        public bool isBaked => frameCount > 0 && framesPerSecond > 0;

        /// <summary>
        /// Returns the index of the frame shown at <paramref name="time"/> seconds, following <see cref="wrap"/> past the end.
        /// Call it only on a baked video.
        /// </summary>
        public int FrameAt(float time)
        {
            return FrameVideoTiming.FrameAt(time, framesPerSecond, frameCount, wrap);
        }

        /// <summary>
        /// The full path of the stream file that holds the frames, or null when the video has no stream ID yet.
        /// In the editor, it is Library/FrameVideos/&lt;streamId&gt;.fvstream, a file each machine bakes for itself and git never holds.
        /// In a build, it is StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream, which the build step copies there.
        /// </summary>
        public string streamPath
        {
            get
            {
                if (streamPathOverride != null)
                    return streamPathOverride;

#if UNITY_EDITOR
                // A video file's own frame video has its stream among the file's import results. A frame video asset file has it in Library/FrameVideos.
                string importedPath = FrameVideoArtifacts.StreamPathOf(streamId);
                if (importedPath != null)
                    return importedPath;

                return LibraryStreamPathOf(streamId);
#else
                string buildPath = FrameVideoBuildPath.Of(streamId);
                if (buildPath == null)
                    return null;

                return Path.Combine(Application.streamingAssetsPath, buildPath);
#endif
            }
        }

#if UNITY_EDITOR
        /// <summary>The folder, relative to the project folder, that holds the editor's baked stream files.</summary>
        public const string LibraryStreamFolder = "Library/FrameVideos";

        /// <summary>
        /// Returns the full path of the editor's stream file named <paramref name="streamId"/>,
        /// &lt;project&gt;/Library/FrameVideos/&lt;streamId&gt;.fvstream, or null when the stream ID is empty.
        /// </summary>
        public static string LibraryStreamPathOf(string streamId)
        {
            string fileName = FrameVideoBuildPath.FileName(streamId);
            if (fileName == null)
                return null;

            return Path.GetFullPath(Path.Combine(LibraryStreamFolder, fileName));
        }

        /// <summary>
        /// The stream ID this frame video's asset calls for: its asset GUID, so every asset, a copy included, has a stream of its own.
        /// Null when the video isn't saved as an asset.
        /// </summary>
        public string assetStreamId
        {
            get
            {
                string assetPath = AssetDatabase.GetAssetPath(this);
                if (string.IsNullOrEmpty(assetPath))
                    return null;

                return AssetDatabase.AssetPathToGUID(assetPath);
            }
        }
#endif
    }
}
