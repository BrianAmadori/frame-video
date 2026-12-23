using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shows a <see cref="FrameVideoTrack"/>'s clips on the bound surface. The frame depends only on the timeline time.
    /// </summary>
    sealed class FrameVideoMixer : PlayableBehaviour
    {
        /// <summary>
        /// Where a clip sits on the timeline, and what it shows at its end.
        /// </summary>
        /// <remarks>Don't read the time of an ended clip from its playable, because it can be stale.</remarks>
        internal struct ClipSpan
        {
            /// <summary>The clip's start on the timeline, in seconds.</summary>
            public double start;

            /// <summary>The clip's end on the timeline, in seconds.</summary>
            public double end;

            /// <summary>The clip's local time at its end, in seconds, with its clip-in offset and speed multiplier.</summary>
            public double endClipTime;

            /// <summary>The clip's video. It can be null or unbaked.</summary>
            public FrameVideo video;

            /// <summary>Whether the clip plays its video backward.</summary>
            public bool reverse;

            /// <summary>Returns the span of <paramref name="clip"/>, whose asset is <paramref name="asset"/>.</summary>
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

        /// <summary>The track's clips. Empty for a track with no clips.</summary>
        internal ClipSpan[] clipSpans = new ClipSpan[0];

        /// <summary>The surface that this mixer drives, or null while the track has no surface bound.</summary>
        FrameVideoSurface drivenSurface;

        /// <summary>The graph that drives <see cref="drivenSurface"/>. <see cref="FrameVideoSurface.RemoveDriver"/> needs the same one.</summary>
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

            // Clear the surface, or scrubbing back leaves a clip's frame on it.
            surface.Show(null, 0);
        }

        public override void OnPlayableDestroy(Playable playable)
        {
            // Unity skips this for evaluate-only graphs (Timeline previews), so the surface checks the graph too.
            Release();
        }

        /// <summary>
        /// Finds the last clip, by start time, that plays now and has a baked video.
        /// </summary>
        /// <remarks>A clip also plays outside its span while its extrapolation (Hold or Loop, for instance) gives it weight.</remarks>
        /// <param name="mixer">The track's mixer playable.</param>
        /// <param name="video">The video of that clip.</param>
        /// <param name="time">The video time to show, in seconds. A reversed clip counts it back from the video's end.</param>
        /// <returns>True when a clip with a baked video plays.</returns>
        internal static bool TryFindShownClip(Playable mixer, out FrameVideo video, out double time)
        {
            // Go backward for the latest clip, because Timeline sorts them by start.
            for (int i = mixer.GetInputCount() - 1; i >= 0; i--)
            {
                if (mixer.GetInputWeight(i) <= 0)
                    continue;

                Playable input = mixer.GetInput(i);
                bool isClip = input.IsValid() && input.GetPlayableType() == typeof(FrameVideoClipBehaviour);
                if (!isClip)
                    continue;

                FrameVideoClipBehaviour clip = ((ScriptPlayable<FrameVideoClipBehaviour>)input).GetBehaviour();

                // Skip a clip with no baked video.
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
        /// Finds the last frame of the latest clip with a baked video that has ended by <paramref name="timelineTime"/>.
        /// </summary>
        /// <remarks>When two clips end together, picks the one that starts later.</remarks>
        /// <param name="spans">The track's clips.</param>
        /// <param name="timelineTime">The timeline time in seconds.</param>
        /// <param name="video">The ended clip's video.</param>
        /// <param name="time">The middle of that frame, in video seconds. A reversed clip counts it back from the video's end.</param>
        /// <returns>True when a clip with a baked video has ended.</returns>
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
        /// Returns the timeline's time in seconds. Don't use the mixer's own time, because Timeline doesn't keep it in step.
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
