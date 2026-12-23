using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds the frame that a frame video shows at a playback time.
    /// </summary>
    public static class FrameVideoTiming
    {
        /// <summary>How far a time can be from a frame boundary and still count as on it, in frames.</summary>
        const double BoundaryMargin = 1e-6;
        /// <summary>
        /// Returns the index of the frame that shows at <paramref name="time"/>. Each frame shows until the next one starts.
        /// </summary>
        /// <param name="time">Playback time in seconds.</param>
        /// <param name="framesPerSecond">The video's frame rate. Must be above 0.</param>
        /// <param name="frameCount">The video's number of frames. Must be above 0.</param>
        /// <param name="wrap">
        /// Hold shows frame 0 before the start and the last frame past the end.
        /// Loop wraps both ways, so -0.5 s in a 2 s video shows the frame at 1.5 s.
        /// </param>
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
        /// Returns how many of the decoded frames a motion bake stores.
        /// </summary>
        /// <remarks>
        /// It stores frames 0, interval, 2 x interval and so on. It adds the last frame when it isn't one of them, so the video ends on it.
        /// </remarks>
        public static int MotionStoredFrameCount(int sourceFrameCount, int interval)
        {
            if (sourceFrameCount <= 0)
                return 0;

            int last = sourceFrameCount - 1;
            return last / interval + 1 + (last % interval != 0 ? 1 : 0);
        }

        /// <summary>
        /// Returns the length in seconds of a video baked with motion, which is the same as its source's.
        /// </summary>
        /// <remarks>
        /// <paramref name="framesPerSecond"/> is the rate of the stored frames, not of the decoded ones.
        /// </remarks>
        public static double MotionLength(double framesPerSecond, int interval, int sourceFrameCount)
        {
            return sourceFrameCount / (framesPerSecond * interval);
        }

        /// <summary>
        /// Returns the time in seconds when a stored frame of a video baked with motion starts to show.
        /// </summary>
        /// <remarks>
        /// Backward, that is when the next stored frame starts, or the video's length for the last frame.
        /// <paramref name="framesPerSecond"/> is the rate of the stored frames, not of the decoded ones.
        /// </remarks>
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
        /// Returns the stored frame that a video baked with motion shows at <paramref name="time"/>.
        /// </summary>
        /// <remarks>
        /// Stored frame k is decoded frame k x interval, and the last stored frame is the last decoded frame.
        /// So the last motion pair can be shorter than the interval, and its fraction counts over its own length.
        /// The last frame shows for the time of one decoded frame, so the video lasts as long as its source (<see cref="MotionLength"/>).
        /// A time within a millionth of a decoded frame from a stored frame's start counts as on it, so a seek to that start shows that frame.
        /// </remarks>
        /// <param name="time">Playback time in seconds.</param>
        /// <param name="framesPerSecond">The stored frame rate: the decoded rate divided by <paramref name="interval"/>. Must be above 0.</param>
        /// <param name="frameCount">How many stored frames the video has.</param>
        /// <param name="interval">How many decoded frames each stored frame stands for.</param>
        /// <param name="sourceFrameCount">How many decoded frames the source has.</param>
        /// <param name="wrap">
        /// Hold shows frame 0 before the start and the last frame past the end. Loop repeats every <see cref="MotionLength"/>.
        /// </param>
        /// <param name="isBackward">
        /// True for a clock that plays backward.
        /// A frame then shows from its backward <see cref="MotionFrameStart"/> down to just above its forward one.
        /// With Loop, both time 0 and the video's length show the last frame.
        /// </param>
        /// <param name="fraction">
        /// Receives how far playback is from the returned frame toward the next one, from 0 to below 1.
        /// It is 0 on the last frame, which shows alone. Backward it is always 0, because the motion fields run forward.
        /// </param>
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
        /// Returns the video time that plays a video backward at <paramref name="time"/> seconds.
        /// Pass it to <see cref="FrameAt"/>, which applies the wrap.
        /// </summary>
        /// <remarks>
        /// It is the middle of the mirrored frame. Time 0 shows the last frame, and each frame lasts as long as it does forward.
        /// </remarks>
        /// <param name="time">The backward playback time in seconds.</param>
        /// <param name="framesPerSecond">The video's frame rate. Must be above 0.</param>
        /// <param name="frameCount">How many frames the video has.</param>
        public static double Reverse(double time, double framesPerSecond, int frameCount)
        {
            long forwardFrame = (long)Math.Floor(time * framesPerSecond);
            long mirroredFrame = frameCount - 1 - forwardFrame;
            return (mirroredFrame + 0.5) / framesPerSecond;
        }

        /// <summary>
        /// Returns the middle of the last frame that starts before <paramref name="time"/>.
        /// </summary>
        /// <remarks>
        /// A time on a frame boundary gives the frame before it, and a time inside a frame gives that frame.
        /// Pass the result to <see cref="Reverse"/> or <see cref="FrameAt"/> as a playback time.
        /// </remarks>
        /// <param name="time">The playback time in seconds when the frame ends.</param>
        /// <param name="framesPerSecond">The video's frame rate. Must be above 0.</param>
        public static double MiddleOfFrameBefore(double time, double framesPerSecond)
        {
            if (framesPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(framesPerSecond), framesPerSecond, "A frame video needs a frame rate above 0.");

            // Subtract the margin, or rounding could push 0.28 s at 25 fps past its boundary.
            long frameAfter = (long)Math.Ceiling(time * framesPerSecond - BoundaryMargin);
            return (frameAfter - 1 + 0.5) / framesPerSecond;
        }

    }
}
