using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Plays an in-memory timeline with a Frame Video track, through a real director and surface.</summary>
    public class FrameVideoTrackTests
    {
        string folder;
        FrameVideo tenFrames;
        FrameVideo twentyFrames;
        GameObject owner;
        PlayableDirector director;
        FrameVideoSurface surface;
        TimelineAsset timeline;
        FrameVideoTrack track;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);

            // At 10 fps, a time's frame is 10 x time, rounded down.
            tenFrames = TestFrameVideos.BakeBlack(folder, "Ten", 10);
            twentyFrames = TestFrameVideos.BakeBlack(folder, "Twenty", 20);

            owner = new GameObject("Frame Video Track Test");
            director = owner.AddComponent<PlayableDirector>();
            director.playOnAwake = false;
            surface = owner.AddComponent<FrameVideoSurface>();

            timeline = ScriptableObject.CreateInstance<TimelineAsset>();
            track = timeline.CreateTrack<FrameVideoTrack>(null, "Frame Video");
            director.playableAsset = timeline;
            director.SetGenericBinding(track, surface);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(owner);

            foreach (TimelineClip clip in track.GetClips())
            {
                Object.DestroyImmediate(clip.asset);
            }

            Object.DestroyImmediate(track);
            Object.DestroyImmediate(timeline);
            Object.DestroyImmediate(tenFrames);
            Object.DestroyImmediate(twentyFrames);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Clip_WithABakedVideo_LastsAsLongAsTheVideo()
        {
            FrameVideoClip clip = ScriptableObject.CreateInstance<FrameVideoClip>();
            clip.video = twentyFrames;

            Assert.AreEqual(2.0, clip.duration, 1e-6);

            clip.video = null;
            Assert.IsTrue(double.IsInfinity(clip.duration), "a clip with no video keeps Timeline's default length");

            Object.DestroyImmediate(clip);
        }

        [Test]
        public void AddClip_NamesAndSizesTheClipAfterItsVideo()
        {
            TimelineClip clip = FrameVideoTrackClips.AddClip(track, twentyFrames, 1.5);

            Assert.AreEqual("Twenty", clip.displayName);
            Assert.AreEqual(1.5, clip.start, 1e-6);
            Assert.AreEqual(2.0, clip.duration, 1e-6);
            Assert.AreSame(twentyFrames, ((FrameVideoClip)clip.asset).video);
        }

        [Test]
        public void Track_ShowsTheFrameAtTheClipsLocalTime_WithClipInAndSpeed()
        {
            // Clip time is 0.2 + 0.55 x 1.2 = 0.86, which is frame 8.
            TimelineClip clip = AddClip(tenFrames, 1, 2);
            clip.clipIn = 0.2;
            clip.timeScale = 1.2;

            EvaluateAt(1.55);

            Assert.AreSame(tenFrames, surface.showingVideo);
            // Without the clip-in it would be frame 6, and at speed 1 frame 7.
            Assert.AreEqual(8, surface.showingFrame);
        }

        [Test]
        public void Track_ReversedClip_ShowsTheVideoBackward()
        {
            // Reversed, clip time 0.25 is video time 0.75, which is frame 7.
            TimelineClip clip = AddClip(tenFrames, 0, 1);
            ((FrameVideoClip)clip.asset).reverse = true;

            EvaluateAt(0.25);
            Assert.AreEqual(7, surface.showingFrame);

            // The start of the clip shows the last frame.
            EvaluateAt(0);
            Assert.AreEqual(9, surface.showingFrame);
        }

        [Test]
        public void Track_OverlappingClips_ShowsTheLaterClip()
        {
            AddClip(twentyFrames, 0, 2);
            AddClip(tenFrames, 1, 0.5);

            EvaluateAt(1.35);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(3, surface.showingFrame);

            // The later clip has ended, so the earlier one shows.
            EvaluateAt(1.95);
            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(19, surface.showingFrame);
        }

        [Test]
        public void Track_BetweenClips_ShowsTheEarlierClipsLastFrame()
        {
            // The gap must show frame 9, where the clip ended, not frame 5.
            AddClip(tenFrames, 0, 1);
            AddClip(twentyFrames, 3, 2);

            EvaluateAt(0.55);
            EvaluateAt(2);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(9, surface.showingFrame);
        }

        [Test]
        public void Track_ScrubbedBackAndForth_ShowsTheFrameOfEachTimeOnly()
        {
            // Ten plays 1 to 2 s, and Twenty 3 to 5 s.
            AddClip(tenFrames, 1, 1);
            AddClip(twentyFrames, 3, 2);

            // Inside the later clip: clip time 1.25, frame 12.
            EvaluateAt(4.25);
            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(12, surface.showingFrame);

            // The later clip's frame must not stay before the first clip.
            EvaluateAt(0.5);
            Assert.IsNull(surface.showingVideo);

            // Between the clips, the earlier clip's last frame shows, not frame 12.
            EvaluateAt(4.25);
            EvaluateAt(2.5);
            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(9, surface.showingFrame);

            // After the last clip, its last frame shows.
            EvaluateAt(6);
            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(19, surface.showingFrame);

            // Back before the first clip, the surface is empty again.
            EvaluateAt(0.5);
            Assert.IsNull(surface.showingVideo);
        }

        [Test]
        public void Track_AfterAReversedClip_ShowsTheFrameItEndedOn()
        {
            // The reversed video ends on frame 0, which must show after the clip.
            TimelineClip clip = AddClip(tenFrames, 0, 1);
            ((FrameVideoClip)clip.asset).reverse = true;

            EvaluateAt(0.25);
            EvaluateAt(1.5);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(0, surface.showingFrame);
        }

        [Test]
        public void Track_AfterAClipThatEndsMidVideo_ShowsTheClipsLastFrame()
        {
            // The clip ends where frame 5 would start, so frame 4 is last.
            AddClip(tenFrames, 0, 0.5);

            EvaluateAt(1);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(4, surface.showingFrame);
        }

        [Test]
        public void Track_AfterAClipWithClipInAndSpeed_ShowsTheFrameItEndedOn()
        {
            // The clip ends at 0.2 + 1 x 0.5 = 0.7, so its last frame is 6.
            TimelineClip clip = AddClip(tenFrames, 0, 1);
            clip.clipIn = 0.2;
            clip.timeScale = 0.5;

            EvaluateAt(1.5);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(6, surface.showingFrame);
        }

        [Test]
        public void Track_AfterALoopClip_ShowsItsLastFrameRatherThanWrapping()
        {
            // Loop wraps the clip's end to frame 0, but frame 9 showed last.
            tenFrames.wrap = FrameVideoWrap.Loop;
            AddClip(tenFrames, 0, 1);

            EvaluateAt(1.5);

            Assert.AreEqual(9, surface.showingFrame);
        }

        [Test]
        public void Track_BeforeItsFirstClip_KeepsTheSurfaceFromShowingItsOwnVideo()
        {
            // Like in a game, the surface shows its own video before the director evaluates.
            surface.video = twentyFrames;
            surface.enabled = false;
            surface.enabled = true;
            Assert.AreSame(twentyFrames, surface.showingVideo, "an undriven surface shows its own video on enable");

            AddClip(tenFrames, 1, 1);
            EvaluateAt(0.5);

            // Its own frame must not stay frozen while the track drives it.
            Assert.IsNull(surface.showingVideo);

            // Enabling the surface again doesn't bring its own video back either.
            surface.enabled = false;
            surface.enabled = true;
            Assert.IsNull(surface.showingVideo);

            // Stopping the director destroys its graph, so the surface is free again.
            director.Stop();
            surface.enabled = false;
            surface.enabled = true;

            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(0, surface.showingFrame);
        }

        [Test]
        public void Track_ReboundToAnotherSurface_LetsTheFirstShowItsOwnVideoAgain()
        {
            GameObject otherOwner = new GameObject("Other Surface");
            FrameVideoSurface other = otherOwner.AddComponent<FrameVideoSurface>();

            try
            {
                surface.video = twentyFrames;
                AddClip(tenFrames, 0, 1);
                EvaluateAt(0.55);
                Assert.AreSame(tenFrames, surface.showingVideo);

                // Rebind while the graph lives, so the first surface is free.
                director.SetGenericBinding(track, other);
                EvaluateAt(0.55);
                InvokeLateUpdate(surface);

                Assert.AreSame(tenFrames, other.showingVideo);
                Assert.AreEqual(5, other.showingFrame);
                Assert.AreSame(twentyFrames, surface.showingVideo);
                Assert.AreEqual(0, surface.showingFrame);
            }
            finally
            {
                Object.DestroyImmediate(otherOwner);
            }
        }

        [Test]
        public void TwoTracksOnOneSurface_OneReboundElsewhere_StillDriveTheSurface()
        {
            // The second track still drives the surface, in the same graph.
            GameObject otherOwner = new GameObject("Other Surface");
            FrameVideoSurface other = otherOwner.AddComponent<FrameVideoSurface>();
            FrameVideoTrack secondTrack = timeline.CreateTrack<FrameVideoTrack>(null, "Second Frame Video");

            try
            {
                surface.video = twentyFrames;
                AddClip(tenFrames, 0, 1);
                TimelineClip secondClip = FrameVideoTrackClips.AddClip(secondTrack, tenFrames, 0);
                director.SetGenericBinding(secondTrack, surface);
                EvaluateAt(0.55);

                director.SetGenericBinding(track, other);
                EvaluateAt(0.55);
                surface.enabled = false;
                surface.enabled = true;

                Assert.IsNull(surface.showingVideo, "still driven by the second track, so its own video stays off");
                Assert.AreSame(tenFrames, other.showingVideo);

                Object.DestroyImmediate(secondClip.asset);
            }
            finally
            {
                Object.DestroyImmediate(otherOwner);
                timeline.DeleteTrack(secondTrack);
            }
        }

        [Test]
        public void Track_UnbakedClipAfterABakedOne_ShowsTheBakedClipsLastFrame()
        {
            FrameVideo unbaked = ScriptableObject.CreateInstance<FrameVideo>();

            try
            {
                AddClip(tenFrames, 0, 1);
                AddClip(unbaked, 1, 1);

                // The unbaked clip is a gap, so the baked clip's end shows.
                EvaluateAt(0.55);
                EvaluateAt(1.5);

                Assert.AreSame(tenFrames, surface.showingVideo);
                Assert.AreEqual(9, surface.showingFrame);
            }
            finally
            {
                Object.DestroyImmediate(unbaked);
            }
        }

        [Test]
        public void Track_ReversedLoopClip_StartsOnTheLastFrame()
        {
            // Reversing mirrors the frames, so clip time 0 is frame 9, never frame 0.
            tenFrames.wrap = FrameVideoWrap.Loop;
            TimelineClip clip = AddClip(tenFrames, 0, 1);
            ((FrameVideoClip)clip.asset).reverse = true;

            EvaluateAt(0);

            Assert.AreEqual(9, surface.showingFrame);
        }

        [Test]
        public void Track_HoldingItsLastFrame_MovesTheFrameToANewMaterialSlot()
        {
            Material first = new Material(Shader.Find("Unlit/Texture"));
            Material second = new Material(Shader.Find("Unlit/Texture"));

            try
            {
                MeshRenderer meshRenderer = owner.AddComponent<MeshRenderer>();
                meshRenderer.sharedMaterials = new[] { first, second };
                surface.textureProperty = "_MainTex";
                surface.materialIndex = 0;

                AddClip(tenFrames, 0, 1);
                EvaluateAt(0.55);
                EvaluateAt(2);
                Assert.AreEqual("Ten", BlockAt(meshRenderer, 0).GetTexture("_MainTex").name, "after the clip, the track shows its last frame, 9, on slot 0");

                surface.materialIndex = 1;
                InvokeLateUpdate(surface);

                Assert.AreEqual(9, surface.showingFrame);
                Assert.IsTrue(BlockAt(meshRenderer, 0).isEmpty, "slot 0 had no block, so it has none again");
                Assert.AreEqual("Ten", BlockAt(meshRenderer, 1).GetTexture("_MainTex").name, "slot 1 shows the clip's last frame");
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
            }
        }

        static MaterialPropertyBlock BlockAt(Renderer target, int materialIndex)
        {
            MaterialPropertyBlock block = new MaterialPropertyBlock();
            target.GetPropertyBlock(block, materialIndex);
            return block;
        }

        static void InvokeLateUpdate(FrameVideoSurface target)
        {
            typeof(FrameVideoSurface).GetMethod("LateUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(target, null);
        }

        TimelineClip AddClip(FrameVideo video, double start, double duration)
        {
            TimelineClip clip = FrameVideoTrackClips.AddClip(track, video, start);
            clip.duration = duration;
            return clip;
        }

        void EvaluateAt(double time)
        {
            if (!director.playableGraph.IsValid())
                director.RebuildGraph();

            director.time = time;
            director.Evaluate();
        }
    }
}
