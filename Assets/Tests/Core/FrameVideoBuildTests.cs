using System.Collections.Generic;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBuildTests
    {
        [Test]
        public void BuildPath_NamesTheStreamFileUnderTheFrameVideosFolder()
        {
            Assert.AreEqual("FrameVideos/abc123.fvstream", FrameVideoBuildPath.Of("abc123"));
            Assert.AreEqual("abc123.fvstream", FrameVideoBuildPath.FileName("abc123"));
        }

        [Test]
        public void BuildPath_WithNoStreamId_IsNull()
        {
            Assert.IsNull(FrameVideoBuildPath.Of(null));
            Assert.IsNull(FrameVideoBuildPath.Of(""));
        }

        [Test]
        public void FindProblems_BakedVideosWithTheirOwnStreams_HaveNone()
        {
            List<string> problems = FrameVideoBuildCheck.FindProblems(new[]
            {
                Entry("Ember", "a1"),
                Entry("Sunrise", "b2"),
            });

            CollectionAssert.IsEmpty(problems);
        }

        [Test]
        public void FindProblems_ReportsEachVideoThatCantShip_InOrder()
        {
            FrameVideoBuildEntry unbaked = Entry("Unbaked", "c3");
            unbaked.isBaked = false;

            FrameVideoBuildEntry missingStream = Entry("Missing", "d4");
            missingStream.streamProblem = "its stream file is missing.";

            List<string> problems = FrameVideoBuildCheck.FindProblems(new[]
            {
                Entry("Ember", "a1"),
                unbaked,
                Entry("NoId", ""),
                Entry("Ember copy", "a1"),
                missingStream,
            });

            Assert.AreEqual(4, problems.Count);
            StringAssert.StartsWith("Unbaked isn't baked", problems[0]);
            StringAssert.StartsWith("NoId has no stream ID", problems[1]);
            StringAssert.StartsWith("Ember copy and Ember share the stream ID a1", problems[2]);
            Assert.AreEqual("Missing: its stream file is missing.", problems[3]);
        }

        static FrameVideoBuildEntry Entry(string name, string streamId)
        {
            return new FrameVideoBuildEntry { name = name, streamId = streamId, isBaked = true };
        }
    }
}
