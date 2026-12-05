using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Plans which frames a reader keeps in its buffers, so frames shown while playing forward or backward are already read.
    /// </summary>
    public static class FrameVideoReadAhead
    {
        /// <summary>The direction of a video playing forward, toward its last frame.</summary>
        public const int Forward = 1;

        /// <summary>The direction of a video playing backward, toward frame 0.</summary>
        public const int Backward = -1;

        /// <summary>
        /// Lists the frames that follow <paramref name="shownFrame"/> while playing in <paramref name="direction"/>, in the order they show.
        /// Forward, a Hold video stops at its last frame and a Loop video continues from frame 0.
        /// Backward, a Hold video stops at frame 0 and a Loop video continues from its last frame.
        /// The list stops before it would reach the shown frame again.
        /// </summary>
        /// <param name="shownFrame">The frame on screen.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="readAheadCount">How many frames to list at most.</param>
        /// <param name="direction"><see cref="Forward"/> or <see cref="Backward"/>.</param>
        /// <param name="framesAhead">Receives the frames.</param>
        public static void GetFramesAhead(int shownFrame, int frameCount, FrameVideoWrap wrap, int readAheadCount, int direction, List<int> framesAhead)
        {
            framesAhead.Clear();

            for (int step = 1; step <= readAheadCount; step++)
            {
                int frame = shownFrame + step * direction;

                bool isOutside = frame < 0 || frame >= frameCount;
                if (isOutside)
                {
                    if (wrap == FrameVideoWrap.Hold)
                        return;

                    frame = (frame % frameCount + frameCount) % frameCount;
                }

                if (frame == shownFrame)
                    return;

                framesAhead.Add(frame);
            }
        }

        /// <summary>
        /// Returns the direction a video plays in, from the frame shown before and the frame to show now:
        /// <see cref="Forward"/> or <see cref="Backward"/>. The rules, in order:
        /// the first frame shown plays forward; the same frame again keeps <paramref name="previousDirection"/>;
        /// a Loop video going from its last frame to frame 0 plays forward, and from frame 0 to its last frame backward;
        /// otherwise a lower frame plays backward and a higher one forward.
        /// </summary>
        /// <param name="previousFrame">The frame shown before, or -1 when none was.</param>
        /// <param name="frame">The frame to show now.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="previousDirection">The direction the video played in before.</param>
        public static int DirectionOf(int previousFrame, int frame, int frameCount, FrameVideoWrap wrap, int previousDirection)
        {
            if (previousFrame < 0)
                return Forward;

            if (frame == previousFrame)
                return previousDirection;

            bool isLoop = wrap == FrameVideoWrap.Loop;
            int lastFrame = frameCount - 1;

            if (isLoop && previousFrame == lastFrame && frame == 0)
                return Forward;

            if (isLoop && previousFrame == 0 && frame == lastFrame)
                return Backward;

            if (frame < previousFrame)
                return Backward;

            return Forward;
        }

        /// <summary>
        /// Plans the reads that move a reader's buffers to <paramref name="shownFrame"/> and the frames after it in <paramref name="direction"/>.
        /// Returns true when <paramref name="shownFrame"/> isn't held, so the reader must read it now and wait for it.
        /// </summary>
        /// <param name="shownFrame">The frame to show now.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="readAheadCount">How many frames after <paramref name="shownFrame"/> to keep read.</param>
        /// <param name="direction"><see cref="Forward"/> or <see cref="Backward"/>.</param>
        /// <param name="heldFrames">The frames the reader's buffers hold or are reading.</param>
        /// <param name="framesToDrop">Receives the held frames the reader no longer needs. Their buffers become free.</param>
        /// <param name="framesToRequest">Receives the frames to read in the background, nearest first.</param>
        public static bool Plan(int shownFrame, int frameCount, FrameVideoWrap wrap, int readAheadCount, int direction, IReadOnlyList<int> heldFrames, List<int> framesToDrop, List<int> framesToRequest)
        {
            GetFramesAhead(shownFrame, frameCount, wrap, readAheadCount, direction, framesToRequest);

            framesToDrop.Clear();
            bool isShownFrameHeld = false;

            for (int i = 0; i < heldFrames.Count; i++)
            {
                int held = heldFrames[i];

                if (held == shownFrame)
                {
                    isShownFrameHeld = true;
                    continue;
                }

                bool isWanted = framesToRequest.Remove(held);
                if (!isWanted)
                    framesToDrop.Add(held);
            }

            return !isShownFrameHeld;
        }
    }
}
