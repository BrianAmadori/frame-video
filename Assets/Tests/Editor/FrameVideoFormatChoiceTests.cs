using NUnit.Framework;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoFormatChoiceTests
    {
        [TestCase(FrameVideoFormat.Auto, false, TextureFormat.DXT1)]
        [TestCase(FrameVideoFormat.Auto, true, TextureFormat.BC7)]
        [TestCase(FrameVideoFormat.BC1, true, TextureFormat.DXT1)]
        [TestCase(FrameVideoFormat.BC7, false, TextureFormat.BC7)]
        public void Pick_GivesTheRequestedFormat_OrForAutoTheOneTheSourcesAlphaNeeds(FrameVideoFormat requested, bool sourceHasAlpha, TextureFormat expected)
        {
            Assert.AreEqual((int)expected, FrameVideoFormatChoice.Pick(requested, sourceHasAlpha).textureFormat);
        }

        [Test]
        public void TryBaked_AnUnbakedVideo_IsFalse()
        {
            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            try
            {
                video.textureFormat = TextureFormat.BC7;
                Assert.IsFalse(FrameVideoFormatChoice.TryBaked(video, out FrameVideoBlockFormat _));

                video.frameCount = 3;
                video.framesPerSecond = 10;
                Assert.IsTrue(FrameVideoFormatChoice.TryBaked(video, out FrameVideoBlockFormat baked));
                Assert.AreEqual(FrameVideoBlockFormat.Bc7, baked);
            }
            finally
            {
                Object.DestroyImmediate(video);
            }
        }
    }
}
