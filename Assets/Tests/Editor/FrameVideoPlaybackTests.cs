using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Drives a surface's playback with explicit time steps through <see cref="FrameVideoSurface.PlayFor"/>, on a 10-frame video
    /// at 10 fps (1 s long), and records its events. A position's tenths digit is its forward frame.
    /// </summary>
    public class FrameVideoPlaybackTests
    {
        string folder;
        FrameVideo tenFrames;
        GameObject owner;
        FrameVideoSurface surface;
        readonly List<string> events = new List<string>();
        readonly List<int> lateFrames = new List<int>();
        readonly List<string> errors = new List<string>();

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            tenFrames = TestFrameVideos.BakeBlack(folder, "Ten", 10);

            owner = new GameObject("Frame Video Playback Test");
            surface = owner.AddComponent<FrameVideoSurface>();
            surface.raisesEventsInEditMode = true;
            surface.video = tenFrames;

            events.Clear();
            lateFrames.Clear();
            errors.Clear();
            surface.OnStateChanged += (s, previous, current) => events.Add($"state {previous}>{current}");
            surface.OnStarted += s => events.Add("started");
            surface.OnPaused += s => events.Add("paused");
            surface.OnResumed += s => events.Add("resumed");
            surface.OnStopped += s => events.Add("stopped");
            surface.OnFinished += s => events.Add("finished");
            surface.OnLooped += s => events.Add("looped");
            surface.OnSeeked += s => events.Add("seeked");
            surface.OnFrameChanged += (s, shown) => events.Add($"frame {shown}");
            surface.OnFrameReadLate += (s, late) => lateFrames.Add(late);
            surface.OnError += (s, message) => errors.Add(message);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(owner);
            Object.DestroyImmediate(tenFrames);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Hold_PlayedInQuarterSeconds_ShowsFramesThenFinishesOnce()
        {
            tenFrames.wrap = FrameVideoWrap.Hold;

            surface.Play();
            AssertEvents("frame 0", "state Stopped>Playing", "started");
            Assert.AreEqual(0, lateFrames[0], "the first frame always waits for its read");

            // 0.25, 0.5 and 0.75 s: frames 2, 5 and 7. 1.0 s is the end: frame 9, and the video finishes.
            surface.PlayFor(0.25f);
            surface.PlayFor(0.25f);
            surface.PlayFor(0.25f);
            AssertEvents("frame 2", "frame 5", "frame 7");

            surface.PlayFor(0.25f);
            AssertEvents("frame 9", "state Playing>Finished", "finished");
            Assert.AreEqual(FrameVideoPlaybackState.Finished, surface.state);
            Assert.IsFalse(surface.isPlaying);

            surface.PlayFor(0.25f);
            surface.PlayFor(0.25f);
            AssertEvents();
            Assert.AreEqual(9, surface.showingFrame);

            surface.Play();
            AssertEvents("frame 0", "state Finished>Playing", "started");
            Assert.AreEqual(0, surface.showingFrame);
            Assert.AreEqual(0, surface.playbackTime, 1e-12);
        }

        [Test]
        public void Loop_OneStepOverTwoWraps_LoopsTwiceAndNeverFinishes()
        {
            // 2.5 s passes the end at 1 s and 2 s, and lands on 0.5 s: frame 5.
            tenFrames.wrap = FrameVideoWrap.Loop;
            surface.Play();
            events.Clear();

            surface.PlayFor(2.5f);

            AssertEvents("frame 5", "looped", "looped");
            Assert.AreEqual(5, surface.showingFrame);
            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            Assert.AreEqual(0.5, surface.playbackTime, 1e-6);
        }

        [Test]
        public void Hold_AtNegativeSpeed_StartsOnTheLastFrameAndFinishesOnFrameZero()
        {
            // Backward from 1 s: 0.5 s is ceil(5) - 1 = frame 4, and 0 s is the end, frame 0.
            tenFrames.wrap = FrameVideoWrap.Hold;
            surface.speed = -1;

            surface.Play();
            AssertEvents("frame 9", "state Stopped>Playing", "started");

            surface.PlayFor(0.5f);
            AssertEvents("frame 4");

            surface.PlayFor(0.5f);
            AssertEvents("frame 0", "state Playing>Finished", "finished");
            Assert.AreEqual(FrameVideoPlaybackState.Finished, surface.state);
        }

        [Test]
        public void Pause_KeepsTheFrame_AndPlayResumesFromTheSameTime()
        {
            surface.Play();
            surface.PlayFor(0.25f);
            events.Clear();

            surface.Pause();
            AssertEvents("state Playing>Paused", "paused");
            Assert.AreEqual(2, surface.showingFrame);

            surface.Pause();
            surface.PlayFor(0.25f);
            AssertEvents();
            Assert.AreEqual(0.25, surface.playbackTime, 1e-6, "paused, the clock doesn't move");

            // The frame is already on screen, so resuming shows no new one.
            surface.Play();
            AssertEvents("state Paused>Playing", "resumed");
            Assert.AreEqual(0.25, surface.playbackTime, 1e-6);

            surface.PlayFor(0.25f);
            AssertEvents("frame 5");
        }

        [TestCase(1f, 5, 0)]
        [TestCase(-1f, 4, 9)]
        public void Stop_GoesBackToTheStartFrame(float speed, int playedFrame, int startFrame)
        {
            // Forward, 0.5 s is frame 5 and the start frame 0. Backward, 0.5 s down from 1 s is frame 4 and the start frame 9.
            surface.speed = speed;
            surface.Play();
            surface.PlayFor(0.5f);
            Assert.AreEqual(playedFrame, surface.showingFrame);
            events.Clear();

            surface.Stop();

            AssertEvents($"frame {startFrame}", "state Playing>Stopped", "stopped");
            Assert.AreEqual(startFrame, surface.showingFrame);
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
        }

        [Test]
        public void SettingFrame_ShowsItAndSeeksToItsStart()
        {
            // Frame 4 starts at 4 / 10 = 0.4 s. A stopped surface becomes paused there, so Play continues from it.
            surface.frame = 4;

            AssertEvents("frame 4", "seeked", "state Stopped>Paused", "paused");
            Assert.AreEqual(4, surface.showingFrame);
            Assert.AreEqual(4, surface.frame);
            Assert.AreEqual(0.4, surface.playbackTime, 1e-9);

            surface.Play();
            surface.PlayFor(0.25f);
            AssertEvents("state Paused>Playing", "resumed", "frame 6");
        }

        [Test]
        public void SettingPlaybackTime_WhilePlaying_SeeksAndKeepsPlaying()
        {
            // 0.75 s is frame 7.
            surface.Play();
            events.Clear();

            surface.playbackTime = 0.75;

            AssertEvents("frame 7", "seeked");
            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
        }

        [Test]
        public void AnOnFinishedHandler_ThatCallsPlay_RestartsCleanly()
        {
            tenFrames.wrap = FrameVideoWrap.Hold;
            int restarts = 1;
            surface.OnFinished += s =>
            {
                if (restarts-- > 0)
                    s.Play();
            };

            surface.Play();
            events.Clear();

            surface.PlayFor(1f);

            AssertEvents("frame 9", "state Playing>Finished", "finished", "frame 0", "state Finished>Playing", "started");
            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            Assert.AreEqual(0, surface.showingFrame);

            surface.PlayFor(0.25f);
            AssertEvents("frame 2");
        }

        [Test]
        public void InEditMode_NoEventFires()
        {
            surface.raisesEventsInEditMode = false;
            tenFrames.wrap = FrameVideoWrap.Hold;

            surface.Play();
            surface.PlayFor(1f);
            Assert.AreEqual(FrameVideoPlaybackState.Finished, surface.state, "the state still changes");
            surface.Stop();
            surface.frame = 3;

            AssertEvents();
            Assert.IsEmpty(lateFrames);
            Assert.AreEqual(3, surface.showingFrame);
        }

        [Test]
        public void AMissingStream_RaisesOnErrorOnce_AndAgainAfterAReEnable()
        {
            tenFrames.streamPathOverride = Path.Combine(folder, "missing.fvstream");
            LogAssert.Expect(LogType.Warning, new Regex("missing.fvstream"));

            surface.Play();
            surface.PlayFor(0.1f);
            surface.PlayFor(0.1f);
            surface.PlayFor(0.1f);

            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains("missing.fvstream", errors[0]);
            Assert.IsNull(surface.showingVideo);

            // A disable drops the reader, so playing again tries the file again and reports the failure that still stands.
            LogAssert.Expect(LogType.Warning, new Regex("missing.fvstream"));
            surface.enabled = false;
            surface.enabled = true;
            surface.Play();
            surface.PlayFor(0.1f);

            Assert.AreEqual(2, errors.Count);
        }

        [Test]
        public void WhileDisabled_PlaybackCallsDoNothing()
        {
            surface.enabled = false;
            events.Clear();

            surface.Play();
            surface.Stop();
            surface.frame = 4;
            surface.playbackTime = 0.5;

            AssertEvents();
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
            Assert.AreEqual(0, surface.playbackTime, 1e-12);
        }

        [Test]
        public void AHandlersException_IsLogged_AndPlaybackGoesOn()
        {
            surface.OnStarted += s => throw new InvalidOperationException("boom");
            LogAssert.Expect(LogType.Exception, new Regex("boom"));

            surface.Play();
            surface.PlayFor(0.25f);

            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            Assert.AreEqual(2, surface.showingFrame);
        }

        [Test]
        public void Show_RaisesOnFrameChanged_WithoutChangingTheState()
        {
            // 0.35 s is frame 3.
            surface.Show(tenFrames, 0.35f);

            AssertEvents("frame 3");
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
        }

        [Test]
        public void WhileATrackDrives_PlaybackCallsChangeOnlyTheState()
        {
            PlayableGraph graph = PlayableGraph.Create();

            try
            {
                surface.AddDriver(graph);

                surface.Play();
                AssertEvents("state Stopped>Playing", "started");
                Assert.IsNull(surface.showingVideo, "the track keeps the frame: here, none yet");

                surface.Stop();
                AssertEvents("state Playing>Stopped", "stopped");
                Assert.IsNull(surface.showingVideo);
            }
            finally
            {
                graph.Destroy();
            }
        }

        [Test]
        public void Disable_StopsPlayback()
        {
            surface.Play();
            events.Clear();

            surface.enabled = false;

            AssertEvents("state Playing>Stopped", "stopped");
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
        }

        void AssertEvents(params string[] expected)
        {
            CollectionAssert.AreEqual(expected, events, "events: " + string.Join(", ", events));
            events.Clear();
        }
    }
}
