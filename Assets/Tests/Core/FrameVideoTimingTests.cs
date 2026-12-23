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
            // 160 frames at 30 fps, so 5.33 s is frame 159.9.
            int frame = FrameVideoTiming.FrameAt(time, 30, 160, FrameVideoWrap.Hold);

            Assert.AreEqual(expectedFrame, frame);
        }

        [TestCase(6.0, 20)]   // 180 - 160
        [TestCase(5.5, 5)]    // 165 - 160
        [TestCase(1.0, 30)]
        [TestCase(-1.0, 130)] // -30 + 160
        public void FrameAt_Loop_StartsAgainPastTheLastFrame(double time, int expectedFrame)
        {
            // 160 frames at 30 fps.
            int frame = FrameVideoTiming.FrameAt(time, 30, 160, FrameVideoWrap.Loop);

            Assert.AreEqual(expectedFrame, frame);
        }

        [TestCase(FrameVideoWrap.Hold, 0.0, 59)]
        [TestCase(FrameVideoWrap.Hold, 0.5, 44)] // 59 - 15
        [TestCase(FrameVideoWrap.Hold, 1.95, 1)] // 59 - 58
        [TestCase(FrameVideoWrap.Hold, 2.0, 0)]  // 59 - 60 = -1, which Hold keeps at 0
        [TestCase(FrameVideoWrap.Hold, 2.5, 0)]  // 59 - 75 = -16, which Hold keeps at 0
        [TestCase(FrameVideoWrap.Loop, 0.0, 59)]
        [TestCase(FrameVideoWrap.Loop, 2.0, 59)] // -1 wraps to 59
        [TestCase(FrameVideoWrap.Loop, 2.5, 44)] // -16 wraps to 44
        public void Reverse_ClipTime_MirrorsTheForwardFrame(FrameVideoWrap wrap, double clipTime, int expectedFrame)
        {
            // Backward shows 59 minus the forward frame, floor(30 t).
            double videoTime = FrameVideoTiming.Reverse(clipTime, 30, 60);

            int frame = FrameVideoTiming.FrameAt(videoTime, 30, 60, wrap);

            Assert.AreEqual(expectedFrame, frame);
        }

        [TestCase(1.0, 9)]
        [TestCase(0.5, 4)]
        [TestCase(0.55, 5)]
        [TestCase(0.1, 0)]
        [TestCase(15.35, 153)]
        public void MiddleOfFrameBefore_GivesTheFrameShowingJustBeforeTheTime(double time, int expectedFrame)
        {
            // 1, 0.5 and 0.1 s are frame boundaries, which give the frame before.
            double middle = FrameVideoTiming.MiddleOfFrameBefore(time, 10);

            Assert.AreEqual(expectedFrame, FrameVideoTiming.FrameAt(middle, 10, 1000, FrameVideoWrap.Hold));
            Assert.AreEqual((expectedFrame + 0.5) / 10, middle, 1e-9);
        }
    }
}
