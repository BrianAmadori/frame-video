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
    /// at 10 fps (1 s long), as play mode would, and records its events. A position's tenths digit is its forward frame.
    /// Each step's events come in this order: wraps, the state change, the seek, then the frame.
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
            surface.playModeForTests = true;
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
            AssertEvents("state Stopped>Playing", "started", "frame 0");
            Assert.AreEqual(0, lateFrames[0], "the first frame always waits for its read");

            // 0.25, 0.5 and 0.75 s: frames 2, 5 and 7. 1.0 s is the end: frame 9, and the video finishes.
            surface.PlayFor(0.25f);
            surface.PlayFor(0.25f);
            surface.PlayFor(0.25f);
            AssertEvents("frame 2", "frame 5", "frame 7");

            surface.PlayFor(0.25f);
            AssertEvents("state Playing>Finished", "finished", "frame 9");
            Assert.AreEqual(FrameVideoPlaybackState.Finished, surface.state);
            Assert.IsFalse(surface.isPlaying);

            surface.PlayFor(0.25f);
            surface.PlayFor(0.25f);
            AssertEvents();
            Assert.AreEqual(9, surface.showingFrame);

            surface.Play();
            AssertEvents("state Finished>Playing", "started", "frame 0");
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

            AssertEvents("looped", "looped", "frame 5");
            Assert.AreEqual(5, surface.showingFrame);
            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            Assert.AreEqual(0.5, surface.playbackTime, 1e-6);
        }

        [Test]
        public void Loop_AtNegativeSpeed_LoopsPastFrameZero()
        {
            // Backward from 1 s, 1.25 s down passes 0 once and lands on 0.75 s: ceil(7.5) - 1 = frame 7.
            tenFrames.wrap = FrameVideoWrap.Loop;
            surface.speed = -1;
            surface.Play();
            AssertEvents("state Stopped>Playing", "started", "frame 9");

            surface.PlayFor(1.25f);

            AssertEvents("looped", "frame 7");
            Assert.AreEqual(0.75, surface.playbackTime, 1e-6);
        }

        [Test]
        public void Hold_AtNegativeSpeed_StartsOnTheLastFrameAndFinishesOnFrameZero()
        {
            // Backward from 1 s: 0.5 s is ceil(5) - 1 = frame 4, and 0 s is the end, frame 0.
            tenFrames.wrap = FrameVideoWrap.Hold;
            surface.speed = -1;

            surface.Play();
            AssertEvents("state Stopped>Playing", "started", "frame 9");

            surface.PlayFor(0.5f);
            AssertEvents("frame 4");

            surface.PlayFor(0.5f);
            AssertEvents("state Playing>Finished", "finished", "frame 0");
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

            AssertEvents("state Playing>Stopped", "stopped", $"frame {startFrame}");
            Assert.AreEqual(startFrame, surface.showingFrame);
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
        }

        [Test]
        public void SettingFrame_ShowsItAndSeeksToItsStart()
        {
            // Frame 4 starts at 4 / 10 = 0.4 s. A stopped surface becomes paused there, so Play continues from it.
            surface.frame = 4;

            AssertEvents("state Stopped>Paused", "paused", "seeked", "frame 4");
            Assert.AreEqual(4, surface.showingFrame);
            Assert.AreEqual(4, surface.frame);
            Assert.AreEqual(0.4, surface.playbackTime, 1e-9);

            // 0.4 + 0.25 = 0.65 s: frame 6.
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

            AssertEvents("seeked", "frame 7");
            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
        }

        [Test]
        public void SettingPlaybackTime_WhileFinished_PausesAtTheNewTime()
        {
            // The video is no longer at its end, so it pauses at 0.35 s, frame 3. Play then continues: 0.35 + 0.25 = 0.6 s, frame 6.
            tenFrames.wrap = FrameVideoWrap.Hold;
            surface.Play();
            surface.PlayFor(1f);
            Assert.AreEqual(FrameVideoPlaybackState.Finished, surface.state);
            events.Clear();

            surface.playbackTime = 0.35;

            AssertEvents("state Finished>Paused", "paused", "seeked", "frame 3");
            Assert.AreEqual(FrameVideoPlaybackState.Paused, surface.state);
            Assert.AreEqual(0.35, surface.playbackTime, 1e-12);

            surface.Play();
            surface.PlayFor(0.25f);
            AssertEvents("state Paused>Playing", "resumed", "frame 6");
        }

        [Test]
        public void AnOnFinishedHandler_ThatCallsPlay_RestartsCleanly()
        {
            // Frame 9 no longer shows once the handler restarts, so its event is dropped.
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

            AssertEvents("state Playing>Finished", "finished", "state Finished>Playing", "started", "frame 0");
            Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            Assert.AreEqual(0, surface.showingFrame);

            surface.PlayFor(0.25f);
            AssertEvents("frame 2");
            Assert.AreEqual(lateFrames.Count, surface.framesReadLate, "frame 9's late read is reported though its frame event was dropped");
        }

        [Test]
        public void AnOnFinishedHandler_ThatStopsThenPlays_ReportsBothChanges()
        {
            // Every state change is reported in order. The stop shows frame 0, and the play finds it already showing.
            tenFrames.wrap = FrameVideoWrap.Hold;
            bool hasRestarted = false;
            surface.OnFinished += s =>
            {
                if (hasRestarted)
                    return;

                hasRestarted = true;
                s.Stop();
                s.Play();
            };
            surface.Play();
            events.Clear();

            surface.PlayFor(1f);

            AssertEvents("state Playing>Finished", "finished", "state Finished>Stopped", "stopped", "state Stopped>Playing", "started", "frame 0");
        }

        [Test]
        public void AnOnStartedHandler_ThatPausesThenSeeks_ReportsBothChanges()
        {
            // Frame 0 is replaced by frame 4 before its event, so only frame 4 is reported.
            surface.OnStarted += s =>
            {
                s.Pause();
                s.frame = 4;
            };

            surface.Play();

            AssertEvents("state Stopped>Playing", "started", "state Playing>Paused", "paused", "seeked", "frame 4");
            Assert.AreEqual(FrameVideoPlaybackState.Paused, surface.state);
        }

        [Test]
        public void HandlersThatSeekAwayAndBack_ReportTheFrameOnce()
        {
            // Frame 0 shows, A seeks to 5 and B back to 0: only the last frame 0 is reported, after both seeks.
            surface.OnStarted += s => s.frame = 5;
            surface.OnStarted += s => s.frame = 0;

            surface.Play();

            AssertEvents("state Stopped>Playing", "started", "seeked", "seeked", "frame 0");
        }

        [Test]
        public void AnOnFinishedHandler_ThatCallsStop_GetsNoFrameNineEvent()
        {
            tenFrames.wrap = FrameVideoWrap.Hold;
            surface.OnFinished += s => s.Stop();
            surface.Play();
            events.Clear();

            surface.PlayFor(1f);

            AssertEvents("state Playing>Finished", "finished", "state Finished>Stopped", "stopped", "frame 0");
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
        }

        [Test]
        public void AFrameHandler_ThatCallsStopAtTheEnd_StillSeesTheFinish()
        {
            // The state events come before the frame's, so a frame handler can't swallow the finish.
            tenFrames.wrap = FrameVideoWrap.Hold;
            surface.OnFrameChanged += (s, shown) =>
            {
                if (shown == 9)
                    s.Stop();
            };
            surface.Play();
            events.Clear();

            surface.PlayFor(1f);

            AssertEvents("state Playing>Finished", "finished", "frame 9", "state Finished>Stopped", "stopped", "frame 0");
        }

        [Test]
        public void AnOnLoopedHandler_ThatStopsAfterTheFirstWrap_GetsOneLoop()
        {
            // 2.5 s would wrap twice. The stop makes the second wrap and frame 5 stale, so both are dropped.
            tenFrames.wrap = FrameVideoWrap.Loop;
            surface.OnLooped += s => s.Stop();
            surface.Play();
            events.Clear();

            surface.PlayFor(2.5f);

            AssertEvents("looped", "state Playing>Stopped", "stopped", "frame 0");
            Assert.AreEqual(lateFrames.Count, surface.framesReadLate);
        }

        [Test]
        public void AFrameHandler_ThatPausesDuringPlay_PausesAfterTheStart()
        {
            surface.OnFrameChanged += (s, shown) => s.Pause();

            surface.Play();

            AssertEvents("state Stopped>Playing", "started", "frame 0", "state Playing>Paused", "paused");
            Assert.AreEqual(FrameVideoPlaybackState.Paused, surface.state);
        }

        [Test]
        public void Play_WhilePlaying_TakesTheFrameBackFromShow()
        {
            FrameVideo other = TestFrameVideos.BakeBlack(folder, "Other", 10);

            try
            {
                surface.Play();
                surface.Show(other, 0.5f);
                Assert.AreSame(other, surface.showingVideo);
                events.Clear();

                surface.Play();

                AssertEvents("frame 0");
                Assert.AreSame(tenFrames, surface.showingVideo);
                Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            }
            finally
            {
                Object.DestroyImmediate(other);
            }
        }

        [Test]
        public void ANewVideoWhilePlaying_StartsFromItsStartWithNoWraps()
        {
            // At 3.7 s into a 4 s Loop video, the surface switches to the 1 s Loop video. Counting wraps from the old clock
            // would give three. The new video starts at its own start instead: frame 0.
            FrameVideo forty = TestFrameVideos.BakeBlack(folder, "Forty", 40);

            try
            {
                forty.wrap = FrameVideoWrap.Loop;
                tenFrames.wrap = FrameVideoWrap.Loop;
                surface.video = forty;
                surface.Play();
                surface.PlayFor(3.7f);
                Assert.AreEqual(37, surface.showingFrame);
                events.Clear();

                surface.video = tenFrames;
                surface.PlayFor(0.1f);

                AssertEvents("frame 0");
                Assert.AreSame(tenFrames, surface.showingVideo);
                Assert.AreEqual(0, surface.playbackTime, 1e-12);
                Assert.AreEqual(FrameVideoPlaybackState.Playing, surface.state);
            }
            finally
            {
                Object.DestroyImmediate(forty);
            }
        }

        [Test]
        public void ANewVideoWhilePlayingBackward_StartsOnItsLastFrame()
        {
            // Backward through a 4 s Loop video: 0.5 s down from 4 s is ceil(35) - 1 = frame 34. The 1 s video then starts at 1 s, frame 9.
            FrameVideo forty = TestFrameVideos.BakeBlack(folder, "Forty", 40);

            try
            {
                forty.wrap = FrameVideoWrap.Loop;
                tenFrames.wrap = FrameVideoWrap.Loop;
                surface.speed = -1;
                surface.video = forty;
                surface.Play();
                surface.PlayFor(0.5f);
                Assert.AreEqual(34, surface.showingFrame);
                events.Clear();

                surface.video = tenFrames;
                surface.PlayFor(0.1f);

                AssertEvents("frame 9");
                Assert.AreEqual(1.0, surface.playbackTime, 1e-12);
            }
            finally
            {
                Object.DestroyImmediate(forty);
            }
        }

        [Test]
        public void AnAnimatorKeyingTime_RaisesAFrameEventWithoutAState()
        {
            // The Animator writes time and Unity sends OnDidApplyAnimationProperties: 0.45 s is frame 4.
            surface.playOnEnable = false;
            surface.time = 0.45f;

            typeof(FrameVideoSurface).GetMethod("OnDidApplyAnimationProperties", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(surface, null);

            AssertEvents("frame 4");
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
        }

        [Test]
        public void InEditMode_PlaybackCallsDoNothing()
        {
            surface.playModeForTests = false;

            surface.Play();
            surface.PlayFor(1f);
            surface.Pause();
            surface.Stop();
            surface.frame = 3;
            surface.playbackTime = 0.5;

            AssertEvents();
            Assert.IsEmpty(lateFrames);
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
            Assert.AreEqual(0, surface.playbackTime, 1e-12);
            Assert.IsNull(surface.showingVideo);
        }

        [Test]
        public void KeyedTime_WithPlayOnEnableOff_RaisesFrameEventsWithoutAState()
        {
            // As an Animator keys it: 0 s is frame 0, 0.45 s frame 4, and 0.72 s frame 7.
            surface.playOnEnable = false;
            surface.enabled = false;
            surface.enabled = true;
            AssertEvents("frame 0");

            surface.time = 0.45f;
            InvokeLateUpdate();
            InvokeLateUpdate();
            AssertEvents("frame 4");

            surface.time = 0.72f;
            InvokeLateUpdate();
            AssertEvents("frame 7");
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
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
        public void AFrameThatFailsToRead_IsAnError_NotALateFrame()
        {
            // The 10 black frames share one stored frame, so this video's 10 frames each differ, and frame 5's bytes are its own.
            // Its stored bytes are broken. The jump to it reads it on the main thread.
            FrameVideo flatColors = TestFrameVideos.BakeFlatColors(folder, "Flat", 10, 8, 8);

            try
            {
                surface.video = flatColors;
                CorruptFrame(flatColors, 5);

                surface.Play();
                surface.PlayFor(0.5f);
                surface.PlayFor(0.25f);
                surface.PlayFor(0.1f);

                Assert.AreEqual(1, errors.Count);
                StringAssert.Contains("frame 5", errors[0]);
                Assert.AreEqual(lateFrames.Count, surface.framesReadLate);
            }
            finally
            {
                surface.video = null;
                Object.DestroyImmediate(flatColors);
            }
        }

        [Test]
        public void AHeldFrameThatFailsToRead_FailsItsWholeRun()
        {
            // The 10 black frames share one stored frame, so breaking frame 5's bytes breaks all 10.
            // The first frame read reports it, and since no frame shows again, no later frame reports another.
            using (FileStream stream = File.OpenRead(tenFrames.streamPathOverride))
            {
                long[] offsets = FrameVideoStreamFormat.ReadHeader(stream).frameOffsets;
                CollectionAssert.AreEqual(new long[10], offsets, "the 10 black frames share one stored frame");
            }

            CorruptFrame(tenFrames, 5);

            surface.Play();
            surface.PlayFor(0.5f);
            surface.PlayFor(0.25f);
            surface.PlayFor(0.1f);

            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains("can't read frame", errors[0]);
            Assert.IsFalse(events.Exists(e => e.StartsWith("frame ")), "no frame shows: " + string.Join(", ", events));
        }

        [Test]
        public void AThrowingHandler_DoesntStopTheHandlersAfterIt()
        {
            tenFrames.wrap = FrameVideoWrap.Hold;
            bool secondRan = false;
            surface.OnFinished += s => throw new InvalidOperationException("boom");
            surface.OnFinished += s => secondRan = true;
            LogAssert.Expect(LogType.Exception, new Regex("boom"));

            surface.Play();
            surface.PlayFor(1f);

            Assert.IsTrue(secondRan);
            Assert.AreEqual(FrameVideoPlaybackState.Finished, surface.state);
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

        [TestCase(1f, 0.0)]
        [TestCase(-1f, 1.0)]
        public void Disable_StopsPlayback_AndTheClockReadsTheStart(float speed, double start)
        {
            surface.speed = speed;
            surface.Play();
            surface.PlayFor(0.25f);
            events.Clear();

            surface.enabled = false;

            AssertEvents("state Playing>Stopped", "stopped");
            Assert.AreEqual(FrameVideoPlaybackState.Stopped, surface.state);
            Assert.AreEqual(start, surface.playbackTime, 1e-12);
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

        /// <summary>
        /// Breaks the bytes <paramref name="frame"/> of <paramref name="video"/> stores. An unpacked frame's block map becomes a run of 127 blocks,
        /// and a packed frame's LZ4 tokens ask for literals past the frame's end.
        /// </summary>
        static void CorruptFrame(FrameVideo video, int frame)
        {
            string path = video.streamPathOverride;
            long offset;
            int packedSize;
            bool isPacked;

            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                offset = header.frameDataStart + header.frameOffsets[frame];
                packedSize = header.packedFrameSizes[frame];
                isPacked = packedSize < header.frameSizes[frame];
            }

            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                stream.Position = offset;
                for (int i = 0; i < packedSize; i++)
                {
                    stream.WriteByte(isPacked ? (byte)0xFF : (byte)0x7F);
                }
            }
        }

        void InvokeLateUpdate()
        {
            typeof(FrameVideoSurface).GetMethod("LateUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(surface, null);
        }

        void AssertEvents(params string[] expected)
        {
            CollectionAssert.AreEqual(expected, events, "events: " + string.Join(", ", events));
            events.Clear();
        }
    }
}
