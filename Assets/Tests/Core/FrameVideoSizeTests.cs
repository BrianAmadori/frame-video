using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoSizeTests
    {
        [Test]
        public void Fit_LargerSource_ScalesDownKeepingItsAspect()
        {
            // 1920x1080 into 1024: scale 1024/1920, so 1080 x 1024/1920 = 576.
            FrameVideoSize.Fit(1920, 1080, 1024, out int width, out int height);

            Assert.AreEqual(1024, width);
            Assert.AreEqual(576, height);
        }

        [Test]
        public void Fit_TallSource_ScalesItsHeightToTheLimit()
        {
            FrameVideoSize.Fit(1080, 1920, 1024, out int width, out int height);

            Assert.AreEqual(576, width);
            Assert.AreEqual(1024, height);
        }

        [Test]
        public void Fit_SourceThatFits_KeepsItsSize()
        {
            FrameVideoSize.Fit(640, 360, 1024, out int width, out int height);

            Assert.AreEqual(640, width);
            Assert.AreEqual(360, height);
        }
    }
}
