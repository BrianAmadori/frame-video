using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A clip on a <see cref="FrameVideoTrack"/> that shows one <see cref="FrameVideo"/> on the track's surface.
    /// Dropping a frame video on a Frame Video track makes a clip sized to the video's length.
    /// The clip's speed multiplier and clip-in offset change which frame shows at each time,
    /// and <see cref="reverse"/> plays the video backward, since Timeline allows no negative speed.
    /// </summary>
    public class FrameVideoClip : PlayableAsset, ITimelineClipAsset
    {
        [Tooltip("The frame video the clip shows.")]
        public FrameVideo video;

        [Tooltip("Play the video backward: the clip starts on the video's last frame and ends on its first. Past the video's start, its Wrap holds frame 0 or loops.")]
        public bool reverse;

        /// <inheritdoc />
        public ClipCaps clipCaps => ClipCaps.ClipIn | ClipCaps.SpeedMultiplier | ClipCaps.Extrapolation;

        /// <summary>The video's length, so a new clip sizes itself to it. A clip with no baked video keeps Timeline's default length.</summary>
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
    /// The playable behind a <see cref="FrameVideoClip"/>. It carries the clip's video and direction to the track's mixer.
    /// Timeline sets its time to the clip's local time, with the clip-in offset and speed multiplier applied.
    /// </summary>
    sealed class FrameVideoClipBehaviour : PlayableBehaviour
    {
        public FrameVideo video;
        public bool reverse;

        /// <summary>The video time shown at the clip's local time <paramref name="clipTime"/>: the same time, or counted back from the video's end.</summary>
        public double VideoTimeAt(double clipTime)
        {
            return VideoTimeAt(video, reverse, clipTime);
        }

        /// <summary>
        /// The video time a clip of <paramref name="clipVideo"/> shows at its local time <paramref name="clipTime"/>:
        /// the same time, or counted back from the video's end when <paramref name="isReversed"/>.
        /// </summary>
        public static double VideoTimeAt(FrameVideo clipVideo, bool isReversed, double clipTime)
        {
            if (!isReversed)
                return clipTime;

            return FrameVideoTiming.Reverse(clipTime, clipVideo.framesPerSecond, clipVideo.frameCount);
        }
    }
}
