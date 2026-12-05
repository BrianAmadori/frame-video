using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoTimingTests
    {
        [TestCase(0.0, 0)]
        [TestCase(1.0, 30)]
        [TestCase(5.33, 159)]
        [TestCase(6.0, 159)]
        [TestCase(-1.0, 0)]
        public void FrameAt_Hold_ShowsTheFrameAtTheTimeAndHoldsTheLastOne(double time, int expectedFrame)
        {
            // A 30 fps video of 160 frames: 5.33 s floors to frame 159, and 6 s is past the end so it holds 159.
            int frame = FrameVideoTiming.FrameAt(time, 30, 160, FrameVideoWrap.Hold);

            Assert.AreEqual(expectedFrame, frame);
        }

        [TestCase(6.0, 20)]
        [TestCase(5.5, 5)]
        [TestCase(1.0, 30)]
        [TestCase(-1.0, 0)]
        public void FrameAt_Loop_StartsAgainPastTheLastFrame(double time, int expectedFrame)
        {
            // A 30 fps video of 160 frames: 6 s is frame 180, which wraps to 20; 5.5 s is 165, which wraps to 5.
            int frame = FrameVideoTiming.FrameAt(time, 30, 160, FrameVideoWrap.Loop);

            Assert.AreEqual(expectedFrame, frame);
        }
    }
}
