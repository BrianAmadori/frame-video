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
    /// When clips overlap, the later clip shows, with no crossfade.
    /// The frame shown depends only on the timeline time, never on where the playhead was before:
    /// before the track's first clip the surface shows nothing, and between clips and after the last one it shows
    /// the last frame of the latest clip that ended, as that clip showed it at its end. A clip whose extrapolation
    /// covers the time, such as Hold or Loop, shows its own frame instead.
    /// While the track drives a surface, the surface neither plays nor shows its own video, and a frame of its own video
    /// that was showing goes. When the director stops or the track is bound elsewhere, the surface goes back to its own video.
    /// A clip with no baked video does nothing, as if it weren't there.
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
