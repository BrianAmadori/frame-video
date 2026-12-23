using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Bakes GIFs and other files that ffmpeg decodes, mostly in formats that Unity doesn't import, such as .mkv.
    /// </summary>
    public class FrameVideoFormatTests
    {
        const string AssetFolder = "Assets/FrameVideoFormatTests";

        /// <summary>The 4 colors of every test GIF: black, red, blue and white.</summary>
        static readonly byte[] Palette = { 0, 0, 0, 255, 0, 0, 0, 0, 255, 255, 255, 255 };

        string ffmpegPath;
        bool wasBakingPaused;
        int limitMegabytes;

        [SetUp]
        public void SetUp()
        {
            if (!FrameVideoFfmpeg.TryFind(out ffmpegPath, out string _, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video to run the format tests.");

            wasBakingPaused = FrameVideoImports.isBakingPaused;
            FrameVideoImports.isBakingPaused = false;

            // Save the limit for TearDown, because it is a per-user preference.
            limitMegabytes = FrameVideoImports.bakeOnImportLimitMegabytes;
            FrameVideoImports.bakeOnImportLimitMegabytes = FrameVideoImports.DefaultBakeOnImportLimitMegabytes;

            if (!AssetDatabase.IsValidFolder(AssetFolder))
                AssetDatabase.CreateFolder("Assets", "FrameVideoFormatTests");
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoImports.isBakingPaused = wasBakingPaused;
            FrameVideoImports.bakeOnImportLimitMegabytes = limitMegabytes;
            AssetDatabase.DeleteAsset(AssetFolder);
        }

        [Test]
        public void GifWithTransparency_StaysATexture_ThenBakesWithAlphaAfterCreate()
        {
            // Frame 1 is red with a transparent top-left block, and frame 2 is all blue.
            byte[] first = TestGifs.Fill(64, 1);
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    first[y * 8 + x] = 3;
                }
            }

            string assetPath = WriteGif("Transparent", 8, 8, new[]
            {
                new TestGifs.Frame { pixels = first, delay = 10, transparentIndex = 3 },
                new TestGifs.Frame { pixels = TestGifs.Fill(64, 2), delay = 10, transparentIndex = -1 },
            }, 0);
            AssetDatabase.ImportAsset(assetPath);

            Assert.AreEqual(typeof(Texture2D), AssetDatabase.GetMainAssetTypeAtPath(assetPath));
            Assert.IsFalse(FrameVideoImporter.IsImportedBy(assetPath));

            FrameVideo video = FrameVideoImports.ImportAndBake(assetPath, offersFfmpegInstall: false);

            Assert.IsTrue(FrameVideoImporter.IsImportedBy(assetPath));
            Assert.AreEqual(TextureFormat.BC7, video.textureFormat);
            Assert.AreEqual(2, video.frameCount);
            // Both frames show for 10 hundredths of a second.
            Assert.AreEqual(10f, video.framesPerSecond);
            // 8x8 pixels are 4 blocks, and one of them is transparent.
            Assert.AreEqual(3, CountStored(StoredBlocks(video, 0)), "the transparent block is stored");
            Assert.AreEqual(4, CountStored(StoredBlocks(video, 1)));
        }

        [Test]
        public void OpaqueGif_BakesAsBc1()
        {
            string assetPath = WriteGif("Opaque", 8, 8, new[] { Frame(1, 10), Frame(2, 10) }, 0);
            AssetDatabase.ImportAsset(assetPath);

            FrameVideo video = FrameVideoImports.ImportAndBake(assetPath, offersFfmpegInstall: false);

            Assert.AreEqual(TextureFormat.DXT1, video.textureFormat);
        }

        [Test]
        public void GifWithDelays10And30_Bakes4FramesAt10FramesPerSecond_AndHeldFramesShareBytes()
        {
            // gcd(10, 30) = 10 hundredths a frame, so 10 frames per second.
            string assetPath = WriteGif("Delays", 8, 8, new[] { Frame(1, 10), Frame(2, 30) }, 0);
            AssetDatabase.ImportAsset(assetPath);

            FrameVideo video = FrameVideoImports.ImportAndBake(assetPath, offersFfmpegInstall: false);

            // 10 + 30 hundredths are 1 + 3 frames.
            Assert.AreEqual(4, video.frameCount);
            Assert.AreEqual(10f, video.framesPerSecond);

            using (FileStream stream = OpenStream(video))
            {
                long[] offsets = FrameVideoStreamFormat.ReadHeader(stream).frameOffsets;
                Assert.AreNotEqual(offsets[0], offsets[1]);
                Assert.AreEqual(offsets[1], offsets[2]);
                Assert.AreEqual(offsets[1], offsets[3]);
            }
        }

        [Test]
        public void GifWithDelays3And10_BakesAt50FramesPerSecond()
        {
            // gcd(3, 10) = 1, so the bake stops at its limit of 50 frames per second.
            string assetPath = WriteGif("Odd", 8, 8, new[] { Frame(1, 3), Frame(2, 10) }, 0);
            AssetDatabase.ImportAsset(assetPath);

            FrameVideo video = FrameVideoImports.ImportAndBake(assetPath, offersFfmpegInstall: false);

            Assert.AreEqual(50f, video.framesPerSecond);
            // 13 hundredths at 2 a frame are 6.5 frames, rounded to 7.
            Assert.AreEqual(7, video.frameCount);

            using (FileStream stream = OpenStream(video))
            {
                long[] offsets = FrameVideoStreamFormat.ReadHeader(stream).frameOffsets;
                // The second image starts at 3 / 2 = 1.5, rounded to 2.
                Assert.AreEqual(offsets[0], offsets[1]);
                Assert.AreNotEqual(offsets[1], offsets[2]);

                // The second image shows for the last 5 frames.
                for (int frame = 3; frame < 7; frame++)
                {
                    Assert.AreEqual(offsets[2], offsets[frame], $"frame {frame}");
                }
            }
        }

        [Test]
        public void GifLoopCount_SetsWrap()
        {
            // Looping forever and playing twice both give Loop. Playing once (no loop block) gives Hold.
            string forever = WriteGif("Forever", 8, 8, new[] { Frame(1, 10), Frame(2, 10) }, 0);
            string twice = WriteGif("Twice", 8, 8, new[] { Frame(1, 10), Frame(2, 10) }, 1);
            string once = WriteGif("Once", 8, 8, new[] { Frame(1, 10), Frame(2, 10) }, null);
            AssetDatabase.Refresh();

            Assert.AreEqual(FrameVideoWrap.Loop, FrameVideoImports.ImportAndBake(forever, offersFfmpegInstall: false).wrap);
            Assert.AreEqual(FrameVideoWrap.Loop, FrameVideoImports.ImportAndBake(twice, offersFfmpegInstall: false).wrap);
            Assert.AreEqual(FrameVideoWrap.Hold, FrameVideoImports.ImportAndBake(once, offersFfmpegInstall: false).wrap);
            Assert.AreEqual(FrameVideoWrap.Loop, ((FrameVideoImporter)AssetImporter.GetAtPath(forever)).wrap);
        }

        [Test]
        public void GifSwitchedInTheImporterDropdown_TakesItsLoopCountOnce()
        {
            // The dropdown only sets the importer override, and this GIF loops forever.
            string assetPath = WriteGif("Dropdown", 8, 8, new[] { Frame(1, 10), Frame(2, 10) }, 0);
            AssetDatabase.ImportAsset(assetPath);

            AssetDatabase.SetImporterOverride<FrameVideoImporter>(assetPath);

            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(assetPath);
            Assert.AreEqual(FrameVideoWrap.Loop, importer.wrap);
            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);
            Assert.AreEqual(FrameVideoWrap.Loop, video.wrap);
            Assert.AreEqual(2, video.frameCount);

            // The user picks Hold, which stays through a re-import.
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.wrap)).enumValueIndex = (int)FrameVideoWrap.Hold;
            settings.ApplyModifiedPropertiesWithoutUndo();
            importer.SaveAndReimport();
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);

            Assert.AreEqual(FrameVideoWrap.Hold, ((FrameVideoImporter)AssetImporter.GetAtPath(assetPath)).wrap);
            Assert.AreEqual(FrameVideoWrap.Hold, AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath).wrap);
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath).isBaked);
        }

        [Test]
        public void GifOverTheLimit_StillBakesThroughCreate()
        {
            // A limit of 0 puts every file over it, but Create still bakes.
            FrameVideoImports.bakeOnImportLimitMegabytes = 0;
            string assetPath = WriteGif("OverLimit", 8, 8, new[] { Frame(1, 10), Frame(2, 10) }, 0);
            AssetDatabase.ImportAsset(assetPath);

            FrameVideo created = null;
            FrameVideoSources.FindOrCreate(assetPath, video => created = video);

            Assert.IsNotNull(created);
            Assert.IsTrue(created.isBaked);
        }

        [Test]
        public void Mkv_BakesTheSameFramesAsTheSameClipInAnMp4()
        {
            // The .mkv holds a copy of the .mp4's H.264 stream, so both decode alike.
            string mp4 = $"{AssetFolder}/Clip.mp4";
            string mkv = $"{AssetFolder}/Clip.mkv";
            Ffmpeg($"-f lavfi -i testsrc=s=32x16:r=10:d=1 -c:v libx264 -pix_fmt yuv420p \"{Physical(mp4)}\"");
            Ffmpeg($"-i \"{Physical(mp4)}\" -c copy \"{Physical(mkv)}\"");
            WriteFrameVideoMeta(mp4);
            AssetDatabase.Refresh();

            Assert.IsTrue(FrameVideoImporter.IsImportedBy(mkv));
            FrameVideo fromMp4 = AssetDatabase.LoadAssetAtPath<FrameVideo>(mp4);
            FrameVideo fromMkv = AssetDatabase.LoadAssetAtPath<FrameVideo>(mkv);
            Assert.AreEqual(10, fromMkv.frameCount);
            Assert.AreEqual(fromMp4.frameCount, fromMkv.frameCount);

            using (FileStream mp4Stream = OpenStream(fromMp4))
            using (FileStream mkvStream = OpenStream(fromMkv))
            {
                FrameVideoStreamHeader mp4Header = FrameVideoStreamFormat.ReadHeader(mp4Stream);
                FrameVideoStreamHeader mkvHeader = FrameVideoStreamFormat.ReadHeader(mkvStream);

                for (int frame = 0; frame < mkvHeader.frameCount; frame++)
                {
                    int mp4Size = TestFrameVideos.ReadUnpackedFrame(mp4Stream, mp4Header, frame, out byte[] mp4Data);
                    int mkvSize = TestFrameVideos.ReadUnpackedFrame(mkvStream, mkvHeader, frame, out byte[] mkvData);
                    Assert.AreEqual(mp4Size, mkvSize, $"frame {frame}");
                    CollectionAssert.AreEqual(mp4Data, mkvData, $"frame {frame}");
                }
            }
        }

        [Test]
        public void Mkv_BakesOnImportUnderTheLimit_AndWaitsForBakeOverIt()
        {
            // 16 raw 4:2:0 frames of 256x256 are 16 x 98,304 bytes, about 1.5 MB.
            string under = $"{AssetFolder}/Under.mkv";
            string over = $"{AssetFolder}/Over.mkv";
            WriteRawMkv(under);
            WriteRawMkv(over);
            long size = new FileInfo(Physical(under)).Length;
            Assert.That(size, Is.InRange(1024L * 1024, 2L * 1024 * 1024), "the clip isn't between 1 and 2 MB");

            FrameVideoImports.bakeOnImportLimitMegabytes = 2;
            AssetDatabase.ImportAsset(under);
            FrameVideoImports.bakeOnImportLimitMegabytes = 1;
            AssetDatabase.ImportAsset(over);

            Assert.AreEqual(16, AssetDatabase.LoadAssetAtPath<FrameVideo>(under).frameCount);
            FrameVideo held = AssetDatabase.LoadAssetAtPath<FrameVideo>(over);
            Assert.IsFalse(held.isBaked);
            Assert.IsTrue(FrameVideoImporter.IsHeldByBakeOnImportLimit(over));

            // The offer skips it, because it has its own Bake button.
            CollectionAssert.DoesNotContain(FrameVideoImports.FindUnbaked(), held);

            // The Bake button bakes it and records that the user asked.
            Assert.AreEqual(16, FrameVideoImports.ImportAndBake(over, offersFfmpegInstall: false).frameCount);
            Assert.IsFalse(FrameVideoImporter.IsHeldByBakeOnImportLimit(over));
            StringAssert.Contains("bakeApproved: 1", File.ReadAllText(Physical(over) + ".meta"));

            // A plain re-import bakes it again, even over the limit.
            AssetDatabase.ImportAsset(over, ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(16, AssetDatabase.LoadAssetAtPath<FrameVideo>(over).frameCount);
        }

        [Test]
        public void Mkv_IsFoundForTheBuild()
        {
            // The build step must find a .mkv, even with no importer in its .meta.
            string mkv = $"{AssetFolder}/Build.mkv";
            Ffmpeg($"-f lavfi -i color=c=white:s=16x16:r=10:d=1 -c:v libx264 -pix_fmt yuv420p \"{Physical(mkv)}\"");
            AssetDatabase.ImportAsset(mkv);

            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(mkv);
            CollectionAssert.Contains(FrameVideoSources.FindAll(), video);
            CollectionAssert.IsEmpty(FrameVideoBuildStep.Check(new[] { video }, BuildTarget.StandaloneWindows64));
        }

        // Each clip is 16x16. 25 fps is a rate that MXF supports.
        [TestCase("mkv", "-c:v ffv1 -pix_fmt yuva420p", true)]
        [TestCase("apng", "-c:v apng -pix_fmt rgba -f apng", true)]
        [TestCase("mov", "-c:v prores_ks -profile:v 4 -pix_fmt yuva444p10le", true)]
        [TestCase("flv", "-c:v flv1 -pix_fmt yuv420p", false)]
        [TestCase("m2ts", "-c:v mpeg2video -pix_fmt yuv420p -f mpegts -mpegts_m2ts_mode 1", false)]
        [TestCase("mxf", "-c:v mpeg2video -pix_fmt yuv422p -b:v 10M", false)]
        public void Format_BakesWithItsAlpha(string extension, string encode, bool hasAlpha)
        {
            string assetPath = $"{AssetFolder}/Clip.{extension}";
            string source = "color=c=red:s=16x16:r=25:d=1,format=rgba,geq=r=255:g=0:b=0:a='if(lt(X,8),0,255)'";
            Ffmpeg($"-f lavfi -i \"{source}\" {encode} \"{Physical(assetPath)}\"");

            // Set the importer for the .mov, because Unity imports that format itself.
            if (!FrameVideoImporter.HasDefaultExtension(assetPath))
                WriteFrameVideoMeta(assetPath);

            AssetDatabase.ImportAsset(assetPath);
            FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(assetPath);

            Assert.IsTrue(video.isBaked, assetPath);
            if (!hasAlpha)
            {
                Assert.AreEqual(TextureFormat.DXT1, video.textureFormat);
                return;
            }

            Assert.AreEqual(TextureFormat.BC7, video.textureFormat);
            // The left half is transparent, so its block columns are empty.
            bool[] stored = StoredBlocks(video, 0);
            for (int block = 0; block < stored.Length; block++)
            {
                bool isRightHalf = block % 4 >= 2;
                Assert.AreEqual(isRightHalf, stored[block], $"block {block}");
            }
        }

        static TestGifs.Frame Frame(byte index, int delay)
        {
            return new TestGifs.Frame { pixels = TestGifs.Fill(64, index), delay = delay, transparentIndex = -1 };
        }

        /// <summary>Writes a GIF into the test folder. Returns its asset path, which isn't imported yet.</summary>
        static string WriteGif(string name, int width, int height, IReadOnlyList<TestGifs.Frame> frames, int? loopCount)
        {
            string assetPath = $"{AssetFolder}/{name}.gif";
            File.WriteAllBytes(Physical(assetPath), TestGifs.Write(width, height, Palette, frames, loopCount));
            return assetPath;
        }

        void WriteRawMkv(string assetPath)
        {
            Ffmpeg($"-f lavfi -i color=c=white:s=256x256:r=10:d=1.6 -c:v rawvideo -pix_fmt yuv420p \"{Physical(assetPath)}\"");
        }

        void Ffmpeg(string arguments)
        {
            FfmpegProcess.Run(ffmpegPath, "-v error -y " + arguments);
        }

        /// <summary>Writes a .meta that sets the Frame Video importer for the first import of <paramref name="assetPath"/>.</summary>
        static void WriteFrameVideoMeta(string assetPath)
        {
            FrameVideoImporter.WriteMeta(Physical(assetPath));
        }

        static string Physical(string assetPath)
        {
            return FrameVideoSources.PhysicalPath(assetPath);
        }

        static FileStream OpenStream(FrameVideo video)
        {
            return new FileStream(video.streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        static bool[] StoredBlocks(FrameVideo video, int frame)
        {
            using (FileStream stream = OpenStream(video))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                int size = TestFrameVideos.ReadUnpackedFrame(stream, header, frame, out byte[] frameData);
                bool[] stored = new bool[header.blockCount];
                FrameVideoBlockMap.Read(frameData, size, header.blockCount, stored);
                return stored;
            }
        }

        static int CountStored(bool[] stored)
        {
            int count = 0;
            foreach (bool isStored in stored)
            {
                if (isStored)
                    count++;
            }

            return count;
        }
    }
}
