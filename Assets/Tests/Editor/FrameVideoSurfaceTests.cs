using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoSurfaceTests
    {
        string folder;
        FrameVideo tenFrames;
        GameObject owner;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            tenFrames = TestFrameVideos.BakeBlack(folder, "Ten", 10);
            owner = new GameObject("Frame Video Surface Test");
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(owner);
            Object.DestroyImmediate(tenFrames);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [TestCase(FrameVideoWrap.Hold)]
        [TestCase(FrameVideoWrap.Loop)]
        public void PlayFor_NegativeSpeedSetAfterAdding_StartsOnTheLastFrame(FrameVideoWrap wrap)
        {
            // Code adds the surface first, so its OnEnable has no video, then sets the video and a negative speed.
            tenFrames.wrap = wrap;
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.video = tenFrames;
            surface.speed = -1;

            surface.PlayFor(0.1f);
            Assert.AreEqual(9, surface.showingFrame, "the first frame played is the last one, for Hold and Loop alike");

            // Then it counts back: the middle of frame 9 is 0.95 s, and 0.1 s earlier is 0.85 s, frame 8.
            surface.PlayFor(0.1f);
            Assert.AreEqual(8, surface.showingFrame);
        }

        [Test]
        public void PlayFor_PositiveSpeed_StartsOnTheFirstFrame()
        {
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.video = tenFrames;

            surface.PlayFor(0.1f);
            Assert.AreEqual(0, surface.showingFrame);

            // 0.25 s at speed 2 is 0.5 s in, frame 5.
            surface.speed = 2;
            surface.PlayFor(0.25f);
            Assert.AreEqual(5, surface.showingFrame);
        }
    }
}
