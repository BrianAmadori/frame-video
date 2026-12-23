using System;
using System.IO;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A video baked into BC1 or BC7 frames, which a <see cref="FrameVideoSurface"/> shows.
    /// </summary>
    /// <remarks>
    /// It is the main object of a video file that the Frame Video importer imports. The import bakes the frames into a stream file
    /// among Unity's import results, so only the video file and its .meta go into version control.
    /// For a format that Unity imports, set the importer in the video's inspector, with Assets > Create > Frame Video, or by dropping the video on a frame video field.
    /// An image folder is first encoded into a video file beside it.
    /// </remarks>
    public class FrameVideo : ScriptableObject
    {
        [Header("Bake settings")]
        [Tooltip("The largest width or height of a baked frame. A larger source scales down to fit, keeping its aspect.")]
        [Min(4)]
        public int maxSize = 2048;

        [Tooltip("The frames per second the baked frames play at. 0 keeps the video's own frame rate.")]
        [Min(0)]
        public float frameRate = 30;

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

        [Tooltip("The source video's own frame rate, whatever Frame Rate says, or 0 when ffprobe couldn't read it. For a GIF, the rate that shows each frame for its delay.")]
        public float sourceFramesPerSecond;

        [Tooltip("The stream file's size in bytes after every pass, the file a build copies, or 0 when the video isn't baked.")]
        public long streamBytes;

        [Tooltip("The compressed texture format of the baked frames.")]
        public TextureFormat textureFormat;

        [Tooltip("How many decoded frames each stored frame stands for when the video baked with motion, or 0 when it stores every frame.")]
        public int motionInterval;

        [Tooltip("The number of decoded frames a motion bake's stored frames stand for, which sets the video's length, or 0 without motion.")]
        public int motionSourceFrames;

        [Tooltip("What the motion bake stored: the fields' share of the file and the share of blocks that warp rather than crossfade. Empty without motion.")]
        public string motionResult;

        [Tooltip("The lossless pass the bake kept and the stream's size as a share of the unpacked frames, with the pass it was compared against.")]
        public string losslessPassResult;

        [Tooltip("The GUID of the image folder the video was encoded from, or empty when it was a video from the start.")]
        public string encodedFromGuid;

        [Tooltip("The H.264 CRF the video was encoded at from its image folder: lower is better quality and a larger file.")]
        public int encodeQuality;

        [Tooltip("The frames per second the video was encoded at from its image folder: the rate the images play at.")]
        public float encodeFrameRate;

        [Tooltip("The stops of light the video's EXR images got before they became 8-bit color, or 0 for other images.")]
        public float encodeExposure;

        [Tooltip("The name of the stream file in a build: the GUID of the video file.")]
        public string streamId;

        /// <summary>Copies every bake setting from <paramref name="settings"/>.</summary>
        internal void ApplySettings(in FrameVideoBakeSettings settings)
        {
            maxSize = settings.maxSize;
            frameRate = settings.frameRate;
            format = settings.format;
            filterMode = settings.filterMode;
            blackThreshold = settings.blackThreshold;
            wrap = settings.wrap;
            losslessPass = settings.losslessPass;
            compressionStrength = settings.compressionStrength;
            interpolateMotion = settings.interpolateMotion;
            motionBias = settings.motionBias;
            motionSearchRange = settings.motionSearchRange;
            motionBlockSize = settings.motionBlockSize;
            storedFrameInterval = settings.storedFrameInterval;
            encodedFromGuid = settings.encodedFromGuid;
            encodeQuality = settings.encodeQuality;
            encodeFrameRate = settings.encodeFrameRate;
            encodeExposure = settings.encodeExposure;
        }

        /// <summary>The video's length in seconds.</summary>
        /// <remarks>A video baked with motion lasts as long as its decoded frames, which is the source's length.</remarks>
        public float length
        {
            get
            {
                if (framesPerSecond <= 0)
                    return 0;

                if (hasMotionTiming)
                    return (float)FrameVideoTiming.MotionLength(framesPerSecond, motionInterval, motionSourceFrames);

                return frameCount / framesPerSecond;
            }
        }

        /// <summary>True when the video baked with motion, so its stored frames follow <see cref="FrameVideoTiming.MotionPositionAt"/>.</summary>
        internal bool hasMotionTiming => motionInterval > 0 && motionSourceFrames > 0;

        /// <summary>A path that replaces <see cref="streamPath"/>, so a test can read a stream file baked outside the project.</summary>
        [NonSerialized]
        internal string streamPathOverride;

        /// <summary>True once a bake has written frames for this video.</summary>
        public bool isBaked => frameCount > 0 && framesPerSecond > 0;

        /// <summary>
        /// Returns the index of the frame shown at <paramref name="time"/> seconds, following <see cref="wrap"/> past the end.
        /// </summary>
        /// <remarks>Call it only on a baked video.</remarks>
        public int FrameAt(float time)
        {
            if (hasMotionTiming)
                return FrameVideoTiming.MotionPositionAt(time, framesPerSecond, frameCount, motionInterval, motionSourceFrames, wrap, false, out double _);

            return FrameVideoTiming.FrameAt(time, framesPerSecond, frameCount, wrap);
        }

        /// <summary>
        /// The full path of the stream file that holds the frames, or null when there is none.
        /// </summary>
        /// <remarks>
        /// In the editor, it is the stream file that the latest import of the video file wrote among Unity's import results, or null when that import didn't bake.
        /// An import that writes different frames writes them to a new file, so the path changes with them.
        /// In a build, it is StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream, which the build step copies there.
        /// </remarks>
        public string streamPath
        {
            get
            {
                if (streamPathOverride != null)
                    return streamPathOverride;

#if UNITY_EDITOR
                return FrameVideoArtifacts.StreamPathOf(streamId);
#else
                // Build the path once per stream ID, as surfaces read it every frame.
                bool isBuilt = buildStreamPathValue != null && buildStreamPathId == streamId;
                if (isBuilt)
                    return buildStreamPathValue;

                string buildPath = FrameVideoBuildPath.Of(streamId);
                if (buildPath == null)
                    return null;

                buildStreamPathValue = Path.Combine(Application.streamingAssetsPath, buildPath);
                buildStreamPathId = streamId;
                return buildStreamPathValue;
#endif
            }
        }

#if !UNITY_EDITOR
        /// <summary>The stream file's path in a build, built from <see cref="buildStreamPathId"/>.</summary>
        [NonSerialized]
        string buildStreamPathValue;

        /// <summary>The stream ID that <see cref="buildStreamPathValue"/> was built from.</summary>
        [NonSerialized]
        string buildStreamPathId;
#endif
    }
}
