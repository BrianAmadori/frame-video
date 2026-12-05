using System.Collections.Generic;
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
            tenFrames = BakeBlackVideo("Ten", 10);
            twentyFrames = BakeBlackVideo("Twenty", 20);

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
        public void Track_BetweenClips_KeepsTheLastFrameShown()
        {
            AddClip(tenFrames, 0, 1);
            AddClip(twentyFrames, 3, 2);

            EvaluateAt(0.55);
            EvaluateAt(2);

            Assert.AreSame(tenFrames, surface.showingVideo);
            Assert.AreEqual(5, surface.showingFrame);
        }

        [Test]
        public void Track_BeforeItsFirstClip_KeepsTheSurfaceFromShowingItsOwnVideo()
        {
            // The surface's own video would show its frame 0 on enable, if no track drove it.
            surface.video = twentyFrames;
            AddClip(tenFrames, 1, 1);

            EvaluateAt(0.5);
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

        /// <summary>Bakes <paramref name="frameCount"/> black 8x8 frames at 10 fps into the temporary folder.</summary>
        FrameVideo BakeBlackVideo(string name, int frameCount)
        {
            Texture2D image = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            Color32[] pixels = new Color32[64];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = new Color32(0, 0, 0, 255);
            }

            image.SetPixels32(pixels);
            byte[] png = image.EncodeToPNG();
            Object.DestroyImmediate(image);

            List<string> imagePaths = new List<string>(frameCount);
            for (int i = 0; i < frameCount; i++)
            {
                string imagePath = Path.Combine(folder, $"{name}_{i}.png");
                File.WriteAllBytes(imagePath, png);
                imagePaths.Add(imagePath);
            }

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = name;
            video.frameRate = 10;

            string streamPath = Path.Combine(folder, name + ".fvstream");
            Assert.IsTrue(FrameVideoBaker.BakeImages(video, imagePaths, streamPath), $"{name} didn't bake");
            video.streamPathOverride = streamPath;
            return video;
        }
    }
}
