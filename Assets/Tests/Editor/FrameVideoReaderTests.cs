using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Reads a small frame video baked into a temporary folder, forward and backward, through a real reader and its worker.
    /// </summary>
    public class FrameVideoReaderTests
    {
        string folder;
        FrameVideo video;
        FrameVideoReader reader;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            video = TestFrameVideos.BakeBlack(folder, "Twenty", 20);
            reader = new FrameVideoReader();
        }

        [TearDown]
        public void TearDown()
        {
            reader.Dispose();
            Object.DestroyImmediate(video);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Take_AfterTheStreamPathChanged_ReadsTheNewStream()
        {
            // An import that writes new frames writes them to a new stream file. Reading the same frame of the same video
            // after the path changed opens the new stream, whose header says 5 frames.
            reader.Take(video, 0);
            Assert.AreEqual(20, reader.header.frameCount);

            FrameVideo five = TestFrameVideos.BakeBlack(folder, "Five", 5);

            try
            {
                video.streamPathOverride = five.streamPathOverride;
                reader.Take(video, 0);

                Assert.AreEqual(5, reader.header.frameCount);
            }
            finally
            {
                Object.DestroyImmediate(five);
            }
        }

        [Test]
        public void Take_SteppingBackward_ReadsTheFramesBeforeAhead()
        {
            reader.Take(video, 15);
            CollectionAssert.AreEquivalent(new[] { 15, 16, 17, 18 }, reader.GetHeldFrames(), "the first frame plays forward");

            // Lets the forward reads finish, so every buffer is free to take a backward read.
            WaitUntilReady(18);

            reader.Take(video, 14);
            CollectionAssert.AreEquivalent(new[] { 14, 13, 12, 11 }, reader.GetHeldFrames());
        }

        [Test]
        public void Take_PlayingSteadilyBackward_WaitsOnlyForTheFramesNotReadAhead()
        {
            // 15 is the first frame and 14 turns around, so both wait. From then on each frame was read ahead.
            reader.Take(video, 15);
            WaitUntilReady(18);
            reader.Take(video, 14);
            Assert.AreEqual(2, reader.missCount);

            for (int frame = 13; frame >= 5; frame--)
            {
                WaitUntilReady(frame);
                reader.Take(video, frame);
            }

            Assert.AreEqual(2, reader.missCount);
        }

        [Test]
        public void Take_LoopVideoBackwardPastFrameZero_ReadsAheadFromTheLastFrame()
        {
            video.wrap = FrameVideoWrap.Loop;

            reader.Take(video, 2);
            WaitUntilReady(5);
            reader.Take(video, 1);

            CollectionAssert.AreEquivalent(new[] { 1, 0, 19, 18 }, reader.GetHeldFrames());
        }

        void WaitUntilReady(int frame)
        {
            Stopwatch waited = Stopwatch.StartNew();

            while (!reader.IsReady(frame))
            {
                Assert.Less(waited.ElapsedMilliseconds, 5000, $"frame {frame} was never read ahead");
                System.Threading.Thread.Sleep(1);
            }
        }
    }
}
