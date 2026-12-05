using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>All cases use a 10-frame video at 10 fps, 1 s long, so a position's tenths digit is its forward frame.</summary>
    public class FrameVideoPlaybackClockTests
    {
        [TestCase(0.0, FrameVideoWrap.Hold, 0)]
        [TestCase(0.25, FrameVideoWrap.Hold, 2)]
        [TestCase(0.4, FrameVideoWrap.Hold, 4)]
        [TestCase(0.75, FrameVideoWrap.Hold, 7)]
        [TestCase(1.0, FrameVideoWrap.Hold, 9)]
        [TestCase(1.0, FrameVideoWrap.Loop, 0)]
        public void FrameAt_Forward_ShowsTheFrameThePositionFallsIn(double position, FrameVideoWrap wrap, int expectedFrame)
        {
            // floor(10 x position): 0, 2.5 to 2, 4, 7.5 to 7, and 10, which Hold keeps at 9 and Loop wraps to 0.
            Assert.AreEqual(expectedFrame, FrameVideoPlaybackClock.FrameAt(position, 10, 10, wrap, false));
        }

        [TestCase(1.0, FrameVideoWrap.Hold, 9)]
        [TestCase(0.91, FrameVideoWrap.Hold, 9)]
        [TestCase(0.89, FrameVideoWrap.Hold, 8)]
        [TestCase(0.5, FrameVideoWrap.Hold, 4)]
        [TestCase(0.0, FrameVideoWrap.Hold, 0)]
        [TestCase(0.0, FrameVideoWrap.Loop, 9)]
        public void FrameAt_Backward_GivesEachFrameAFullLengthFromTheTop(double position, FrameVideoWrap wrap, int expectedFrame)
        {
            // ceil(10 x position) - 1: 10 - 1 = 9, ceil(9.1) - 1 = 9, ceil(8.9) - 1 = 8, 5 - 1 = 4,
            // and 0 - 1 = -1, which Hold keeps at 0 and Loop wraps to 9.
            Assert.AreEqual(expectedFrame, FrameVideoPlaybackClock.FrameAt(position, 10, 10, wrap, true));
        }

        [TestCase(4, false, 0.4)]
        [TestCase(4, true, 0.5)]
        [TestCase(9, true, 1.0)]
        public void FrameStart_IsWherePlayingInTheClocksDirectionFirstShowsTheFrame(int frame, bool isBackward, double expectedPosition)
        {
            // Forward, frame 4 starts at 4 / 10. Backward, it starts at its top, 5 / 10, and frame 9 at 10 / 10, the start.
            double position = FrameVideoPlaybackClock.FrameStart(frame, 10, isBackward);

            Assert.AreEqual(expectedPosition, position, 1e-12);
            Assert.AreEqual(frame, FrameVideoPlaybackClock.FrameAt(position, 10, 10, FrameVideoWrap.Hold, isBackward));
        }

        [TestCase(1.5, FrameVideoWrap.Hold, false, 1.0)]
        [TestCase(-0.5, FrameVideoWrap.Hold, false, 0.0)]
        [TestCase(1.5, FrameVideoWrap.Loop, false, 0.5)]
        [TestCase(-0.25, FrameVideoWrap.Loop, false, 0.75)]
        [TestCase(1.0, FrameVideoWrap.Loop, false, 0.0)]
        [TestCase(0.0, FrameVideoWrap.Loop, true, 1.0)]
        [TestCase(1.0, FrameVideoWrap.Loop, true, 1.0)]
        public void Normalize_HoldsOrWrapsASeekIntoTheVideo(double position, FrameVideoWrap wrap, bool isBackward, double expectedPosition)
        {
            // Hold clamps to 0 to 1. Loop wraps by 1 s: 1.5 to 0.5, -0.25 to 0.75, and the end to the start, 0 forward and 1 backward.
            Assert.AreEqual(expectedPosition, FrameVideoPlaybackClock.Normalize(position, 1, wrap, isBackward), 1e-12);
        }

        [TestCase(0.5, 0.25, 0.75, false)]
        [TestCase(0.75, 0.25, 1.0, true)]
        [TestCase(0.75, 0.5, 1.0, true)]
        [TestCase(0.05, -0.1, 0.0, true)]
        [TestCase(1.0, 0.0, 1.0, false)]
        public void Advance_Hold_StopsAtTheEndItMovesToward(double position, double step, double expectedPosition, bool expectedFinished)
        {
            // 0.5 + 0.25 is inside. 0.75 + 0.25 and 0.75 + 0.5 reach 1 and stop there. 0.05 - 0.1 reaches 0. A zero step never finishes.
            double next = FrameVideoPlaybackClock.Advance(position, step, 1, FrameVideoWrap.Hold, out int loops, out bool isFinished);

            Assert.AreEqual(expectedPosition, next, 1e-12);
            Assert.AreEqual(expectedFinished, isFinished);
            Assert.AreEqual(0, loops);
        }

        [TestCase(0.0, 2.5, 0.5, 2)]
        [TestCase(0.75, 0.25, 0.0, 1)]
        [TestCase(0.25, 0.5, 0.75, 0)]
        [TestCase(0.25, -0.5, 0.75, 1)]
        [TestCase(0.5, -0.5, 1.0, 1)]
        [TestCase(1.0, 0.0, 1.0, 0)]
        public void Advance_Loop_WrapsAndCountsEachWrap(double position, double step, double expectedPosition, int expectedLoops)
        {
            // 0 + 2.5 passes 1 and 2: 0.5 after two wraps. 0.75 + 0.25 reaches 1: 0 after one. 0.25 + 0.5 stays inside.
            // Down: 0.25 - 0.5 = -0.25 passes 0: 0.75 after one. 0.5 - 0.5 reaches 0: 1 after one.
            // A zero step at 1, where a backward clock starts, doesn't wrap.
            double next = FrameVideoPlaybackClock.Advance(position, step, 1, FrameVideoWrap.Loop, out int loops, out bool isFinished);

            Assert.AreEqual(expectedPosition, next, 1e-12);
            Assert.AreEqual(expectedLoops, loops);
            Assert.IsFalse(isFinished);
        }
    }
}
