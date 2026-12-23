using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A Timeline track that shows <see cref="FrameVideoClip"/>s on the <see cref="FrameVideoSurface"/> it is bound to.
    /// </summary>
    /// <remarks>
    /// When clips overlap, the later one shows, with no crossfade.
    /// The frame depends only on the timeline time, never on where the playhead was before. The surface stays empty before the track's first clip.
    /// Between clips and after the last one, it shows the last frame of the latest clip that ended, as that clip showed it.
    /// A clip whose extrapolation (Hold or Loop, for instance) covers the time shows its own frame instead.
    /// While the track drives a surface, the surface doesn't play or show its own video, and clears a frame of it that was already showing.
    /// The surface goes back to its own video when the director stops or the track is bound elsewhere.
    /// A clip with no baked video is skipped, as if it weren't there.
    /// </remarks>
    [TrackColor(0.95f, 0.55f, 0.15f)]
    [TrackBindingType(typeof(FrameVideoSurface))]
    [TrackClipType(typeof(FrameVideoClip))]
    public class FrameVideoTrack : TrackAsset
    {
        /// <inheritdoc />
        public override Playable CreateTrackMixer(PlayableGraph graph, GameObject go, int inputCount)
        {
            ScriptPlayable<FrameVideoMixer> mixer = ScriptPlayable<FrameVideoMixer>.Create(graph, inputCount);

            List<FrameVideoMixer.ClipSpan> spans = new List<FrameVideoMixer.ClipSpan>();
            foreach (TimelineClip clip in GetClips())
            {
                if (clip.asset is FrameVideoClip frameVideoClip)
                    spans.Add(FrameVideoMixer.ClipSpan.Of(clip, frameVideoClip));
            }

            mixer.GetBehaviour().clipSpans = spans.ToArray();
            return mixer;
        }
    }
}
