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
            // Only the shown frame is buffered, so it requests the next 3.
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
            // Frame 50 isn't buffered, so it must be read now.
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
            // Loop goes on from the last frame, but never lists the shown one again.
            List<int> framesAhead = new List<int>();

            FrameVideoReadAhead.GetFramesAhead(shownFrame, frameCount, wrap, ReadAheadCount, FrameVideoReadAhead.Backward, framesAhead);

            CollectionAssert.AreEqual(expectedFrames, framesAhead);
        }

        [Test]
        public void Plan_TurningBackward_RequestsTheFramesBeforeAndDropsTheOnesAfter()
        {
            // The video turns backward, so 10 to 13 are dropped.
            List<int> framesToDrop = new List<int>();
            List<int> framesToRequest = new List<int>();

            bool mustReadNow = FrameVideoReadAhead.Plan(9, 160, FrameVideoWrap.Hold, ReadAheadCount, FrameVideoReadAhead.Backward, new[] { 10, 11, 12, 13 }, framesToDrop, framesToRequest);

            Assert.IsTrue(mustReadNow);
            CollectionAssert.AreEqual(new[] { 8, 7, 6 }, framesToRequest);
            CollectionAssert.AreEqual(new[] { 10, 11, 12, 13 }, framesToDrop);
        }

        [TestCase(58, 0, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]   // 2 forward, across the wrap
        [TestCase(59, 0, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]   // 1 forward
        [TestCase(1, 59, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Backward)]   // 2 back
        [TestCase(0, 59, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Backward)]   // 1 back
        [TestCase(20, 20, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Backward)] // the same frame keeps the direction
        [TestCase(-1, 7, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)]   // the first frame shown plays forward
        public void DirectionOf_LoopOfSixtyFrames_TakesTheShorterWayRound(int previousFrame, int frame, int previousDirection, int expectedDirection)
        {
            int direction = FrameVideoReadAhead.DirectionOf(previousFrame, frame, 60, FrameVideoWrap.Loop, ReadAheadCount, previousDirection);

            Assert.AreEqual(expectedDirection, direction);
        }

        [TestCase(191, 0, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Forward)]  // a restart is a seek
        [TestCase(10, 13, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Forward)] // 3 forward, within the read-ahead
        [TestCase(10, 6, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Forward)]   // 4 back is a seek
        [TestCase(10, 6, FrameVideoReadAhead.Backward, FrameVideoReadAhead.Backward)]
        [TestCase(10, 8, FrameVideoReadAhead.Forward, FrameVideoReadAhead.Backward)]  // 2 back
        public void DirectionOf_HoldOfHundredNinetyTwoFrames_KeepsTheDirectionOnASeek(int previousFrame, int frame, int previousDirection, int expectedDirection)
        {
            // A step longer than the 3 frames read ahead is a seek.
            int direction = FrameVideoReadAhead.DirectionOf(previousFrame, frame, 192, FrameVideoWrap.Hold, ReadAheadCount, previousDirection);

            Assert.AreEqual(expectedDirection, direction);
        }

        [Test]
        public void DirectionOf_LoopOfTwoFrames_FromFirstToSecond_PlaysForward()
        {
            // A step of 1 is at most half the loop, so it's forward.
            int direction = FrameVideoReadAhead.DirectionOf(0, 1, 2, FrameVideoWrap.Loop, ReadAheadCount, FrameVideoReadAhead.Backward);

            Assert.AreEqual(FrameVideoReadAhead.Forward, direction);
        }
    }
}
