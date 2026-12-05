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
            // Code adds the surface and plays it, as Play On Enable does, before it has a video, then sets the video and a negative speed.
            // 10 frames at 10 fps played backward show frame 9 - floor(10 e) after e seconds, as a reversed clip does:
            // frame 9 from 0 to 0.1 s, frame 8 from 0.1 to 0.2 s, and so on.
            tenFrames.wrap = wrap;
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.playModeForTests = true;
            surface.Play();
            surface.video = tenFrames;
            surface.speed = -1;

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
            // e = 1.05 s: 9 - floor(10.5) = -1, which Hold keeps at frame 0 and Loop wraps to frame 9.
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
            // Two tracks of one timeline add the same graph. When one lets go, the other still drives the surface:
            // its own video stays off on a re-enable. When both have let go, it comes back.
            FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
            surface.video = tenFrames;
            PlayableGraph graph = PlayableGraph.Create();

            try
            {
                surface.AddDriver(graph);
                surface.AddDriver(graph);
                surface.RemoveDriver(graph);
                surface.enabled = false;
                surface.enabled = true;
                Assert.IsNull(surface.showingVideo);

                surface.RemoveDriver(graph);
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
