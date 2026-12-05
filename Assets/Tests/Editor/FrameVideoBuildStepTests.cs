using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBuildStepTests
    {
        string folder;
        FrameVideo ember;
        FrameVideo sunrise;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            ember = TestFrameVideos.BakeBlack(folder, "Ember", 3);
            sunrise = TestFrameVideos.BakeBlack(folder, "Sunrise", 5);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(ember);
            Object.DestroyImmediate(sunrise);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Stage_CopiesEachStreamNamedByItsStreamId()
        {
            string staging = Path.Combine(folder, "Staging");

            FrameVideoBuildStep.Stage(new[] { ember, sunrise }, staging);

            CollectionAssert.AreEquivalent(new[] { "Ember-id.fvstream", "Sunrise-id.fvstream" }, FileNames(staging));
            CollectionAssert.AreEqual(File.ReadAllBytes(ember.streamPath), File.ReadAllBytes(Path.Combine(staging, "Ember-id.fvstream")));
        }

        [Test]
        public void Check_BakedVideosWithReadableStreams_HaveNoProblems()
        {
            CollectionAssert.IsEmpty(FrameVideoBuildStep.Check(new[] { ember, sunrise }));
        }

        [Test]
        public void Check_AGitLfsPointerInsteadOfTheStream_StopsTheBuild()
        {
            File.WriteAllText(sunrise.streamPath, "version https://git-lfs.github.com/spec/v1\noid sha256:0000\nsize 1234\n");

            List<string> problems = FrameVideoBuildStep.Check(new[] { ember, sunrise });

            Assert.AreEqual(1, problems.Count);
            StringAssert.StartsWith("Sunrise: its stream file", problems[0]);
            StringAssert.Contains("git lfs pull", problems[0]);
        }

        [Test]
        public void Check_AMissingStream_StopsTheBuild()
        {
            File.Delete(ember.streamPath);

            List<string> problems = FrameVideoBuildStep.Check(new[] { ember });

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("is missing", problems[0]);
        }

        [Test]
        public void Check_AStreamFromAnotherBake_StopsTheBuild()
        {
            // The asset says 5 frames, but its stream file holds Ember's 3.
            File.Copy(ember.streamPath, sunrise.streamPath, true);

            List<string> problems = FrameVideoBuildStep.Check(new[] { sunrise });

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("doesn't match the bake result", problems[0]);
        }

        static List<string> FileNames(string directory)
        {
            List<string> names = new List<string>();
            foreach (string path in Directory.GetFiles(directory))
            {
                names.Add(Path.GetFileName(path));
            }

            return names;
        }
    }
}
