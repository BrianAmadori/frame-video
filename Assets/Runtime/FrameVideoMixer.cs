using UnityEngine.Playables;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The mixer of a <see cref="FrameVideoTrack"/>. Each frame it shows the playing clip's frame on the bound surface.
    /// When clips overlap, the later one shows. When no clip plays, it shows nothing new, so the last frame stays.
    /// </summary>
    sealed class FrameVideoMixer : PlayableBehaviour
    {
        /// <summary>The surface this mixer told it drives, until a rebind, a cleared binding or the playable's destruction.</summary>
        FrameVideoSurface drivenSurface;

        /// <summary>The graph the mixer named when it took <see cref="drivenSurface"/>.</summary>
        PlayableGraph drivenGraph;

        public override void ProcessFrame(Playable playable, FrameData info, object playerData)
        {
            FrameVideoSurface surface = playerData as FrameVideoSurface;

            if (surface != drivenSurface)
            {
                Release();

                if (surface != null)
                {
                    drivenGraph = playable.GetGraph();
                    surface.AddDriver(drivenGraph);
                    drivenSurface = surface;
                }
            }

            if (surface == null)
                return;

            if (TryFindShownClip(playable, out FrameVideo video, out double time))
                surface.Show(video, (float)time);
        }

        public override void OnPlayableDestroy(Playable playable)
        {
            // Unity calls this in play mode, as when a shot is destroyed while its director plays. It doesn't when a graph
            // that is only evaluated stops, such as a Timeline preview, so the surface also checks the graph's validity itself.
            Release();
        }

        /// <summary>
        /// Finds the clip a track mixer shows now: the last input, by clip start, that plays and has a baked video.
        /// Timeline sorts a track's clips by start before it connects them, so a later input is a later clip.
        /// </summary>
        /// <param name="mixer">The track's mixer playable.</param>
        /// <param name="video">The shown clip's video.</param>
        /// <param name="time">The shown video time in seconds: the clip's local time with its clip-in offset and speed multiplier applied,
        /// counted back from the video's end for a reversed clip.</param>
        /// <returns>True when a clip plays, false when the track is between clips.</returns>
        internal static bool TryFindShownClip(Playable mixer, out FrameVideo video, out double time)
        {
            for (int i = mixer.GetInputCount() - 1; i >= 0; i--)
            {
                if (mixer.GetInputWeight(i) <= 0)
                    continue;

                Playable input = mixer.GetInput(i);
                bool isClip = input.IsValid() && input.GetPlayableType() == typeof(FrameVideoClipBehaviour);
                if (!isClip)
                    continue;

                FrameVideoClipBehaviour clip = ((ScriptPlayable<FrameVideoClipBehaviour>)input).GetBehaviour();

                // A clip with no video, or one not baked yet, does nothing, as if it weren't there.
                bool hasFrames = clip.video != null && clip.video.isBaked;
                if (!hasFrames)
                    continue;

                video = clip.video;
                time = clip.VideoTimeAt(input.GetTime());
                return true;
            }

            video = null;
            time = 0;
            return false;
        }

        void Release()
        {
            if (drivenSurface != null)
                drivenSurface.RemoveDriver(drivenGraph);

            drivenSurface = null;
        }
    }
}
