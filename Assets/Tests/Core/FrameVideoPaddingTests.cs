using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoPaddingTests
    {
        [Test]
        public void PadToBlock_RoundsAnUnalignedSourceUpAndCropsThePaddingWithUv()
        {
            // 1138x770 pads to 1140x772, so the UV size is 1138/1140 by 770/772.
            int paddedWidth = FrameVideoPadding.PadToBlock(1138);
            int paddedHeight = FrameVideoPadding.PadToBlock(770);

            Assert.AreEqual(1140, paddedWidth);
            Assert.AreEqual(772, paddedHeight);
            Assert.AreEqual(1138f / 1140f, FrameVideoPadding.ContentUvSize(1138, paddedWidth), 1e-6f);
            Assert.AreEqual(770f / 772f, FrameVideoPadding.ContentUvSize(770, paddedHeight), 1e-6f);
        }
    }
}
