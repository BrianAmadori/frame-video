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
        [TestCase(-1.0, 130)]
        public void FrameAt_Loop_StartsAgainPastTheLastFrame(double time, int expectedFrame)
        {
            // A 30 fps video of 160 frames: 6 s is frame 180, which wraps to 20; 5.5 s is 165, which wraps to 5.
            // Looping backward, -1 s is frame -30, which wraps to 130.
            int frame = FrameVideoTiming.FrameAt(time, 30, 160, FrameVideoWrap.Loop);

            Assert.AreEqual(expectedFrame, frame);
        }

        [TestCase(FrameVideoWrap.Hold, 0.0, 59)]
        [TestCase(FrameVideoWrap.Hold, 0.5, 44)]
        [TestCase(FrameVideoWrap.Hold, 1.95, 1)]
        [TestCase(FrameVideoWrap.Hold, 2.0, 0)]
        [TestCase(FrameVideoWrap.Hold, 2.5, 0)]
        [TestCase(FrameVideoWrap.Loop, 0.0, 59)]
        [TestCase(FrameVideoWrap.Loop, 2.0, 59)]
        [TestCase(FrameVideoWrap.Loop, 2.5, 44)]
        public void Reverse_ClipTime_MirrorsTheForwardFrame(FrameVideoWrap wrap, double clipTime, int expectedFrame)
        {
            // A 60-frame video at 30 fps. Forward, t shows frame floor(30 t), so backward shows 59 minus that:
            // t 0 is frame 0 forward, 59 back; t 0.5 is 15, so 44; t 1.95 is 58, so 1; t 2.0 is 60, so -1, which Hold keeps
            // at 0 and Loop wraps to 59; t 2.5 is 75, so -16, which Hold keeps at 0 and Loop wraps to 44.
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
            // At 10 fps frame n shows from n / 10 to (n + 1) / 10. A time on a boundary gives the frame before it,
            // a time inside a frame gives that frame, and 15.35 x 10 lands on a boundary only after rounding.
            double middle = FrameVideoTiming.MiddleOfFrameBefore(time, 10);

            Assert.AreEqual(expectedFrame, FrameVideoTiming.FrameAt(middle, 10, 1000, FrameVideoWrap.Hold));
            Assert.AreEqual((expectedFrame + 0.5) / 10, middle, 1e-9);
        }
    }
}
