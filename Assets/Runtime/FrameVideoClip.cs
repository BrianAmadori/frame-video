using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A clip on a <see cref="FrameVideoTrack"/> that shows one <see cref="FrameVideo"/> on the track's surface.
    /// </summary>
    /// <remarks>
    /// Dropping a frame video on a Frame Video track creates a clip as long as the video.
    /// The clip's speed multiplier and clip-in offset change which frame shows at each time.
    /// Use <see cref="reverse"/> to play the video backward, because Timeline doesn't allow a negative speed.
    /// </remarks>
    public class FrameVideoClip : PlayableAsset, ITimelineClipAsset
    {
        [Tooltip("The frame video the clip shows.")]
        public FrameVideo video;

        [Tooltip("Play the video backward: the clip starts on the video's last frame and ends on its first. Past the video's start, its Wrap holds frame 0 or loops.")]
        public bool reverse;

        /// <inheritdoc />
        public ClipCaps clipCaps => ClipCaps.ClipIn | ClipCaps.SpeedMultiplier | ClipCaps.Extrapolation;

        /// <summary>The video's length in seconds, or Timeline's default length without a baked video.</summary>
        public override double duration
        {
            get
            {
                bool hasLength = video != null && video.isBaked;
                if (!hasLength)
                    return base.duration;

                return video.length;
            }
        }

        /// <inheritdoc />
        public override Playable CreatePlayable(PlayableGraph graph, GameObject owner)
        {
            ScriptPlayable<FrameVideoClipBehaviour> playable = ScriptPlayable<FrameVideoClipBehaviour>.Create(graph);
            FrameVideoClipBehaviour behaviour = playable.GetBehaviour();
            behaviour.video = video;
            behaviour.reverse = reverse;
            return playable;
        }
    }

    /// <summary>
    /// Passes a <see cref="FrameVideoClip"/>'s video and direction to the track's mixer.
    /// </summary>
    /// <remarks>Timeline sets the playable's time to the clip's local time, with the clip-in offset and speed multiplier applied.</remarks>
    sealed class FrameVideoClipBehaviour : PlayableBehaviour
    {
        public FrameVideo video;
        public bool reverse;

        /// <summary>
        /// Returns the video time that this clip shows at its local time <paramref name="clipTime"/>, in seconds.
        /// </summary>
        public double VideoTimeAt(double clipTime)
        {
            return VideoTimeAt(video, reverse, clipTime);
        }

        /// <summary>
        /// Returns the video time that a clip shows at its local time <paramref name="clipTime"/>, in seconds.
        /// A reversed clip counts back from the video's end.
        /// </summary>
        public static double VideoTimeAt(FrameVideo clipVideo, bool isReversed, double clipTime)
        {
            if (!isReversed)
                return clipTime;

            return FrameVideoTiming.Reverse(clipTime, clipVideo.framesPerSecond, clipVideo.frameCount);
        }
    }
}
