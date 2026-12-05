using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A clip on a <see cref="FrameVideoTrack"/> that shows one <see cref="FrameVideo"/> on the track's surface.
    /// Dropping a frame video on a Frame Video track makes a clip sized to the video's length.
    /// The clip's speed multiplier and clip-in offset change which frame shows at each time.
    /// </summary>
    public class FrameVideoClip : PlayableAsset, ITimelineClipAsset
    {
        [Tooltip("The frame video the clip shows.")]
        public FrameVideo video;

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
            playable.GetBehaviour().video = video;
            return playable;
        }
    }

    /// <summary>
    /// The playable behind a <see cref="FrameVideoClip"/>. It carries the clip's video to the track's mixer.
    /// Timeline sets its time to the clip's local time, with the clip-in offset and speed multiplier applied.
    /// </summary>
    sealed class FrameVideoClipBehaviour : PlayableBehaviour
    {
        public FrameVideo video;
    }
}
