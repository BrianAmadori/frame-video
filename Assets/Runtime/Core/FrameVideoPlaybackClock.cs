using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The arithmetic of a surface's playback clock: a position in the video in seconds, from 0 to its length,
    /// that playback moves by speed times time, and the frame each position shows.
    /// </summary>
    /// <remarks>
    /// Forward, a position shows the frame it falls in, as <see cref="FrameVideoTiming.FrameAt"/> does.
    /// Backward, a clock started at a negative speed shows frames as a reversed clip does: the start, the video's length,
    /// shows the last frame, and each frame lasts one frame length on the way down.
    /// </remarks>
    public static class FrameVideoPlaybackClock
    {
        /// <summary>How far, in frames, a position may fall short of a frame boundary and still count as on it, so a seek to a frame's start shows that frame.</summary>
        const double BoundaryTolerance = 1e-6;

        /// <summary>The position playback starts from: 0, or the video's length for a clock that plays backward.</summary>
        public static double StartOf(double length, bool isBackward)
        {
            return isBackward ? length : 0;
        }

        /// <summary>
        /// The position where <paramref name="frame"/> starts to show in the clock's direction:
        /// its start time forward, and its end time backward, where playing down first reaches it.
        /// </summary>
        public static double FrameStart(int frame, double framesPerSecond, bool isBackward)
        {
            return isBackward ? (frame + 1) / framesPerSecond : frame / framesPerSecond;
        }

        /// <summary>
        /// Returns the frame that <paramref name="position"/> shows. Forward, frame floor(position x fps). Backward, frame ceil(position x fps) - 1,
        /// so frame f shows from (f + 1) / fps down to just above f / fps. Out-of-range frames follow <paramref name="wrap"/>.
        /// </summary>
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
        /// Brings a position a seek asks for into the video. Hold keeps it between 0 and <paramref name="length"/>.
        /// Loop wraps it, into 0 up to just below the length forward, and just above 0 up to the length backward, as playback lands there.
        /// </summary>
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
        /// Moves <paramref name="position"/> by <paramref name="step"/> seconds (speed times time) and returns the new position.
        /// Hold stops at 0 or at <paramref name="length"/> and sets <paramref name="isFinished"/> when the step reaches the end it moves toward.
        /// Loop wraps at both ends, counting each wrap in <paramref name="loops"/>: moving up, on reaching the length; moving down, on reaching 0.
        /// A zero step never wraps, so a backward clock at its start, the length, stays there.
        /// </summary>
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
