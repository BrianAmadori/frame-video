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
        /// Returns the stored frame shown at <paramref name="time"/> seconds and how far playback has moved from it toward the next one, 0 to below 1,
        /// for a video whose shader blends between neighboring frames. The frame is <see cref="FrameAt"/>'s.
        /// Hold gives 0 at and past the last frame, and before the start. Loop moves from the last frame toward frame 0 only when
        /// <paramref name="hasLoopPair"/>, since only then is there a field between them; otherwise it gives 0 there.
        /// </summary>
        /// <param name="time">Playback time in seconds.</param>
        /// <param name="framesPerSecond">The video's stored frame rate. Must be above 0.</param>
        /// <param name="frameCount">The video's number of stored frames. Must be above 0.</param>
        /// <param name="wrap">What the video shows past its last frame.</param>
        /// <param name="hasLoopPair">True when the video blends from its last frame to its first.</param>
        /// <param name="fraction">Receives how far playback is from the returned frame toward the next.</param>
        public static int PositionAt(double time, double framesPerSecond, int frameCount, FrameVideoWrap wrap, bool hasLoopPair, out double fraction)
        {
            int frame = FrameAt(time, framesPerSecond, frameCount, wrap);
            double position = time * framesPerSecond;
            fraction = position - Math.Floor(position);

            bool isBeforeStart = wrap == FrameVideoWrap.Hold && position < 0;
            bool isAtLastFrame = frame == frameCount - 1;
            bool blendsPastLast = wrap == FrameVideoWrap.Loop && hasLoopPair;
            if (isBeforeStart || (isAtLastFrame && !blendsPastLast))
                fraction = 0;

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
