using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Timeline;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoImporterTests
    {
        const string AssetFolder = "Assets/FrameVideoImporterTests";

        string ffmpegPath;

        /// <summary>Whether a cancel paused baking in the editor session before the test, which the test leaves as it found it.</summary>
        bool wasBakingPaused;

        [SetUp]
        public void SetUp()
        {
            if (!FrameVideoFfmpeg.TryFind(out ffmpegPath, out string _, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video to run the importer tests.");

            wasBakingPaused = FrameVideoImports.isBakingPaused;
            FrameVideoImports.isBakingPaused = false;

            if (!AssetDatabase.IsValidFolder(AssetFolder))
                AssetDatabase.CreateFolder("Assets", "FrameVideoImporterTests");
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoBaker.CancelsForTests = () => false;
            FrameVideoFfmpeg.isHiddenForTests = false;
            FrameVideoImports.isBakingPaused = wasBakingPaused;
            AssetDatabase.DeleteAsset(AssetFolder);
        }

        [Test]
        public void CompressionStrength_IsEnabledForBc1AndBc7()
        {
            // The inspector greys the field out only for a format no RDO pass rewrites. Both formats now have a pass.
            Assert.IsTrue(FrameVideoImporterEditor.SupportsRdo(FrameVideoBlockFormat.Bc1));
            Assert.IsTrue(FrameVideoImporterEditor.SupportsRdo(FrameVideoBlockFormat.Bc7));
        }

        [Test]
        public void ChangingASettingWhileBakingIsPaused_BakesWhenTheUserAskedForIt()
        {
            // After a cancel, a settings change the user applies still bakes: Apply asks for that video's next import to bake.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string assetPath = AssetDatabase.GetAssetPath(video);
            FrameVideoImports.isBakingPaused = true;

            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(assetPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.frameRate)).floatValue = 5;
            settings.ApplyModifiedPropertiesWithoutUndo();
            FrameVideoImports.ForceNextBake(AssetDatabase.AssetPathToGUID(assetPath));
            importer.SaveAndReimport();

            Assert.AreEqual(5, AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath).frameCount);
            Assert.IsTrue(FrameVideoImports.isBakingPaused);
        }

        [Test]
        public void ChangingTheLoadType_LeavesTheImporterAsItIs()
        {
            // Load Type lives in the Frame Video settings, not in the import settings, so changing it doesn't import or bake the video again.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string assetPath = AssetDatabase.GetAssetPath(video);
            string guid = AssetDatabase.AssetPathToGUID(assetPath);
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(assetPath);
            string importerBefore = EditorJsonUtility.ToJson(importer);
            Hash128 dependenciesBefore = AssetDatabase.GetAssetDependencyHash(guid);
            FrameVideoSettings settings = ScriptableObject.CreateInstance<FrameVideoSettings>();
            settings.hideFlags = HideFlags.DontSave;

            try
            {
                FrameVideoSettingsProvider.SetLoadType(settings, new[] { guid }, FrameVideoLoadType.CompressedInMemory);
                AssetDatabase.Refresh();

                Assert.AreEqual(FrameVideoLoadType.CompressedInMemory, settings.LoadTypeOf(video.streamId));
                Assert.IsFalse(EditorUtility.IsDirty(importer));
                Assert.AreEqual(importerBefore, EditorJsonUtility.ToJson(importer));
                Assert.AreEqual(dependenciesBefore, AssetDatabase.GetAssetDependencyHash(guid));
            }
            finally
            {
                Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public void BakeThatThrows_StillImportsAnUnbakedFrameVideo()
        {
            // An unexpected exception in the bake logs an import error, and the video file keeps a frame video, so references to it stay.
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
            FrameVideoBaker.CancelsForTests = () => throw new System.InvalidOperationException("a bake bug");

            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);

            Assert.IsNotNull(video);
            Assert.IsFalse(video.isBaked);
            Assert.IsNull(FrameVideoArtifacts.StreamPathOf(video.streamId));
        }

        [Test]
        public void ImportWithoutFfmpeg_BakesOnceFfmpegIsFoundAndTheUserAgrees()
        {
            // Imported while ffmpeg is missing, the video stays unbaked, even after ffmpeg is found. The bake the offer runs on yes then bakes it.
            FrameVideoFfmpeg.isHiddenForTests = true;
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string assetPath = AssetDatabase.GetAssetPath(video);
            Assert.IsFalse(video.isBaked);

            FrameVideoFfmpeg.isHiddenForTests = false;
            AssetDatabase.Refresh();
            Assert.IsFalse(AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath).isBaked);

            FrameVideoImports.BakeUnbaked();

            Assert.AreEqual(10, AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath).frameCount);
        }

        [Test]
        public void CanceledBake_PausesLaterBakesUntilBakeIsClicked()
        {
            // After a cancel, the next import stays unbaked without a bake. Bake on the first video still bakes it.
            FrameVideoBaker.CancelsForTests = () => true;
            FrameVideo first = ImportFrameVideo("White64x48", 64, 48);
            string firstPath = AssetDatabase.GetAssetPath(first);
            Assert.IsFalse(first.isBaked);
            Assert.IsTrue(FrameVideoImports.isBakingPaused);

            FrameVideoBaker.CancelsForTests = () => false;
            FrameVideo second = ImportFrameVideo("White30x18", 30, 18);
            Assert.IsFalse(second.isBaked);

            FrameVideo baked = FrameVideoImports.ImportAndBake(firstPath, offersFfmpegInstall: false);
            Assert.AreEqual(10, baked.frameCount);
            Assert.IsTrue(FrameVideoImports.isBakingPaused);
        }

        [Test]
        public void UnbakedImport_BakesInTheSessionCheck()
        {
            // Unity keeps an unbaked import's result, so the session check imports the video again once baking may resume.
            FrameVideoBaker.CancelsForTests = () => true;
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string assetPath = AssetDatabase.GetAssetPath(video);
            Assert.IsFalse(video.isBaked);

            FrameVideoBaker.CancelsForTests = () => false;
            FrameVideoImports.isBakingPaused = false;
            FrameVideoImports.BakeUnbaked();

            Assert.AreEqual(10, AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath).frameCount);
        }

        [Test]
        public void Build_StagesTheImportedStream()
        {
            // The build check passes, and the staged copy, named by stream ID, holds the same bytes as the import's stream.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string staging = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());

            try
            {
                CollectionAssert.IsEmpty(FrameVideoBuildStep.Check(new[] { video }, BuildTarget.StandaloneWindows64));

                FrameVideoBuildStep.Stage(new[] { video }, staging);

                string staged = Path.Combine(staging, FrameVideoBuildPath.FileName(video.streamId));
                CollectionAssert.AreEqual(File.ReadAllBytes(video.streamPath), File.ReadAllBytes(staged));
            }
            finally
            {
                FrameVideoBuildStep.ClearStaging(staging);
            }
        }

        [Test]
        public void Build_StopsOnAnUnbakedVideo()
        {
            // A canceled bake leaves the video unbaked, and the build check names it.
            FrameVideoBaker.CancelsForTests = () => true;
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);

            System.Collections.Generic.List<string> problems = FrameVideoBuildStep.Check(new[] { video }, BuildTarget.StandaloneWindows64);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("White64x48", problems[0]);
        }

        [Test]
        public void ClearingTheOverride_GivesBackAVideoClip()
        {
            // Unity's own importer takes the file back, and the frame video is gone.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string assetPath = AssetDatabase.GetAssetPath(video);

            AssetDatabase.ClearImporterOverride(assetPath);

            Assert.AreEqual(typeof(UnityEngine.Video.VideoClip), AssetDatabase.GetMainAssetTypeAtPath(assetPath));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath));
        }

        [Test]
        public void AddingAVideoToATrack_SwitchesItsImporterAndAddsItsFrameVideo()
        {
            // A video imported as a VideoClip, added to a Frame Video track, becomes a frame video and plays in the new clip.
            string assetPath = WriteVideo("White64x48", 64, 48, false);
            AssetDatabase.ImportAsset(assetPath);
            TimelineAsset timeline = ScriptableObject.CreateInstance<TimelineAsset>();

            try
            {
                FrameVideoTrack track = timeline.CreateTrack<FrameVideoTrack>(null, "Frame Video");

                Assert.IsTrue(FrameVideoTrackClips.AddFromSource(new TrackAsset[] { track }, assetPath));

                Assert.IsTrue(FrameVideoImporter.IsImportedBy(assetPath));
                FrameVideo video = ((FrameVideoClip)track.GetClips().Single().asset).video;
                Assert.AreEqual(AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath), video);
                Assert.AreEqual(10, video.frameCount);
            }
            finally
            {
                Object.DestroyImmediate(timeline);
            }
        }

        [Test]
        public void SwitchingToTheImporter_BakesTheVideo()
        {
            // A 1 s white video at 10 fps, 64x48, imported as a VideoClip first, then switched to the frame video importer.
            string assetPath = WriteVideo("White64x48", 64, 48, false);
            AssetDatabase.ImportAsset(assetPath);

            AssetDatabase.SetImporterOverride<FrameVideoImporter>(assetPath);

            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
            Assert.IsNotNull(video);
            Assert.AreEqual(10, video.frameCount);
            Assert.AreEqual(10, video.framesPerSecond);
            Assert.AreEqual(64, video.width);
            Assert.AreEqual(48, video.height);
            Assert.AreEqual(64, video.contentWidth);
            Assert.AreEqual(48, video.contentHeight);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(assetPath), video.streamId);
        }

        [Test]
        public void OddSizedVideo_PadsToWholeBlocks()
        {
            // 30x18 pads to 32x20, the next multiples of 4, and keeps 30x18 as its content.
            FrameVideo video = ImportFrameVideo("White30x18", 30, 18);

            Assert.AreEqual(32, video.width);
            Assert.AreEqual(20, video.height);
            Assert.AreEqual(30, video.contentWidth);
            Assert.AreEqual(18, video.contentHeight);
        }

        [Test]
        public void ImportedStream_HoldsTheBakedFrames()
        {
            // The stream file found among the import results has the header of the bake: 10 frames of 64x48.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);

            string streamPath = video.streamPath;
            Assert.IsTrue(File.Exists(streamPath), streamPath);

            using (FileStream stream = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                Assert.AreEqual(10, header.frameCount);
                Assert.AreEqual(64, header.width);
                Assert.AreEqual(48, header.height);
            }
        }

        [Test]
        public void ChangingASetting_BakesAgain()
        {
            // At 5 fps, the 1 s video bakes 5 frames, into a new stream file.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            string assetPath = AssetDatabase.GetAssetPath(video);
            string firstStreamPath = video.streamPath;

            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(assetPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.frameRate)).floatValue = 5;
            settings.ApplyModifiedPropertiesWithoutUndo();
            importer.SaveAndReimport();

            video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
            Assert.AreEqual(5, video.frameCount);
            Assert.AreEqual(5, video.framesPerSecond);
            Assert.AreNotEqual(firstStreamPath, video.streamPath);
            StringAssert.Contains("frameRate: 5", File.ReadAllText(assetPath + ".meta"));
        }

        [Test]
        public void CopiedVideo_BakesOnItsOwn()
        {
            // The copy keeps the importer, and bakes under its own GUID. Unity stores import results by content, so the two identical bakes may share one file.
            FrameVideo original = ImportFrameVideo("White64x48", 64, 48);
            string originalPath = AssetDatabase.GetAssetPath(original);
            string copyPath = $"{AssetFolder}/Copy.mp4";

            Assert.IsTrue(AssetDatabase.CopyAsset(originalPath, copyPath));

            Assert.IsTrue(FrameVideoImporter.IsImportedBy(copyPath));
            FrameVideo copy = AssetDatabase.LoadAssetAtPath<FrameVideo>(copyPath);
            Assert.AreEqual(10, copy.frameCount);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(copyPath), copy.streamId);
            Assert.IsTrue(File.Exists(copy.streamPath), copy.streamPath);
        }

        [Test]
        public void CanceledImport_LeavesNoStream()
        {
            // A bake canceled after it started writing leaves the frame video unbaked, and no stream among the import results.
            int progressChecks = 0;
            FrameVideoBaker.CancelsForTests = () => ++progressChecks > 4;

            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);

            Assert.IsFalse(video.isBaked);
            Assert.IsNull(FrameVideoArtifacts.StreamPathOf(video.streamId));
        }

        /// <summary>
        /// Writes a 1 s white video at 10 fps into the test folder, and, with <paramref name="importsAsFrameVideo"/>, a .meta that sets its importer
        /// to <see cref="FrameVideoImporter"/>, as a clone of a project that uses it has. Returns its asset path, not yet imported.
        /// </summary>
        string WriteVideo(string name, int width, int height, bool importsAsFrameVideo)
        {
            string assetPath = $"{AssetFolder}/{name}.mp4";
            string file = FrameVideoSources.PhysicalPath(assetPath);
            FfmpegProcess.Run(ffmpegPath, $"-v error -y -f lavfi -i color=c=white:s={width}x{height}:r=10:d=1 -c:v libx264 -pix_fmt yuv420p \"{file}\"");

            if (importsAsFrameVideo)
            {
                // Unity names the override as assembly:namespace:type.
                System.Type type = typeof(FrameVideoImporter);
                string importer = $"{type.Assembly.GetName().Name}:{type.Namespace}:{type.Name}";
                File.WriteAllText(file + ".meta", $"fileFormatVersion: 2\nguid: {GUID.Generate()}\nimporterOverride: {importer}\n");
            }

            return assetPath;
        }

        [Test]
        public void Import_NewVideo_LosslessPassDefaultsToAuto()
        {
            // Auto keeps the smaller of Boludin and LZ4 for this opaque BC1 video, and the bake result says which it kept.
            FrameVideo video = ImportFrameVideo("White16x16", 16, 16);
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(video));

            Assert.AreEqual(FrameVideoLosslessPass.Auto, importer.losslessPass);
            Assert.AreEqual((int)FrameVideoLosslessPass.Auto, new SerializedObject(importer).FindProperty(nameof(FrameVideoImporter.losslessPass)).enumValueIndex);
            Assert.AreEqual(FrameVideoLosslessPass.Auto, video.losslessPass);
            StringAssert.IsMatch(@"^(Boludin|LZ4), \d+\.\d% \((Boludin|LZ4): \d+\.\d%\)$", video.losslessPassResult);
        }

        [Test]
        public void BakeSettings_CarryEveryImporterSetting()
        {
            // The importer's settings reach the frame video through BakeSettings, so each must come out as it went in.
            FrameVideo video = ImportFrameVideo("White64x48", 64, 48);
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(video));
            FrameVideoBakeSettings sample = FrameVideoBakeSettingsTests.SampleSettings();

            FrameVideoBakeSettingsTests.SetFields(importer, sample);

            FrameVideoBakeSettingsTests.AssertHasSettings(importer.bakeSettings, importer);
            FrameVideoBakeSettingsTests.AssertHasSettings(sample, importer);
        }

        FrameVideo ImportFrameVideo(string name, int width, int height)
        {
            string assetPath = WriteVideo(name, width, height, true);
            AssetDatabase.Refresh();

            Assert.IsTrue(FrameVideoImporter.IsImportedBy(assetPath), assetPath);
            return AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
        }
    }
}
