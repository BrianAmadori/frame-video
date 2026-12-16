using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBlockFormatTests
    {
        [Test]
        public void TryOf_Bc1_IsAnOpaque8ByteFormatTheRdoPassRewrites()
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(10, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Bc1, format);
            Assert.AreEqual(8, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsFalse(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsTrue(format.supportsBc1Rdo);
            Assert.IsFalse(format.supportsBc7Rdo);
        }

        [Test]
        public void TryOf_Bc7_IsA16ByteFormatWithAlphaTheBc7RdoPassRewrites()
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(25, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Bc7, format);
            Assert.AreEqual(16, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsTrue(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsFalse(format.supportsBc1Rdo);
            Assert.IsTrue(format.supportsBc7Rdo);
        }

        [TestCase(0)]
        [TestCase(4)]
        [TestCase(24)]
        public void TryOf_AFormatNoStreamHolds_IsFalse(int textureFormat)
        {
            Assert.IsFalse(FrameVideoBlockFormat.TryOf(textureFormat, out FrameVideoBlockFormat _));
            Assert.AreEqual(0, FrameVideoStreamFormat.BlockSizeOf(textureFormat));
        }

        [Test]
        public void EmptyBlock_Bc1_IsEightZeroBytes_AndBc7_IsMode6TransparentBlack()
        {
            // The constants every baked stream already stores, so they must never change.
            CollectionAssert.AreEqual(new byte[8], FrameVideoBlockFormat.Bc1.EmptyBlock());
            CollectionAssert.AreEqual(new byte[] { 0x40, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, FrameVideoBlockFormat.Bc7.EmptyBlock());
        }

        [Test]
        public void EmptyBlock_IsANewArrayEachTime()
        {
            byte[] first = FrameVideoBlockFormat.Bc1.EmptyBlock();
            first[0] = 9;

            Assert.AreEqual(0, FrameVideoBlockFormat.Bc1.EmptyBlock()[0]);
        }

        [Test]
        public void BlockSizeOf_FollowsTheFormats()
        {
            Assert.AreEqual(8, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Bc1TextureFormat));
            Assert.AreEqual(16, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Bc7TextureFormat));
        }
    }
}
