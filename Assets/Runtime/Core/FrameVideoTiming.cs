using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Maps a playback time to the frame a frame video shows at that time.
    /// </summary>
    public static class FrameVideoTiming
    {
        /// <summary>The share of a frame within which a time counts as on a frame boundary.</summary>
        const double BoundaryMargin = 1e-6;
        /// <summary>
        /// Returns the index of the frame shown at <paramref name="time"/> seconds into the video.
        /// A frame shows from its own start time until the next frame's start time.
        /// Times outside the video follow <paramref name="wrap"/>: Hold shows frame 0 before the start and the last frame past the end,
        /// and Loop wraps both ways, so -0.5 s in a 2 s video shows the frame at 1.5 s.
        /// </summary>
        /// <param name="time">Playback time in seconds.</param>
        /// <param name="framesPerSecond">The video's frame rate. Must be above 0.</param>
        /// <param name="frameCount">The video's number of frames. Must be above 0.</param>
        /// <param name="wrap">What the video shows past its last frame.</param>
        public static int FrameAt(double time, double framesPerSecond, int frameCount, FrameVideoWrap wrap)
        {
            if (framesPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(framesPerSecond), framesPerSecond, "A frame video needs a frame rate above 0.");

            if (frameCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "A frame video needs at least one frame.");

            long frame = (long)Math.Floor(time * framesPerSecond);

            if (wrap == FrameVideoWrap.Loop)
                return (int)((frame % frameCount + frameCount) % frameCount);

            if (frame <= 0)
                return 0;

            if (frame >= frameCount)
                return frameCount - 1;

            return (int)frame;
        }

        /// <summary>
        /// The number of frames a motion bake stores from <paramref name="sourceFrameCount"/> decoded frames at <paramref name="interval"/>:
        /// frames 0, interval, 2 x interval and so on, plus the last decoded frame when it isn't among them, so the video ends on it.
        /// </summary>
        public static int MotionStoredFrameCount(int sourceFrameCount, int interval)
        {
            if (sourceFrameCount <= 0)
                return 0;

            int last = sourceFrameCount - 1;
            return last / interval + 1 + (last % interval != 0 ? 1 : 0);
        }

        /// <summary>
        /// The length in seconds of a video baked with motion: its decoded frames at the decode rate, the stored rate times the interval,
        /// the same as the source's, whatever the interval.
        /// </summary>
        public static double MotionLength(double framesPerSecond, int interval, int sourceFrameCount)
        {
            return sourceFrameCount / (framesPerSecond * interval);
        }

        /// <summary>
        /// The time in seconds at which stored frame <paramref name="frame"/> of a video baked with motion starts to show in the clock's direction:
        /// forward, its decoded frame's time; backward, the time the next stored frame starts, or the video's length for the last frame,
        /// where playing down first reaches it, as <see cref="FrameVideoPlaybackClock.FrameStart"/> does for other videos.
        /// Stored frames sit every <paramref name="interval"/> decoded frames, and the last one on the last decoded frame.
        /// </summary>
        public static double MotionFrameStart(int frame, double framesPerSecond, int interval, int frameCount, int sourceFrameCount, bool isBackward = false)
        {
            int last = frameCount - 1;
            double sourceFrame;
            if (!isBackward)
                sourceFrame = frame >= last ? sourceFrameCount - 1 : (double)frame * interval;
            else if (frame >= last)
                sourceFrame = sourceFrameCount;
            else
                sourceFrame = frame + 1 >= last ? sourceFrameCount - 1 : (double)(frame + 1) * interval;

            return sourceFrame / (framesPerSecond * interval);
        }

        /// <summary>
        /// Returns the stored frame a video baked with motion shows at <paramref name="time"/> seconds, and how far playback has moved from it
        /// toward the next stored frame, 0 to below 1. Stored frame k stands for decoded frame k x interval, and the last stored frame for the
        /// last decoded frame, which shows for one decoded frame's time, as in the source. So the pair before it can be shorter than the interval,
        /// and its fraction counts in its own decoded frames. The video lasts as long as its source: Hold shows the last frame alone from its
        /// decoded frame's time on and frame 0 before the start, and Loop repeats every <see cref="MotionLength"/>.
        /// A time within a millionth of a decoded frame of a stored frame's start counts as on it, so a seek to a frame's start shows that frame.
        /// Backward, as a clock that plays backward reads it, a frame shows from its <see cref="MotionFrameStart"/> backward down to just above its
        /// forward start, Loop wraps into just above 0 up to the length, so the length shows the last frame, and the fraction is 0, since the fields run forward.
        /// </summary>
        /// <param name="time">Playback time in seconds.</param>
        /// <param name="framesPerSecond">The stored frame rate, the decode rate divided by <paramref name="interval"/>. Must be above 0.</param>
        /// <param name="frameCount">The number of stored frames.</param>
        /// <param name="interval">How many decoded frames a stored frame stands for.</param>
        /// <param name="sourceFrameCount">The number of decoded frames.</param>
        /// <param name="wrap">What the video shows past its last frame.</param>
        /// <param name="isBackward">True for a clock that plays backward.</param>
        /// <param name="fraction">Receives how far playback is from the returned frame toward the next.</param>
        public static int MotionPositionAt(double time, double framesPerSecond, int frameCount, int interval, int sourceFrameCount, FrameVideoWrap wrap,
            bool isBackward, out double fraction)
        {
            if (framesPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(framesPerSecond), framesPerSecond, "A frame video needs a frame rate above 0.");

            if (frameCount <= 0 || interval <= 0 || sourceFrameCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "A motion video needs stored frames, an interval and decoded frames.");

            fraction = 0;
            int last = frameCount - 1;
            double position = time * framesPerSecond * interval;

            if (isBackward)
            {
                if (wrap == FrameVideoWrap.Loop)
                {
                    position -= Math.Floor(position / sourceFrameCount) * sourceFrameCount;
                    if (position <= BoundaryMargin)
                        position += sourceFrameCount;
                }

                if (position > sourceFrameCount - 1 + BoundaryMargin)
                    return last;

                if (position <= BoundaryMargin)
                    return 0;

                int shown = (int)Math.Ceiling((position - BoundaryMargin) / interval) - 1;
                return Math.Max(0, Math.Min(shown, last - 1));
            }

            if (wrap == FrameVideoWrap.Loop)
                position -= Math.Floor(position / sourceFrameCount) * sourceFrameCount;

            if (position <= 0)
                return 0;

            if (position >= sourceFrameCount - 1 - BoundaryMargin)
                return last;

            int frame = Math.Min((int)Math.Floor((position + BoundaryMargin) / interval), last);
            int start = frame * interval;
            int gap = frame == last - 1 ? sourceFrameCount - 1 - start : interval;
            fraction = gap > 0 ? Math.Max(0, Math.Min((position - start) / gap, 1)) : 0;
            return frame;
        }

        /// <summary>
        /// Returns the video time that plays a video backward at <paramref name="time"/> seconds:
        /// the middle of the frame that mirrors the frame forward playback would show.
        /// Time 0 shows the last frame, and each frame lasts as long as it does forward.
        /// Pass the result to <see cref="FrameAt"/>, which applies the wrap past frame 0.
        /// </summary>
        /// <param name="time">The backward playback time in seconds.</param>
        /// <param name="framesPerSecond">The video's frame rate. Must be above 0.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        public static double Reverse(double time, double framesPerSecond, int frameCount)
        {
            long forwardFrame = (long)Math.Floor(time * framesPerSecond);
            long mirroredFrame = frameCount - 1 - forwardFrame;
            return (mirroredFrame + 0.5) / framesPerSecond;
        }

        /// <summary>
        /// Returns the middle of the last frame that starts before <paramref name="time"/>: the frame still showing
        /// just before playback reaches <paramref name="time"/>, such as the last frame a Timeline clip showed before its end.
        /// A time on a frame boundary gives the frame before the boundary, and a time inside a frame gives that frame.
        /// Pass the result to <see cref="Reverse"/> or <see cref="FrameAt"/> as a playback time.
        /// </summary>
        /// <param name="time">The playback time in seconds that ends the frame.</param>
        /// <param name="framesPerSecond">The video's frame rate. Must be above 0.</param>
        public static double MiddleOfFrameBefore(double time, double framesPerSecond)
        {
            if (framesPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(framesPerSecond), framesPerSecond, "A frame video needs a frame rate above 0.");

            // The small margin keeps a time that falls on a boundary only by rounding, such as 15.35 s at 20 fps, on that boundary.
            long frameAfter = (long)Math.Ceiling(time * framesPerSecond - BoundaryMargin);
            return (frameAfter - 1 + 0.5) / framesPerSecond;
        }

    }
}
