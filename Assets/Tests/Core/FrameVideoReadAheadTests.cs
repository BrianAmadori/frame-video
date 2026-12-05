using System.Collections.Generic;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoReadAheadTests
    {
        const int ReadAheadCount = 3;

        [Test]
        public void Plan_PlayingForward_RequestsTheNextThreeFrames()
        {
            // A ring of 4 buffers holding the shown frame 10 reads 11, 12 and 13 ahead.
            List<int> framesToDrop = new List<int>();
            List<int> framesToRequest = new List<int>();

            bool mustReadNow = FrameVideoReadAhead.Plan(10, 160, FrameVideoWrap.Hold, ReadAheadCount, FrameVideoReadAhead.Forward, new[] { 10 }, framesToDrop, framesToRequest);

            Assert.IsFalse(mustReadNow);
            CollectionAssert.AreEqual(new[] { 11, 12, 13 }, framesToRequest);
            CollectionAssert.IsEmpty(framesToDrop);
        }

        [Test]
        public void Plan_SeekOutsideTheRing_ReadsTheFrameNowAndDropsTheOldReads()
        {
            // After frame 10 with 11 to 13 read ahead, a jump to 50 reads 50 now, requests 51 to 53, and drops 10 to 13.
            List<int> framesToDrop = new List<int>();
            List<int> framesToRequest = new List<int>();

            bool mustReadNow = FrameVideoReadAhead.Plan(50, 160, FrameVideoWrap.Hold, ReadAheadCount, FrameVideoReadAhead.Forward, new[] { 10, 11, 12, 13 }, framesToDrop, framesToRequest);

            Assert.IsTrue(mustReadNow);
            CollectionAssert.AreEqual(new[] { 51, 52, 53 }, framesToRequest);
            CollectionAssert.AreEqual(new[] { 10, 11, 12, 13 }, framesToDrop);
        }

        [TestCase(FrameVideoWrap.Loop, new[] { 159, 0, 1 })]
        [TestCase(FrameVideoWrap.Hold, new[] { 159 })]
        public void Plan_NearTheEnd_WrapsToTheStartOnlyWhenLooping(FrameVideoWrap wrap, int[] expectedRequests)
        {
            // A 160-frame video showing frame 158.
            List<int> framesToDrop = new List<int>();
            List<int> framesToRequest = new List<int>();

            FrameVideoReadAhead.Plan(158, 160, wrap, ReadAheadCount, FrameVideoReadAhead.Forward, new[] { 158 }, framesToDrop, framesToRequest);

            CollectionAssert.AreEqual(expectedRequests, framesToRequest);
        }

        [TestCase(5, 10, FrameVideoWrap.Hold, new[] { 4, 3, 2 })]
        [TestCase(1, 10, FrameVideoWrap.Hold, new[] { 0 })]
        [TestCase(0, 10, FrameVideoWrap.Hold, new int[0])]
        [TestCase(1, 10, FrameVideoWrap.Loop, new[] { 0, 9, 8 })]
        [TestCase(0, 2, FrameVideoWrap.Loop, new[] { 1 })]
        public void GetFramesAhead_PlayingBackward_ListsTheFramesBeforeTheShownOne(int shownFrame, int frameCount, FrameVideoWrap wrap, int[] expectedFrames)
        {
            // Hold stops at frame 0. Loop carries on from the last frame, and stops before reaching the shown frame again:
            // a 2-frame loop showing frame 0 lists only frame 1.
            List<int> framesAhead = new List<int>();

            FrameVideoReadAhead.GetFramesAhead(shownFrame, frameCount, wrap, ReadAheadCount, FrameVideoReadAhead.Backward, framesAhead);

            CollectionAssert.AreEqual(expectedFrames, framesAhead);
        }

        [Test]
        public void Plan_TurningBackward_RequestsTheFramesBeforeAndDropsTheOnesAfter()
        {
            // Showing 10 with 11 to 13 read ahead, a step back to 9 reads 9 now, requests 8, 7 and 6, and drops 10 to 13.
            List<int> framesToDrop = new List<int>();
            List<int> framesToRequest = new List<int>();

            bool mustReadNow = FrameVideoReadAhead.Plan(9, 160, FrameVideoWrap.Hold, ReadAheadCount, FrameVideoReadAhead.Backward, new[] { 10, 11, 12, 13 }, framesToDrop, framesToRequest);

            Assert.IsTrue(mustReadNow);
            CollectionAssert.AreEqual(new[] { 8, 7, 6 }, framesToRequest);
            CollectionAssert.AreEqual(new[] { 10, 11, 12, 13 }, framesToDrop);
        }

        [TestCase(58, 0, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]
        [TestCase(59, 0, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]
        [TestCase(1, 59, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Backward)]
        [TestCase(0, 59, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Backward)]
        [TestCase(20, 20, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Backward)]
        [TestCase(-1, 7, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]
        public void DirectionOf_LoopOfSixtyFrames_TakesTheShorterWayRound(int previousFrame, int frame, int previousDirection, int expectedDirection)
        {
            // 58 to 0 is 2 frames forward across the wrap, 59 to 0 is 1; 1 to 59 is 2 back, 0 to 59 is 1 back.
            // The same frame keeps the direction, and the first frame shown (no previous one) plays forward.
            int direction = FrameVideoReadAhead.DirectionOf(previousFrame, frame, 60, FrameVideoWrap.Loop, ReadAheadCount, previousDirection);

            Assert.AreEqual(expectedDirection, direction);
        }

        [TestCase(191, 0, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Forward)]
        [TestCase(10, 13, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]
        [TestCase(10, 6, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Forward)]
        [TestCase(10, 6, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Backward)]
        [TestCase(10, 8, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Backward)]
        public void DirectionOf_HoldOfHundredNinetyTwoFrames_KeepsTheDirectionOnASeek(int previousFrame, int frame, int previousDirection, int expectedDirection)
        {
            // Restarting from 191 to 0 is a seek, and so is 10 to 6 (4 frames, more than the 3 read ahead): both keep the direction.
            // 10 to 13 is 3 forward, within the read-ahead; 10 to 8 is 2 back.
            int direction = FrameVideoReadAhead.DirectionOf(previousFrame, frame, 192, FrameVideoWrap.Hold, ReadAheadCount, previousDirection);

            Assert.AreEqual(expectedDirection, direction);
        }

        [Test]
        public void DirectionOf_LoopOfTwoFrames_FromFirstToSecond_PlaysForward()
        {
            // The step 1 is no longer than half the loop (2 / 2 = 1), so it stays forward.
            int direction = FrameVideoReadAhead.DirectionOf(0, 1, 2, FrameVideoWrap.Loop, ReadAheadCount, FrameVideoReadAhead.Backward);

            Assert.AreEqual(FrameVideoReadAhead.Forward, direction);
        }
    }
}
