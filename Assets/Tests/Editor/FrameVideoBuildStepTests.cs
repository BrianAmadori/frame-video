using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using Object = UnityEngine.Object;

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
            FrameVideoBuildStep.ResetState();
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoBuildStep.ResetState();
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
            CollectionAssert.IsEmpty(FrameVideoBuildStep.Check(new[] { ember, sunrise }, BuildTarget.StandaloneWindows64));
        }

        [Test]
        public void Check_AnUnreadableStream_StopsTheBuildAndAsksForABake()
        {
            File.WriteAllText(sunrise.streamPath, "not a stream file");

            List<string> problems = FrameVideoBuildStep.Check(new[] { ember, sunrise }, BuildTarget.StandaloneWindows64);

            Assert.AreEqual(1, problems.Count);
            StringAssert.StartsWith("Sunrise: its stream file", problems[0]);
            StringAssert.EndsWith("Bake it again.", problems[0]);
        }

        [Test]
        public void Check_AMissingStream_StopsTheBuild()
        {
            File.Delete(ember.streamPath);

            List<string> problems = FrameVideoBuildStep.Check(new[] { ember }, BuildTarget.StandaloneWindows64);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("no stream file of its latest bake", problems[0]);
        }

        [Test]
        public void BakeMissingStreams_BakesOnlyTheVideoWhoseStreamIsMissing()
        {
            // Of two baked frame videos, only Sunrise has lost its stream, so the build asks for exactly one bake.
            File.Delete(sunrise.streamPath);
            List<FrameVideo> baked = new List<FrameVideo>();
            Func<FrameVideo, FrameVideoBakeResult> realBake = FrameVideoStreams.BakeMissing;
            FrameVideoStreams.BakeMissing = video =>
            {
                baked.Add(video);
                return FrameVideoBakeResult.Baked;
            };

            try
            {
                FrameVideoBuildStep.BakeMissingStreams(new[] { ember, sunrise });
            }
            finally
            {
                FrameVideoStreams.BakeMissing = realBake;
            }

            CollectionAssert.AreEqual(new[] { sunrise }, baked);
        }

        [Test]
        public void Check_AStreamFromAnotherBake_StopsTheBuild()
        {
            // The asset says 5 frames, but its stream file holds Ember's 3.
            File.Copy(ember.streamPath, sunrise.streamPath, true);

            List<string> problems = FrameVideoBuildStep.Check(new[] { sunrise }, BuildTarget.StandaloneWindows64);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("doesn't match the bake result", problems[0]);
        }

        [Test]
        public void Check_AStreamWithAnotherContentSizeOrFrameRate_StopsTheBuild()
        {
            // The stream's header says 8x8 content at 10 fps. The asset disagrees once in each.
            ember.contentWidth = 6;
            sunrise.framesPerSecond = 12;

            List<string> problems = FrameVideoBuildStep.Check(new[] { ember, sunrise }, BuildTarget.StandaloneWindows64);

            Assert.AreEqual(2, problems.Count);
            StringAssert.Contains("doesn't match the bake result", problems[0]);
            StringAssert.Contains("doesn't match the bake result", problems[1]);
        }

        [TestCase(BuildTarget.Android)]
        [TestCase(BuildTarget.WebGL)]
        public void Check_ATargetWithNoStreamingAssetsFolder_StopsTheBuild(BuildTarget target)
        {
            List<string> problems = FrameVideoBuildStep.Check(new[] { ember }, target);

            Assert.AreEqual(1, problems.Count);
            StringAssert.StartsWith($"Frame videos can't play on {target}", problems[0]);
        }

        [Test]
        public void Stage_AReadOnlyStream_LeavesAWritableCopyThatClears()
        {
            File.SetAttributes(ember.streamPath, FileAttributes.ReadOnly);
            string staging = Path.Combine(folder, "Staging");

            try
            {
                FrameVideoBuildStep.Stage(new[] { ember }, staging);

                Assert.AreEqual((FileAttributes)0, File.GetAttributes(Path.Combine(staging, "Ember-id.fvstream")) & FileAttributes.ReadOnly);
                FrameVideoBuildStep.ClearStaging(staging);
                Assert.IsFalse(Directory.Exists(staging));
            }
            finally
            {
                File.SetAttributes(ember.streamPath, FileAttributes.Normal);
            }
        }

        [Test]
        public void PrepareThenStop_VideosThatCanShip_HandsTheStagingFolderOverAndLetsTheBuildGoOn()
        {
            string staging = Path.Combine(folder, "Staging");
            string handedOver = null;

            FrameVideoBuildStep.Prepare(new[] { ember, sunrise }, BuildTarget.StandaloneWindows64, staging, path => handedOver = path);
            FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => true);

            Assert.AreEqual(staging, handedOver);
            CollectionAssert.AreEquivalent(new[] { "Ember-id.fvstream", "Sunrise-id.fvstream" }, FileNames(staging));
        }

        [Test]
        public void Stop_WithoutPrepare_StopsABuildOfAProjectWithFrameVideos()
        {
            BuildFailedException failure = Assert.Throws<BuildFailedException>(() => FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => true));

            StringAssert.Contains("build step didn't run", failure.Message);
            Assert.DoesNotThrow(() => FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => false), "a project with no frame videos needs no step");
        }

        [Test]
        public void PrepareThenStop_SeveralProblems_ListsEachAndStagesNothing()
        {
            FrameVideo unbaked = ScriptableObject.CreateInstance<FrameVideo>();
            unbaked.name = "Unbaked";
            File.Delete(sunrise.streamPath);
            string staging = Path.Combine(folder, "Staging");
            bool wasHandedOver = false;

            try
            {
                FrameVideoBuildStep.Prepare(new[] { ember, unbaked, sunrise }, BuildTarget.StandaloneWindows64, staging, path => wasHandedOver = true);
                BuildFailedException failure = Assert.Throws<BuildFailedException>(() => FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => true));

                StringAssert.StartsWith("Frame Video: 2 frame videos can't ship in this build:", failure.Message);
                StringAssert.Contains("\n- Unbaked isn't baked", failure.Message);
                StringAssert.Contains("\n- Sunrise: this machine has no stream file of its latest bake", failure.Message);
                Assert.IsFalse(wasHandedOver);
                Assert.IsFalse(Directory.Exists(staging));
            }
            finally
            {
                Object.DestroyImmediate(unbaked);
            }
        }

        [Test]
        public void Stop_ASecondBuildWithoutPrepare_StopsEvenAfterAPreparedOne()
        {
            // The first build is prepared and checked. A second build whose step didn't run can't ride on the first one's state.
            string staging = Path.Combine(folder, "Staging");
            FrameVideoBuildStep.Prepare(new[] { ember }, BuildTarget.StandaloneWindows64, staging, path => { });
            FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => true);

            Assert.Throws<BuildFailedException>(() => FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => true));
        }

        [Test]
        public void Stop_AfterABuildThatEndedBeforeItsCheck_StopsTheNextBuild()
        {
            // The first build is prepared, then ends (its postprocess resets the state) without the check reading it.
            FrameVideoBuildStep.Prepare(new[] { ember }, BuildTarget.StandaloneWindows64, Path.Combine(folder, "Staging"), path => { });
            FrameVideoBuildStep.ResetState();

            Assert.Throws<BuildFailedException>(() => FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneWindows64, () => true));
        }

        [Test]
        public void Stop_ABuildForAnotherTargetThanThePreparedOne_Stops()
        {
            // A Windows build stopped between its step and its check. A later Linux build whose step didn't run can't use it.
            FrameVideoBuildStep.Prepare(new[] { ember }, BuildTarget.StandaloneWindows64, Path.Combine(folder, "Staging"), path => { });

            Assert.Throws<BuildFailedException>(() => FrameVideoBuildStep.StopOnProblems(BuildTarget.StandaloneLinux64, () => true));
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
