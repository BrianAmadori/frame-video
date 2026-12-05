using System;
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
        /// <see cref="Forward"/> or <see cref="Backward"/>.
        /// The step between the two frames decides it. On a Loop video, the step is the shorter way round,
        /// so going from 58 to 0 on a 60-frame loop is 2 frames forward.
        /// The same frame, and a seek (a step longer than <paramref name="readAheadCount"/>, such as restarting a Hold video),
        /// keep <paramref name="previousDirection"/>. The first frame shown plays forward.
        /// </summary>
        /// <param name="previousFrame">The frame shown before, or -1 when none was.</param>
        /// <param name="frame">The frame to show now.</param>
        /// <param name="frameCount">The video's number of frames.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="readAheadCount">How many frames the reader reads ahead. A longer step is a seek.</param>
        /// <param name="previousDirection">The direction the video played in before.</param>
        public static int DirectionOf(int previousFrame, int frame, int frameCount, FrameVideoWrap wrap, int readAheadCount, int previousDirection)
        {
            if (previousFrame < 0)
                return Forward;

            int step = frame - previousFrame;

            if (wrap == FrameVideoWrap.Loop)
            {
                step = (step % frameCount + frameCount) % frameCount;
                if (step > frameCount / 2)
                    step -= frameCount;
            }

            bool isSeek = Math.Abs(step) > readAheadCount;
            if (step == 0 || isSeek)
                return previousDirection;

            if (step < 0)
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
