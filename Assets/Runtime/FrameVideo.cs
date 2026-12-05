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
    /// The frames live in a stream file beside the asset, with the asset's name and the .fvstream extension.
    /// Make one with Assets > Create > Frame Video on a video file or a folder of images,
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

        [Tooltip("The GUID of the source the frames were baked from: a video file or a folder of images.")]
        public string sourceGuid;

        [Tooltip("A GUID string that names the stream file in a build. The first bake writes it.")]
        public string streamId;

        [Tooltip("A hash of the source's contents and the bake settings, which tells when the bake is stale.")]
        public string bakeHash;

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
        /// The full path of the stream file that holds the frames, or null when the video has none to read.
        /// In the editor, it is the file beside the asset. In a build, it is StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream,
        /// which the build step copies there.
        /// </summary>
        public string streamPath
        {
            get
            {
                if (streamPathOverride != null)
                    return streamPathOverride;

#if UNITY_EDITOR
                string assetPath = streamAssetPath;
                if (assetPath == null)
                    return null;

                return Path.GetFullPath(FileUtil.GetPhysicalPath(assetPath));
#else
                string buildPath = FrameVideoBuildPath.Of(streamId);
                if (buildPath == null)
                    return null;

                return Path.Combine(Application.streamingAssetsPath, buildPath);
#endif
            }
        }

#if UNITY_EDITOR
        /// <summary>
        /// The project path of the stream file beside the asset, such as Assets/Ember_FrameVideo.fvstream,
        /// or null when the video isn't saved as an asset.
        /// </summary>
        public string streamAssetPath
        {
            get
            {
                string assetPath = AssetDatabase.GetAssetPath(this);
                if (string.IsNullOrEmpty(assetPath))
                    return null;

                return StreamAssetPathOf(assetPath);
            }
        }

        /// <summary>
        /// Returns the project path of the stream file that belongs beside the frame video asset at <paramref name="assetPath"/>.
        /// </summary>
        public static string StreamAssetPathOf(string assetPath)
        {
            return Path.ChangeExtension(assetPath, FrameVideoStreamFormat.FileExtension);
        }
#endif
    }
}
