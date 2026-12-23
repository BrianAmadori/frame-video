using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Tests the playback clock on a video of 10 frames at 10 fps, so 0.4 s is frame 4.</summary>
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
            // floor(10 x position). The end gives 10, which is 9 in Hold and 0 in Loop.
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
            // ceil(10 x position) - 1. The start gives -1, which is 0 in Hold and 9 in Loop.
            Assert.AreEqual(expectedFrame, FrameVideoPlaybackClock.FrameAt(position, 10, 10, wrap, true));
        }

        [TestCase(4, false, 0.4)]
        [TestCase(4, true, 0.5)]
        [TestCase(9, true, 1.0)]
        public void FrameStart_IsWherePlayingInTheClocksDirectionFirstShowsTheFrame(int frame, bool isBackward, double expectedPosition)
        {
            // Backward, frame 4 starts at its end, 5 / 10.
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
            // Loop puts both ends at the start: 0 forward, and 1 backward.
            Assert.AreEqual(expectedPosition, FrameVideoPlaybackClock.Normalize(position, 1, wrap, isBackward), 1e-12);
        }

        [TestCase(0.5, 0.25, 0.75, false)]
        [TestCase(0.75, 0.25, 1.0, true)]
        [TestCase(0.75, 0.5, 1.0, true)]
        [TestCase(0.05, -0.1, 0.0, true)]
        [TestCase(1.0, 0.0, 1.0, false)]
        public void Advance_Hold_StopsAtTheEndItMovesToward(double position, double step, double expectedPosition, bool expectedFinished)
        {
            // A step of 0 never finishes, even at the end.
            double next = FrameVideoPlaybackClock.Advance(position, step, 1, FrameVideoWrap.Hold, out int loops, out bool isFinished);

            Assert.AreEqual(expectedPosition, next, 1e-12);
            Assert.AreEqual(expectedFinished, isFinished);
            Assert.AreEqual(0, loops);
        }

        [TestCase(0.0, 2.5, 0.5, 2)]    // passes 1 and 2
        [TestCase(0.75, 0.25, 0.0, 1)]  // reaches 1, which wraps to 0
        [TestCase(0.25, 0.5, 0.75, 0)]
        [TestCase(0.25, -0.5, 0.75, 1)] // passes 0
        [TestCase(0.5, -0.5, 1.0, 1)]   // reaches 0, which wraps to 1
        [TestCase(1.0, 0.0, 1.0, 0)]    // a step of 0 doesn't wrap a backward clock at its start
        public void Advance_Loop_WrapsAndCountsEachWrap(double position, double step, double expectedPosition, int expectedLoops)
        {
            double next = FrameVideoPlaybackClock.Advance(position, step, 1, FrameVideoWrap.Loop, out int loops, out bool isFinished);

            Assert.AreEqual(expectedPosition, next, 1e-12);
            Assert.AreEqual(expectedLoops, loops);
            Assert.IsFalse(isFinished);
        }
    }
}
