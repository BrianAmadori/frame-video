using System.IO;
using NUnit.Framework;
using UnityEditor;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// The source's own frame rate and the stream file's size on disk, which every import records and the inspector shows.
    /// Each test writes its clips with ffmpeg into a folder it deletes afterwards.
    /// </summary>
    public class FrameVideoInspectorResultTests
    {
        const string AssetFolder = "Assets/FrameVideoInspectorResultTests";

        string ffmpegPath;
        bool wasBakingPaused;
        int limitMegabytes;

        [SetUp]
        public void SetUp()
        {
            if (!FrameVideoFfmpeg.TryFind(out ffmpegPath, out string _, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video to run these tests.");

            wasBakingPaused = FrameVideoImports.isBakingPaused;
            FrameVideoImports.isBakingPaused = false;
            limitMegabytes = FrameVideoImports.bakeOnImportLimitMegabytes;
            FrameVideoImports.bakeOnImportLimitMegabytes = FrameVideoImports.DefaultBakeOnImportLimitMegabytes;

            if (!AssetDatabase.IsValidFolder(AssetFolder))
                AssetDatabase.CreateFolder("Assets", "FrameVideoInspectorResultTests");
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoImports.isBakingPaused = wasBakingPaused;
            FrameVideoImports.bakeOnImportLimitMegabytes = limitMegabytes;
            AssetDatabase.DeleteAsset(AssetFolder);
        }

        [Test]
        public void ClipAt30BakedAt15_ShowsSource30And15FramesPerSecond()
        {
            string assetPath = WriteMp4("Thirty", "testsrc=s=32x16:r=30:d=1");
            FrameVideo video = Reimport(assetPath, importer => importer.frameRate = 15);

            Assert.AreEqual(30f, video.sourceFramesPerSecond);
            Assert.AreEqual(15f, video.framesPerSecond);
            Assert.AreEqual("Frame Rate (source 30)", FrameVideoImporterEditor.FrameRateText(video));
        }

        [Test]
        public void ClipAt29_97_ShowsSource29_97()
        {
            string assetPath = WriteMp4("NtscRate", "testsrc=s=32x16:r=30000/1001:d=1");
            FrameVideo video = Import(assetPath);

            Assert.AreEqual(30000f / 1001f, video.sourceFramesPerSecond, 1e-4f);
            Assert.AreEqual("Frame Rate (source 29.97)", FrameVideoImporterEditor.FrameRateText(video));
        }

        [Test]
        public void StreamBytes_IsTheStreamFilesLength()
        {
            FrameVideo video = Import(WriteMp4("Size", "testsrc=s=32x16:r=10:d=1"));

            Assert.Greater(video.streamBytes, 0);
            Assert.AreEqual(new FileInfo(video.streamPath).Length, video.streamBytes);
            Assert.AreEqual(EditorUtility.FormatBytes(video.streamBytes), FrameVideoImporterEditor.SizeOnDiskText(video));
        }

        [Test]
        public void RaisingCompressionStrength_LowersStreamBytes()
        {
            // Film-like noise over a test pattern, which RDO at a high strength makes cheaper to pack.
            string assetPath = WriteMp4("Strength", "testsrc2=s=128x64:r=10:d=1,noise=alls=24:allf=t");
            FrameVideo plain = Import(assetPath);
            long plainBytes = plain.streamBytes;
            Assert.AreEqual(UnityEngine.TextureFormat.DXT1, plain.textureFormat);

            FrameVideo strong = Reimport(assetPath, importer => importer.compressionStrength = 64);

            Assert.Less(strong.streamBytes, plainBytes);
            Assert.AreEqual(new FileInfo(strong.streamPath).Length, strong.streamBytes);
        }

        [Test]
        public void LosslessPassNone_StreamBytesIsTheLargerUnpackedFile()
        {
            string assetPath = WriteMp4("Unpacked", "testsrc=s=64x32:r=10:d=1");
            long packedBytes = Import(assetPath).streamBytes;

            FrameVideo unpacked = Reimport(assetPath, importer => importer.losslessPass = FrameVideoLosslessPass.None);

            Assert.AreEqual(new FileInfo(unpacked.streamPath).Length, unpacked.streamBytes);
            Assert.Greater(unpacked.streamBytes, packedBytes);
        }

        [Test]
        public void ClipOverTheLimit_ImportsUnbaked_WithItsSourceRateAndNotBaked()
        {
            // A limit of 0 puts the .mkv over it.
            FrameVideoImports.bakeOnImportLimitMegabytes = 0;
            string assetPath = $"{AssetFolder}/Large.mkv";
            FfmpegProcess.Run(ffmpegPath, $"-v error -y -f lavfi -i testsrc=s=32x16:r=25:d=1 -c:v libx264 -pix_fmt yuv420p \"{FrameVideoSources.PhysicalPath(assetPath)}\"");
            AssetDatabase.ImportAsset(assetPath);

            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);

            Assert.IsFalse(video.isBaked);
            Assert.AreEqual(25f, video.sourceFramesPerSecond);
            Assert.AreEqual(0, video.streamBytes);
            Assert.AreEqual("Frame Rate (source 25)", FrameVideoImporterEditor.FrameRateText(video));
            Assert.AreEqual("Not baked", FrameVideoImporterEditor.SizeOnDiskText(video));
        }

        [Test]
        public void Gif_ShowsTheRateOfItsDelays()
        {
            // Delays of 4 and 6 hundredths: gcd 2, so 50 frames per second, not the rate ffprobe prints.
            string assetPath = $"{AssetFolder}/Delays.gif";
            byte[] palette = { 0, 0, 0, 255, 0, 0, 0, 0, 255, 255, 255, 255 };
            File.WriteAllBytes(FrameVideoSources.PhysicalPath(assetPath), TestGifs.Write(8, 8, palette, new[]
            {
                new TestGifs.Frame { pixels = TestGifs.Fill(64, 1), delay = 4, transparentIndex = -1 },
                new TestGifs.Frame { pixels = TestGifs.Fill(64, 2), delay = 6, transparentIndex = -1 },
            }, 0));
            AssetDatabase.ImportAsset(assetPath);

            FrameVideo video = FrameVideoImports.ImportAndBake(assetPath, offersFfmpegInstall: false);

            Assert.AreEqual(50f, video.sourceFramesPerSecond);
            Assert.AreEqual(50f, video.framesPerSecond);
            Assert.AreEqual(5, video.frameCount);
        }

        /// <summary>Writes an .mp4 of the lavfi <paramref name="source"/> with a .meta that sets Frame Video, and returns its asset path, not yet imported.</summary>
        string WriteMp4(string name, string source)
        {
            string assetPath = $"{AssetFolder}/{name}.mp4";
            string file = FrameVideoSources.PhysicalPath(assetPath);
            FfmpegProcess.Run(ffmpegPath, $"-v error -y -f lavfi -i {source} -c:v libx264 -pix_fmt yuv420p \"{file}\"");
            FrameVideoImporter.WriteMeta(file);
            return assetPath;
        }

        static FrameVideo Import(string assetPath)
        {
            AssetDatabase.ImportAsset(assetPath);
            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
            Assert.IsTrue(video.isBaked, assetPath);
            return video;
        }

        /// <summary>Imports the video, changes its settings with <paramref name="change"/>, and imports it again.</summary>
        static FrameVideo Reimport(string assetPath, System.Action<FrameVideoImporter> change)
        {
            Import(assetPath);
            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(assetPath);
            change(importer);
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
        }
    }
}
