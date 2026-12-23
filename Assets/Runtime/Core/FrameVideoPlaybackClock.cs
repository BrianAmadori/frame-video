using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Moves a playback clock and finds the frame that it shows.
    /// </summary>
    /// <remarks>
    /// The clock is a position in the video in seconds, from 0 to the video's length.
    /// Forward, a position shows the frame that it falls in, as <see cref="FrameVideoTiming.FrameAt"/> does.
    /// Backward, the clock starts at the video's length, which shows the last frame, and goes down to 0.
    /// Each frame lasts as long as it does forward.
    /// </remarks>
    public static class FrameVideoPlaybackClock
    {
        /// <summary>How far a position can be from a frame boundary and still count as on it, in frames.</summary>
        const double BoundaryTolerance = 1e-6;

        /// <summary>Returns where playback starts: 0, or the video's length for a clock that plays backward.</summary>
        public static double StartOf(double length, bool isBackward)
        {
            return isBackward ? length : 0;
        }

        /// <summary>
        /// Returns the position where <paramref name="frame"/> starts to show, which is its end time when playing backward.
        /// </summary>
        public static double FrameStart(int frame, double framesPerSecond, bool isBackward)
        {
            return isBackward ? (frame + 1) / framesPerSecond : frame / framesPerSecond;
        }

        /// <summary>
        /// Returns the frame that <paramref name="position"/> shows. Outside the video, it follows <paramref name="wrap"/>.
        /// </summary>
        /// <remarks>
        /// Forward, frame f shows from f / fps to just below (f + 1) / fps. Backward, it shows from (f + 1) / fps down to just above f / fps.
        /// A position that misses a boundary by rounding counts as on it, so a seek to a frame's start shows that frame.
        /// </remarks>
        public static int FrameAt(double position, double framesPerSecond, int frameCount, FrameVideoWrap wrap, bool isBackward)
        {
            if (framesPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(framesPerSecond), framesPerSecond, "A frame video needs a frame rate above 0.");

            if (frameCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "A frame video needs at least one frame.");

            double frames = position * framesPerSecond;
            long frame = isBackward ? (long)Math.Ceiling(frames - BoundaryTolerance) - 1 : (long)Math.Floor(frames + BoundaryTolerance);

            if (wrap == FrameVideoWrap.Loop)
                return (int)((frame % frameCount + frameCount) % frameCount);

            if (frame <= 0)
                return 0;

            if (frame >= frameCount)
                return frameCount - 1;

            return (int)frame;
        }

        /// <summary>
        /// Returns the position of a seek, brought inside the video.
        /// </summary>
        /// <remarks>
        /// Hold keeps it between 0 and <paramref name="length"/>.
        /// Loop wraps it, and never returns the length forward or 0 backward, because playback wraps there too.
        /// </remarks>
        public static double Normalize(double position, double length, FrameVideoWrap wrap, bool isBackward)
        {
            if (wrap == FrameVideoWrap.Hold)
                return Math.Max(0, Math.Min(position, length));

            double wrapped = position - Math.Floor(position / length) * length;
            if (wrapped >= length)
                wrapped -= length;

            bool isAtStartBackward = isBackward && wrapped <= 0;
            if (isAtStartBackward)
                wrapped += length;

            return wrapped;
        }

        /// <summary>
        /// Moves <paramref name="position"/> by <paramref name="step"/> seconds, applies the wrap, and returns the new position.
        /// </summary>
        /// <remarks>
        /// The step is speed times time. Hold stops at 0 and at <paramref name="length"/>,
        /// and sets <paramref name="isFinished"/> when the step reaches the end that it goes to.
        /// Loop wraps when it reaches the length going up or 0 going down, and counts the wraps in <paramref name="loops"/>.
        /// A step of 0 never wraps, so a backward clock can wait at its start, which is the length.
        /// </remarks>
        public static double Advance(double position, double step, double length, FrameVideoWrap wrap, out int loops, out bool isFinished)
        {
            loops = 0;
            isFinished = false;
            double next = position + step;

            if (wrap == FrameVideoWrap.Hold)
            {
                bool reachesEnd = step > 0 && next >= length;
                bool reachesStart = step < 0 && next <= 0;
                isFinished = reachesEnd || reachesStart;
                return Math.Max(0, Math.Min(next, length));
            }

            bool passesEnd = step > 0 && next >= length;
            if (passesEnd)
            {
                long wraps = (long)Math.Floor(next / length);
                next -= wraps * length;

                if (next >= length)
                {
                    next -= length;
                    wraps++;
                }

                loops = (int)Math.Min(wraps, int.MaxValue);
                return next;
            }

            bool passesStart = next < 0 || (step < 0 && next <= 0);
            if (passesStart)
            {
                long wraps = (long)Math.Floor(-next / length) + 1;
                loops = (int)Math.Min(wraps, int.MaxValue);
                return next + wraps * length;
            }

            return next;
        }
    }
}
