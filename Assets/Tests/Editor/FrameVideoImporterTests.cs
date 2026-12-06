using System.IO;
using NUnit.Framework;
using UnityEditor;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoImporterTests
    {
        const string AssetFolder = "Assets/FrameVideoImporterTests";

        string ffmpegPath;

        [SetUp]
        public void SetUp()
        {
            if (!FrameVideoFfmpeg.TryFind(out ffmpegPath, out string _, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video to run the importer tests.");

            if (!AssetDatabase.IsValidFolder(AssetFolder))
                AssetDatabase.CreateFolder("Assets", "FrameVideoImporterTests");
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoBaker.CancelsForTests = () => false;
            AssetDatabase.DeleteAsset(AssetFolder);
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
            FrameVideoBaker.CancelsForTests = () => true;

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

        FrameVideo ImportFrameVideo(string name, int width, int height)
        {
            string assetPath = WriteVideo(name, width, height, true);
            AssetDatabase.Refresh();

            Assert.IsTrue(FrameVideoImporter.IsImportedBy(assetPath), assetPath);
            return AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
        }
    }
}
