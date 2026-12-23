using System;
using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Plans which frames a reader keeps in its buffers, so the next ones are already read.
    /// </summary>
    public static class FrameVideoReadAhead
    {
        /// <summary>The direction of a video playing forward, toward its last frame.</summary>
        public const int Forward = 1;

        /// <summary>The direction of a video playing backward, toward frame 0.</summary>
        public const int Backward = -1;

        /// <summary>
        /// Lists the frames that show after <paramref name="shownFrame"/>, in the order that they show.
        /// </summary>
        /// <remarks>
        /// A Hold video stops at the end that it plays toward, and a Loop video continues from the other end.
        /// The list never gets back to the shown frame.
        /// </remarks>
        /// <param name="shownFrame">The frame on screen.</param>
        /// <param name="frameCount">How many frames the video has.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="readAheadCount">The most frames to list.</param>
        /// <param name="direction"><see cref="Forward"/> or <see cref="Backward"/>.</param>
        /// <param name="framesAhead">Receives the frames. Gets cleared first.</param>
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
        /// Returns the direction that a video plays in, from the step between two shown frames.
        /// </summary>
        /// <remarks>
        /// On a Loop video, the step goes the shorter way around, so from 58 to 0 on a 60-frame loop is 2 frames forward.
        /// The same frame or a seek keeps <paramref name="previousDirection"/>. The first frame shown plays forward.
        /// </remarks>
        /// <param name="previousFrame">The frame shown before, or -1 when none was.</param>
        /// <param name="frame">The frame to show now.</param>
        /// <param name="frameCount">How many frames the video has.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="readAheadCount">How many frames the reader reads ahead. A longer step is a seek, such as restarting a Hold video.</param>
        /// <param name="previousDirection">The direction that the video played in before.</param>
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
        /// Plans which frames to read and which to drop. Returns true when the shown frame isn't buffered, so the reader must read it now.
        /// </summary>
        /// <param name="shownFrame">The frame to show now.</param>
        /// <param name="frameCount">How many frames the video has.</param>
        /// <param name="wrap">What the video shows past its ends.</param>
        /// <param name="readAheadCount">How many frames after <paramref name="shownFrame"/> to keep in the buffers.</param>
        /// <param name="direction"><see cref="Forward"/> or <see cref="Backward"/>.</param>
        /// <param name="heldFrames">The buffered frames, and the ones that are still being read into a buffer.</param>
        /// <param name="framesToDrop">Receives the buffered frames that the reader doesn't need anymore, so it can reuse their buffers.</param>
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
