using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;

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
        public void PlayFor_NegativeSpeedSetAfterAdding_GivesTheLastFrameAFullFrameLength(FrameVideoWrap wrap)
        {
            // Play On Enable plays before code can set the video and the speed.
            tenFrames.wrap = wrap;
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.playModeForTests = true;
            surface.Play();
            surface.video = tenFrames;
            surface.speed = -1;

            // Backward, the frame after e seconds is 9 - floor(10 e).
            surface.PlayFor(0.1f);
            Assert.AreEqual(9, surface.showingFrame, "the first frame played is the start, e = 0: frame 9");

            surface.PlayFor(0.09f);
            Assert.AreEqual(9, surface.showingFrame, "e = 0.09: still frame 9");

            surface.PlayFor(0.02f);
            Assert.AreEqual(8, surface.showingFrame, "e = 0.11: frame 8");

            surface.PlayFor(0.1f);
            Assert.AreEqual(7, surface.showingFrame, "e = 0.21: frame 7");
        }

        [TestCase(FrameVideoWrap.Hold, 0)]
        [TestCase(FrameVideoWrap.Loop, 9)]
        public void PlayFor_NegativeSpeedPastFrameZero_HoldsOrLoopsToTheLastFrame(FrameVideoWrap wrap, int expectedFrame)
        {
            // After 1.05 s, 9 - floor(10.5) = -1. Hold stays on frame 0, and Loop wraps to frame 9.
            tenFrames.wrap = wrap;
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.playModeForTests = true;
            surface.Play();
            surface.video = tenFrames;
            surface.speed = -1;

            surface.PlayFor(0);
            surface.PlayFor(1.05f);

            Assert.AreEqual(expectedFrame, surface.showingFrame);
        }

        [Test]
        public void RemoveDriver_OneOfTwoTracksInAGraph_KeepsTheSurfaceDriven()
        {
            // Two tracks add the same graph, so the surface stays driven until both let go.
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.video = tenFrames;
            PlayableGraph graph = PlayableGraph.Create();

            try
            {
                surface.AddDriver(graph);
                surface.AddDriver(graph);
                surface.RemoveDriver(graph);
                // The other track still drives the surface.
                surface.enabled = false;
                surface.enabled = true;
                Assert.IsNull(surface.showingVideo);

                surface.RemoveDriver(graph);
                // Both tracks have let go, so its own video comes back.
                surface.enabled = false;
                surface.enabled = true;
                Assert.AreSame(tenFrames, surface.showingVideo);
            }
            finally
            {
                graph.Destroy();
            }
        }

        [Test]
        public void PlayFor_PositiveSpeed_StartsOnTheFirstFrame()
        {
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.playModeForTests = true;
            surface.Play();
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
