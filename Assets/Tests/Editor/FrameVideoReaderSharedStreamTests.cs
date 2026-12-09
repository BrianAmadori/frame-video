using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Several readers on one frame video, through <see cref="FrameVideoStreamCache"/>: the second reader loads the stream once,
    /// and every reader moves to the shared bytes.
    /// </summary>
    public class FrameVideoReaderSharedStreamTests
    {
        const int LoadTimeout = 5000;

        readonly List<FrameVideoReader> readers = new List<FrameVideoReader>();
        readonly List<Object> videos = new List<Object>();
        string folder;
        int loadCountAtStart;
        long heldBytesAtStart;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            loadCountAtStart = FrameVideoStreamCache.loadCount;
            heldBytesAtStart = FrameVideoStreamCache.heldBytes;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (FrameVideoReader reader in readers)
                reader.Dispose();

            foreach (Object video in videos)
                Object.DestroyImmediate(video);

            readers.Clear();
            videos.Clear();

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Take_OneReader_ReadsTheFileAndLoadsNothing()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            FrameVideoReader reader = NewReader();

            CollectionAssert.AreEqual(ExpectedFrame(video, 0), reader.Take(video, 0));

            Assert.IsFalse(SharedOf(reader).isReadingSharedBytes);
            Assert.AreEqual(0, LoadsSinceStart());
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        [Test]
        public void Take_SecondReader_LoadsOnceAndBothMoveToSharedBytes()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeFlatColors(folder, "Ten", 10));
            FrameVideoReader first = NewReader();
            FrameVideoReader second = NewReader();
            first.Take(video, 0);
            second.Take(video, 0);
            Assert.IsTrue(SharedOf(first).sharedStream.WaitForLoad(LoadTimeout));

            // Frame 6 is past the 4 frames each ring holds, so each reader reads again, now from the shared bytes.
            byte[] expected = ExpectedFrame(video, 6);
            CollectionAssert.AreEqual(expected, first.Take(video, 6));
            CollectionAssert.AreEqual(expected, second.Take(video, 6));

            Assert.AreEqual(FrameVideoStreamFormat.CompressionLz4, first.header.compression);
            Assert.IsTrue(SharedOf(first).isReadingSharedBytes);
            Assert.IsTrue(SharedOf(second).isReadingSharedBytes);
            Assert.AreSame(SharedOf(first).sharedStream, SharedOf(second).sharedStream);
            Assert.AreEqual(1, LoadsSinceStart());
            Assert.AreEqual(new FileInfo(video.streamPath).Length, HeldBytesSinceStart());
        }

        [Test]
        public void Take_ReaderOpenedAfterTheLoad_StartsOnSharedBytes()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeFlatColors(folder, "Ten", 10));
            FrameVideoReader first = NewReader();
            FrameVideoReader second = NewReader();
            first.Take(video, 0);
            second.Take(video, 0);
            Assert.IsTrue(SharedOf(first).sharedStream.WaitForLoad(LoadTimeout));

            FrameVideoReader third = NewReader();
            byte[] frame = third.Take(video, 1);

            Assert.IsTrue(SharedOf(third).isReadingSharedBytes);
            CollectionAssert.AreEqual(ExpectedFrame(video, 1), frame);
            Assert.AreEqual(1, LoadsSinceStart());
        }

        [Test]
        public void Dispose_TheLastReader_ReleasesTheBytes()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeFlatColors(folder, "Ten", 10));
            FrameVideoReader first = NewReader();
            FrameVideoReader second = NewReader();
            first.Take(video, 0);
            second.Take(video, 0);
            Assert.IsTrue(SharedOf(first).sharedStream.WaitForLoad(LoadTimeout));

            first.Dispose();
            Assert.AreEqual(new FileInfo(video.streamPath).Length, HeldBytesSinceStart());

            second.Dispose();
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        [Test]
        public void Take_AfterTheStreamPathChanged_ReleasesTheOldStream()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeFlatColors(folder, "Ten", 10));
            FrameVideo other = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            FrameVideoReader first = NewReader();
            FrameVideoReader second = NewReader();
            first.Take(video, 0);
            second.Take(video, 0);
            FrameVideoSharedStream older = SharedOf(first).sharedStream;
            Assert.IsTrue(older.WaitForLoad(LoadTimeout));

            video.streamPathOverride = other.streamPathOverride;
            first.Take(video, 0);
            second.Take(video, 0);
            FrameVideoSharedStream newer = SharedOf(first).sharedStream;
            Assert.IsTrue(newer.WaitForLoad(LoadTimeout));

            Assert.AreNotSame(older, newer);
            Assert.AreEqual(20, first.header.frameCount);
            Assert.AreEqual(new FileInfo(other.streamPath).Length, HeldBytesSinceStart());
            Assert.AreEqual(2, LoadsSinceStart());
        }

        [Test]
        public void Take_HeaderThatFailsToRead_ReleasesTheCount()
        {
            string path = Path.Combine(folder, "Damaged.fvstream");
            File.WriteAllBytes(path, new byte[155]);
            FrameVideo video = Keep(ScriptableObject.CreateInstance<FrameVideo>());
            video.name = "Damaged";
            video.streamPathOverride = path;
            FrameVideoReader first = NewReader();
            FrameVideoReader second = NewReader();

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("can't read its stream file"));
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("can't read its stream file"));
            Assert.IsNull(first.Take(video, 0));
            Assert.IsNull(second.Take(video, 0));

            Assert.IsNotNull(first.lastError);
            Assert.IsNotNull(second.lastError);
            Assert.IsNull(first.openStream);
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        FrameVideoReader NewReader()
        {
            FrameVideoReader reader = new FrameVideoReader();
            readers.Add(reader);
            return reader;
        }

        T Keep<T>(T video) where T : Object
        {
            videos.Add(video);
            return video;
        }

        static FrameVideoStreamCache.SharedStream SharedOf(FrameVideoReader reader)
        {
            Stream stream = reader.openStream;
            Assert.IsInstanceOf<FrameVideoStreamCache.SharedStream>(stream);
            return (FrameVideoStreamCache.SharedStream)stream;
        }

        /// <summary>Reads frame <paramref name="frame"/> straight from the video's stream file and expands it, as a reader would.</summary>
        static byte[] ExpectedFrame(FrameVideo video, int frame)
        {
            using (FileStream stream = File.OpenRead(video.streamPath))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                int size = TestFrameVideos.ReadUnpackedFrame(stream, header, frame, out byte[] frameData);
                byte[] pixels = new byte[header.expandedFrameSize];
                FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, pixels);
                return pixels;
            }
        }

        int LoadsSinceStart()
        {
            return FrameVideoStreamCache.loadCount - loadCountAtStart;
        }

        long HeldBytesSinceStart()
        {
            return FrameVideoStreamCache.heldBytes - heldBytesAtStart;
        }
    }
}
