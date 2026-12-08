using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Plays an in-memory timeline with a Frame Video track through a real director and surface,
    /// with two small frame videos baked into a temporary folder.
    /// </summary>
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

            // 10 fps, so a time's tenths digit is its frame.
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
            // Start 1, clip-in 0.2, speed 1.2: timeline time 1.55 is clip time 0.2 + 0.55 x 1.2 = 0.86, frame 8.
            // Without the clip-in it would be frame 6, at speed 1 frame 7.
            TimelineClip clip = AddClip(tenFrames, 1, 2);
            clip.clipIn = 0.2;
            clip.timeScale = 1.2;

            EvaluateAt(1.55);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(8, surface.showingFrame);
        }

        [Test]
        public void Track_ReversedClip_ShowsTheVideoBackward()
        {
            // The 1 s video reversed: clip time 0.25 is video time 0.75, frame 7, and the clip's start shows the last frame.
            TimelineClip clip = AddClip(tenFrames, 0, 1);
            ((FrameVideoClip)clip.asset).reverse = true;

            EvaluateAt(0.25);
            Assert.AreEqual(7, surface.showingFrame);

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

            // Past the later clip's end, only the earlier one plays.
            EvaluateAt(1.95);
            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(19, surface.showingFrame);
        }

        [Test]
        public void Track_BetweenClips_ShowsTheEarlierClipsLastFrame()
        {
            // Frame 5 showed last, but the clip ended on frame 9, and that is what the gap shows.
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
            // 10 fps, so a clip time's tenths digit is its frame. Ten plays 1 to 2, Twenty plays 3 to 5.
            AddClip(tenFrames, 1, 1);
            AddClip(twentyFrames, 3, 2);

            // Inside the later clip: clip time 1.25, frame 12.
            EvaluateAt(4.25);
            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(12, surface.showingFrame);

            // Before the first clip, nothing, rather than the frame the later clip left.
            EvaluateAt(0.5);
            Assert.IsNull(surface.showingVideo);

            // Between the clips, the earlier clip's last frame, not the later clip's frame 12.
            EvaluateAt(4.25);
            EvaluateAt(2.5);
            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(9, surface.showingFrame);

            // After the last clip, its last frame.
            EvaluateAt(6);
            Assert.AreSame(twentyFrames, surface.showingVideo);
            Assert.AreEqual(19, surface.showingFrame);

            // And back before the first clip, nothing again.
            EvaluateAt(0.5);
            Assert.IsNull(surface.showingVideo);
        }

        [Test]
        public void Track_AfterAReversedClip_ShowsTheFrameItEndedOn()
        {
            // The 1 s video reversed ends on frame 0, which shows after the clip whatever frame showed before.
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
            // Trimmed to 0.5 s, the clip's last frame is 4: frame 5 would start at its end, so it never shows.
            AddClip(tenFrames, 0, 0.5);

            EvaluateAt(1);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(4, surface.showingFrame);
        }

        [Test]
        public void Track_AfterAClipWithClipInAndSpeed_ShowsTheFrameItEndedOn()
        {
            // Clip-in 0.2 and speed 0.5 over 1 s: the clip ends at clip time 0.2 + 1 x 0.5 = 0.7, so its last frame is 6.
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
            // The clip ends at clip time 1, which a Loop video wraps to frame 0, but the clip last showed frame 9.
            tenFrames.wrap = FrameVideoWrap.Loop;
            AddClip(tenFrames, 0, 1);

            EvaluateAt(1.5);

            Assert.AreEqual(9, surface.showingFrame);
        }

        [Test]
        public void Track_BeforeItsFirstClip_KeepsTheSurfaceFromShowingItsOwnVideo()
        {
            // In the order of a running game: the surface is enabled and shows its own video, then the director evaluates
            // before the track's first clip. The surface's own frame goes, rather than staying frozen while the track drives it.
            surface.video = twentyFrames;
            surface.enabled = false;
            surface.enabled = true;
            Assert.AreSame(twentyFrames, surface.showingVideo, "an undriven surface shows its own video on enable");

            AddClip(tenFrames, 1, 1);
            EvaluateAt(0.5);

            Assert.IsNull(surface.showingVideo);

            // A re-enable mid-shot doesn't bring the surface's own video back either.
            surface.enabled = false;
            surface.enabled = true;
            Assert.IsNull(surface.showingVideo);

            // Once the director stops, its graph is gone, nothing drives the surface, and it shows its own video again.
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

                // Rebound while the graph lives, the track drives the other surface, and the first one takes its own video back
                // on its next update.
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
            // Both tracks live in the same graph. When one lets go, the other still drives the surface,
            // so a re-enable doesn't bring the surface's own video back.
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

                // The unbaked clip is as if it weren't there, so its span is a gap after the baked clip, which ended on frame 9.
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
            // Mirrored by frame, clip time 0 of a 10-frame Loop video is frame 9, never frame 0.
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
