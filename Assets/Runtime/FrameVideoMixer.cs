using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The mixer of a <see cref="FrameVideoTrack"/>. Each frame it shows, on the bound surface, the frame the track has
    /// at the current timeline time, whatever time it showed before, so scrubbing back and forth gives the same frames.
    /// When clips overlap, the later one shows. When no clip plays, the surface shows the last frame of the latest clip
    /// that ended, or nothing before the track's first clip.
    /// </summary>
    sealed class FrameVideoMixer : PlayableBehaviour
    {
        /// <summary>
        /// Where one clip of the track sits on the timeline and what it shows at its end, so the mixer can show the frame a clip
        /// left behind without reading a playable that no longer plays, whose time can be stale.
        /// </summary>
        internal struct ClipSpan
        {
            /// <summary>The clip's start on the timeline, in seconds.</summary>
            public double start;

            /// <summary>The clip's end on the timeline, in seconds.</summary>
            public double end;

            /// <summary>The clip's local time at its end: its clip-in offset plus its duration at its speed multiplier.</summary>
            public double endClipTime;

            /// <summary>The clip's video, which may be missing or not baked.</summary>
            public FrameVideo video;

            /// <summary>Whether the clip plays its video backward.</summary>
            public bool reverse;

            /// <summary>The span of <paramref name="clip"/>, whose asset is <paramref name="asset"/>.</summary>
            public static ClipSpan Of(TimelineClip clip, FrameVideoClip asset)
            {
                return new ClipSpan
                {
                    start = clip.start,
                    end = clip.end,
                    endClipTime = clip.clipIn + clip.duration * clip.timeScale,
                    video = asset.video,
                    reverse = asset.reverse,
                };
            }
        }

        /// <summary>The track's clips, set by <see cref="FrameVideoTrack.CreateTrackMixer"/>. Empty for a track with no clips.</summary>
        internal ClipSpan[] clipSpans = new ClipSpan[0];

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
            {
                surface.Show(video, (float)time);
                return;
            }

            if (TryFindEndedClip(clipSpans, TimelineTime(playable), out video, out time))
            {
                surface.Show(video, (float)time);
                return;
            }

            // Before the track's first clip. Showing nothing keeps the surface driven, so its own video stays off too.
            surface.Show(null, 0);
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
        /// A clip plays inside its span, and outside it when its extrapolation, such as Hold or Loop, gives it weight.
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

        /// <summary>
        /// Finds the frame a track shows when no clip plays at <paramref name="timelineTime"/>: the last frame of the clip with
        /// a baked video that ended latest at or before that time, as the clip showed it just before its end.
        /// Of two clips that end together, the one that starts later counts.
        /// </summary>
        /// <param name="spans">The track's clips.</param>
        /// <param name="timelineTime">The timeline time in seconds.</param>
        /// <param name="video">The ended clip's video.</param>
        /// <param name="time">The video time in the middle of the clip's last frame, counted back from the video's end for a reversed clip.</param>
        /// <returns>True when a clip ended, false before the track's first clip.</returns>
        internal static bool TryFindEndedClip(ClipSpan[] spans, double timelineTime, out FrameVideo video, out double time)
        {
            bool isFound = false;
            ClipSpan latest = default;

            foreach (ClipSpan span in spans)
            {
                bool hasFrames = span.video != null && span.video.isBaked;
                if (!hasFrames || span.end > timelineTime)
                    continue;

                bool isLater = !isFound || span.end > latest.end || (span.end == latest.end && span.start >= latest.start);
                if (!isLater)
                    continue;

                latest = span;
                isFound = true;
            }

            if (!isFound)
            {
                video = null;
                time = 0;
                return false;
            }

            double lastFrameClipTime = FrameVideoTiming.MiddleOfFrameBefore(latest.endClipTime, latest.video.framesPerSecond);
            video = latest.video;
            time = FrameVideoClipBehaviour.VideoTimeAt(latest.video, latest.reverse, lastFrameClipTime);
            return true;
        }

        /// <summary>
        /// The time of the timeline that owns <paramref name="mixer"/>: its director's time, or the graph's root playable time
        /// when the graph has no director. The mixer's own time isn't used, since Timeline doesn't keep it in step.
        /// </summary>
        static double TimelineTime(Playable mixer)
        {
            PlayableGraph graph = mixer.GetGraph();
            if (graph.GetResolver() is PlayableDirector director)
                return director.time;

            return graph.GetRootPlayable(0).GetTime();
        }

        void Release()
        {
            if (drivenSurface != null)
                drivenSurface.RemoveDriver(drivenGraph);

            drivenSurface = null;
        }
    }
}
