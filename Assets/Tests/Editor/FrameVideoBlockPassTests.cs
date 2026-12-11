using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBlockPassTests
    {
        [Test]
        public void For_Bc1AboveStrength0_IsTheRdoPassAtThatLambda()
        {
            IFrameVideoBlockPass pass = FrameVideoBlockPasses.For(FrameVideoBlockFormat.Bc1, 16);

            Assert.IsInstanceOf<FrameVideoBc1RdoPass>(pass);
            Assert.AreEqual(16, ((FrameVideoBc1RdoPass)pass).lambda);
            Assert.IsTrue(pass.needsPixels);
            Assert.AreEqual(FrameVideoBc1Rdo.ScratchBytes, pass.scratchBytes);
        }

        [TestCase(0)]
        [TestCase(-3)]
        public void For_Bc1AtStrength0OrBelow_IsNoPass(int strength)
        {
            Assert.IsNull(FrameVideoBlockPasses.For(FrameVideoBlockFormat.Bc1, strength));
        }

        [Test]
        public void For_Bc7_IsNoPass_WhateverTheStrength()
        {
            // The BC1 pass would read BC7's 16-byte blocks as pairs of BC1 blocks, so a format that doesn't allow it never gets it.
            Assert.IsNull(FrameVideoBlockPasses.For(FrameVideoBlockFormat.Bc7, 16));
        }

        [Test]
        public void For_EachFormat_GivesAnEncoderOfThatFormat()
        {
            using (IFrameVideoBlockEncoder bc1 = FrameVideoBlockEncoders.For(FrameVideoBlockFormat.Bc1))
            using (IFrameVideoBlockEncoder bc7 = FrameVideoBlockEncoders.For(FrameVideoBlockFormat.Bc7))
            {
                Assert.AreEqual(FrameVideoBlockFormat.Bc1, bc1.format);
                Assert.AreEqual(FrameVideoBlockFormat.Bc7, bc7.format);
            }
        }
    }
}
