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
    /// Between clips and after the last one, the surface keeps showing the last frame a clip showed:
    /// the track never clears its surface while its director's graph lives.
    /// While the track drives a surface, the surface neither plays nor shows its own video, and a frame of its own video
    /// that was showing goes. When the director stops or the track is bound elsewhere, the surface goes back to its own video.
    /// A clip with no baked video does nothing.
    /// </remarks>
    [TrackColor(0.95f, 0.55f, 0.15f)]
    [TrackBindingType(typeof(FrameVideoSurface))]
    [TrackClipType(typeof(FrameVideoClip))]
    public class FrameVideoTrack : TrackAsset
    {
        /// <inheritdoc />
        public override Playable CreateTrackMixer(PlayableGraph graph, GameObject go, int inputCount)
        {
            return ScriptPlayable<FrameVideoMixer>.Create(graph, inputCount);
        }
    }
}
