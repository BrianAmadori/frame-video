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
        [TestCase(FrameVideoWrap.Hold, 0.5, 45)]
        [TestCase(FrameVideoWrap.Hold, 2.0, 0)]
        [TestCase(FrameVideoWrap.Hold, 2.5, 0)]
        [TestCase(FrameVideoWrap.Loop, 2.5, 45)]
        public void Reverse_ClipTime_ShowsTheVideoBackward(FrameVideoWrap wrap, double clipTime, int expectedFrame)
        {
            // A 60-frame video at 30 fps lasts 2 s. Reversed, clip time 0 is video time 2.0, which Hold clamps to frame 59;
            // 0.5 is 1.5, frame 45; 2.0 is 0, frame 0; 2.5 is -0.5, which Hold keeps at frame 0 and Loop wraps to 1.5, frame 45.
            double videoTime = FrameVideoTiming.Reverse(clipTime, 2.0);

            int frame = FrameVideoTiming.FrameAt(videoTime, 30, 60, wrap);

            Assert.AreEqual(expectedFrame, frame);
        }
    }
}
