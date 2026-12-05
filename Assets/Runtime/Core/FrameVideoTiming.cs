using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Maps a playback time to the frame a frame video shows at that time.
    /// </summary>
    public static class FrameVideoTiming
    {
        /// <summary>
        /// Returns the index of the frame shown at <paramref name="time"/> seconds into the video.
        /// A frame shows from its own start time until the next frame's start time.
        /// Times before 0 show the first frame. Times past the end follow <paramref name="wrap"/>.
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

            if (time <= 0)
                return 0;

            long frame = (long)Math.Floor(time * framesPerSecond);

            if (wrap == FrameVideoWrap.Loop)
                return (int)(frame % frameCount);

            if (frame >= frameCount)
                return frameCount - 1;

            return (int)frame;
        }
    }
}
