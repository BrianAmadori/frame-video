using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Plans which frames a reader keeps in its buffers, so frames shown while playing forward are already read.
    /// </summary>
    public static class FrameVideoReadAhead
    {
        /// <summary>
        /// Lists the frames that follow <paramref name="shownFrame"/> while playing forward, in the order they show.
        /// A Hold video stops at its last frame. A Loop video continues from frame 0.
        /// </summary>
        /// <param name="shownFrame">The frame on screen.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        /// <param name="wrap">What the video shows past its last frame.</param>
        /// <param name="readAheadCount">How many frames to list at most.</param>
        /// <param name="framesAhead">Receives the frames.</param>
        public static void GetFramesAhead(int shownFrame, int frameCount, FrameVideoWrap wrap, int readAheadCount, List<int> framesAhead)
        {
            framesAhead.Clear();

            for (int step = 1; step <= readAheadCount; step++)
            {
                int frame = shownFrame + step;

                if (frame >= frameCount)
                {
                    if (wrap == FrameVideoWrap.Hold)
                        return;

                    frame %= frameCount;
                }

                if (frame == shownFrame)
                    return;

                framesAhead.Add(frame);
            }
        }

        /// <summary>
        /// Plans the reads that move a reader's buffers to <paramref name="shownFrame"/> and the frames after it.
        /// Returns true when <paramref name="shownFrame"/> isn't held, so the reader must read it now and wait for it.
        /// </summary>
        /// <param name="shownFrame">The frame to show now.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        /// <param name="wrap">What the video shows past its last frame.</param>
        /// <param name="readAheadCount">How many frames after <paramref name="shownFrame"/> to keep read.</param>
        /// <param name="heldFrames">The frames the reader's buffers hold or are reading.</param>
        /// <param name="framesToDrop">Receives the held frames the reader no longer needs. Their buffers become free.</param>
        /// <param name="framesToRequest">Receives the frames to read in the background, nearest first.</param>
        public static bool Plan(int shownFrame, int frameCount, FrameVideoWrap wrap, int readAheadCount, IReadOnlyList<int> heldFrames, List<int> framesToDrop, List<int> framesToRequest)
        {
            GetFramesAhead(shownFrame, frameCount, wrap, readAheadCount, framesToRequest);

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
