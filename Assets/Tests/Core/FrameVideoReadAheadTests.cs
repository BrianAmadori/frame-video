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

            bool mustReadNow = FrameVideoReadAhead.Plan(10, 160, FrameVideoWrap.Hold, ReadAheadCount, new[] { 10 }, framesToDrop, framesToRequest);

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

            bool mustReadNow = FrameVideoReadAhead.Plan(50, 160, FrameVideoWrap.Hold, ReadAheadCount, new[] { 10, 11, 12, 13 }, framesToDrop, framesToRequest);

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

            FrameVideoReadAhead.Plan(158, 160, wrap, ReadAheadCount, new[] { 158 }, framesToDrop, framesToRequest);

            CollectionAssert.AreEqual(expectedRequests, framesToRequest);
        }
    }
}
