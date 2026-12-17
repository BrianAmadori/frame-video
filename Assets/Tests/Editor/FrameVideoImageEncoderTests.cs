using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoImageEncoderTests
    {
        const string AssetFolder = "Assets/FrameVideoImageEncoderTests";

        string folder;
        string ffmpegPath;
        string ffprobePath;

        /// <summary>Whether a cancel paused baking in the editor session before the test, which the test leaves as it found it.</summary>
        bool wasBakingPaused;

        [SetUp]
        public void SetUp()
        {
            if (!FrameVideoFfmpeg.TryFind(out ffmpegPath, out ffprobePath, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video to run the encode tests.");

            wasBakingPaused = FrameVideoImports.isBakingPaused;
            FrameVideoImports.isBakingPaused = false;

            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
        }

        [TearDown]
        public void TearDown()
        {
            if (EditorWindow.HasOpenInstances<FrameVideoEncodeReviewWindow>())
                EditorWindow.GetWindow<FrameVideoEncodeReviewWindow>().Close();

            FrameVideoBaker.CancelsForTests = () => false;
            FrameVideoImports.isBakingPaused = wasBakingPaused;
            AssetDatabase.DeleteAsset(AssetFolder);

            if (folder != null && Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Encode_ImagesNamedOutOfOrder_PlayInNaturalOrder()
        {
            // f1, f2, f10, f3 and f4 hold gray 0, 64, 255, 128 and pure red. Natural order is f1, f2, f3, f4, f10.
            Color32[] colors = { Gray(0), Gray(64), Gray(255), Gray(128), new Color32(255, 0, 0, 255) };
            string[] names = { "f1", "f2", "f10", "f3", "f4" };
            List<string> images = WriteImages(folder, names, colors, 16, 8);
            string videoFile = Path.Combine(folder, "Images.mp4");

            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, false, 0, videoFile));

            List<byte[]> frames = Decode(videoFile, 16, 8, null);
            Assert.AreEqual(5, frames.Count);
            AssertMeanColor(frames[0], Gray(0), 3, "f1");
            AssertMeanColor(frames[1], Gray(64), 3, "f2");
            AssertMeanColor(frames[2], Gray(128), 3, "f3");
            AssertMeanColor(frames[3], new Color32(255, 0, 0, 255), 8, "f4");
            AssertMeanColor(frames[4], Gray(255), 3, "f10");
        }

        [Test]
        public void Encode_ImagesWithAlpha_GiveAWebmThatKeepsTheAlpha()
        {
            // 16x8 images, transparent on the left half and opaque white on the right, encode to VP9 with alpha.
            Color32 TransparentLeftHalf(int x, int y)
            {
                if (x < 8)
                    return new Color32(0, 0, 0, 0);

                return new Color32(255, 255, 255, 255);
            }

            List<string> images = new List<string>();
            for (int i = 0; i < 3; i++)
            {
                images.Add(WriteImage(Path.Combine(folder, $"smoke_{i}.png"), 16, 8, TransparentLeftHalf));
            }

            bool? hasAlpha = FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, images);
            string videoFile = Path.Combine(folder, "Smoke" + FrameVideoImageEncoder.VideoExtension(hasAlpha == true));

            Assert.AreEqual(true, hasAlpha);
            StringAssert.EndsWith(".webm", videoFile);
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, true, 0, videoFile));

            FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoFile, FfmpegArguments.HostRules)));
            Assert.IsTrue(probe.hasAlpha);

            byte[] frame = Decode(videoFile, 16, 8, probe.decoder)[0];
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int alpha = frame[(y * 16 + x) * 4 + 3];
                    Assert.That(alpha <= 3, $"pixel ({x},{y}) has alpha {alpha}, not transparent");
                }
            }
        }

        [Test]
        public void EncodeThenBake_OddSize_PadsToEvenWithTheEdgeColorAndBakesTheEvenSize()
        {
            // 15x9 gray images grow to 16x10 for 4:2:0. The added column and row repeat the gray edge, so no black line shows,
            // and the baked frame video's picture is 16x10.
            List<string> images = WriteImages(folder, new[] { "a0", "a1" }, new[] { Gray(200), Gray(200) }, 15, 9);
            string videoFile = Path.Combine(folder, "Odd.mp4");
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, false, 0, videoFile));

            List<byte[]> frames = Decode(videoFile, 16, 10, null);
            for (int i = 0; i < frames.Count; i++)
            {
                AssertMeanColor(frames[i], Gray(200), 4, $"frame {i}");
            }

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.frameRate = 0;

            try
            {
                FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoFile, Path.Combine(folder, "Odd.fvstream"));

                Assert.AreEqual(FrameVideoBakeResult.Baked, result);
                Assert.AreEqual(16, video.contentWidth);
                Assert.AreEqual(10, video.contentHeight);
            }
            finally
            {
                Object.DestroyImmediate(video);
            }
        }

        [Test]
        public void Review_AfterEncodingAFolder_PairsEachImageWithItsBakedFrame()
        {
            // The folder holds f1, f2, f10, f3 in gray 0, 64, 255, 128. Frame 2 is f3 on both sides: gray 128, within H.264 and BC1 rounding.
            string imageFolder = AssetFolder + "/Images";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteImages(FrameVideoSources.PhysicalPath(imageFolder), new[] { "f1", "f2", "f10", "f3" }, new[] { Gray(0), Gray(64), Gray(255), Gray(128) }, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);
            Assert.IsNotNull(video);
            Assert.IsTrue(video.isBaked);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(imageFolder), video.encodedFromGuid);
            Assert.AreEqual(AssetFolder + "/Images.mp4", AssetDatabase.GetAssetPath(video));
            Assert.IsTrue(FrameVideoImporter.IsImportedBy(AssetFolder + "/Images.mp4"));

            FrameVideoEncodeReviewWindow review = FrameVideoEncodeReviewWindow.Open(video);

            StringAssert.EndsWith("f3.png", review.ImagePathAt(2));
            Texture2D frame = review.VideoFrameAt(2);
            AssertMeanColor(TestFrameVideos.ToBytes(frame.GetPixels32()), Gray(128), 6, "baked frame 2");

            review.Close();
            Assert.AreEqual(4, FrameVideoSources.ListImages(imageFolder).Count, "closing the review keeps the images");
        }

        [Test]
        public void EncodeAndBake_VideoTooSmallForUnitysImporter_BakesFromTheFileAnyway()
        {
            // 16x8 images encode to a video under 48x48 pixels, which Unity's Windows video importer refuses.
            // The encoded file imports as a frame video from its first import, so Unity's video importer never sees it, and ffmpeg bakes all 3 frames at 16x8.
            string imageFolder = AssetFolder + "/Tiny";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteImages(FrameVideoSources.PhysicalPath(imageFolder), new[] { "t0", "t1", "t2" }, new[] { Gray(40), Gray(120), Gray(200) }, 16, 8);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);

            Assert.IsNotNull(video);
            Assert.IsTrue(video.isBaked);
            Assert.AreEqual(3, video.frameCount);
            Assert.AreEqual(16, video.contentWidth);
            Assert.AreEqual(8, video.contentHeight);
        }

        [Test]
        public void EncodeAndBake_AgainAfterTheBakeRateChanged_KeepsTheImagesRateAndTheBakeRate()
        {
            // The images play at 30 fps. The author then bakes at 15 fps, and encodes again a quality step better.
            string imageFolder = AssetFolder + "/Rates";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteImages(FrameVideoSources.PhysicalPath(imageFolder), new[] { "r0", "r1", "r2", "r3" }, new[] { Gray(0), Gray(64), Gray(128), Gray(192) }, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);
            Assert.IsNotNull(video);
            string videoPath = AssetDatabase.GetAssetPath(video);

            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(videoPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.frameRate)).floatValue = 15;
            settings.ApplyModifiedPropertiesWithoutUndo();
            importer.SaveAndReimport();
            video = AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);

            FrameVideo encodedAgain = FrameVideoImageEncoder.EncodeAndBake(imageFolder, video.encodeFrameRate, 11, 0, video);

            Assert.AreEqual(videoPath, AssetDatabase.GetAssetPath(encodedAgain));
            Assert.AreEqual(30f, encodedAgain.encodeFrameRate);
            Assert.AreEqual(15f, encodedAgain.frameRate);
            Assert.AreEqual(15f, encodedAgain.framesPerSecond);
            Assert.AreEqual(11, encodedAgain.encodeQuality);
        }

        [Test]
        public void EncodeAndBake_ImagesThatGainedAlpha_RenameTheVideoToWebmAndKeepItsGuid()
        {
            // Opaque images encode to Images.mp4. Once they hold alpha, the next encode renames the file to Images.webm,
            // so its GUID, and every reference to its frame video, stays. The bake then keeps alpha, in BC7.
            string imageFolder = AssetFolder + "/Images";
            string physicalFolder = FrameVideoSources.PhysicalPath(imageFolder);
            Directory.CreateDirectory(physicalFolder);
            string[] names = { "a0", "a1", "a2" };
            WriteImages(physicalFolder, names, new[] { Gray(0), Gray(128), Gray(255) }, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);
            Assert.IsNotNull(video);
            Assert.AreEqual(AssetFolder + "/Images.mp4", AssetDatabase.GetAssetPath(video));
            string guid = AssetDatabase.AssetPathToGUID(AssetFolder + "/Images.mp4");

            WriteImages(physicalFolder, names, new[] { new Color32(0, 0, 0, 0), new Color32(128, 128, 128, 128), Gray(255) }, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo encodedAgain = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, video);

            Assert.AreEqual(AssetFolder + "/Images.webm", AssetDatabase.GUIDToAssetPath(guid));
            Assert.IsFalse(File.Exists(FrameVideoSources.PhysicalPath(AssetFolder + "/Images.mp4")));
            Assert.IsTrue(encodedAgain.isBaked);
            Assert.AreEqual(TextureFormat.BC7, encodedAgain.textureFormat);
        }

        [Test]
        public void EncodeAndBake_AgainButTheBakeIsCanceled_KeepsTheEarlierEncodeAndItsSettings()
        {
            // The first encode at CRF 12 bakes. Encoding again at CRF 11 is canceled during its bake, so Images.mp4 goes back to the CRF 12 bytes and settings.
            string imageFolder = AssetFolder + "/Images";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteImages(FrameVideoSources.PhysicalPath(imageFolder), new[] { "c0", "c1", "c2" }, new[] { Gray(0), Gray(128), Gray(255) }, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);
            string videoPath = AssetDatabase.GetAssetPath(video);
            byte[] firstEncode = File.ReadAllBytes(FrameVideoSources.PhysicalPath(videoPath));

            FrameVideoBaker.CancelsForTests = () => true;
            FrameVideo encodedAgain = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 11, 0, video);

            CollectionAssert.AreEqual(firstEncode, File.ReadAllBytes(FrameVideoSources.PhysicalPath(videoPath)));
            Assert.AreEqual(videoPath, AssetDatabase.GetAssetPath(encodedAgain));
            Assert.AreEqual(12, encodedAgain.encodeQuality);
        }

        [Test]
        public void Review_AfterTheVideoImportsAgain_ShowsTheNewImport()
        {
            // Changing the bake rate imports the video again, which replaces its frame video. The open review follows it to the new one.
            string imageFolder = AssetFolder + "/Images";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteImages(FrameVideoSources.PhysicalPath(imageFolder), new[] { "f0", "f1", "f2", "f3" }, new[] { Gray(0), Gray(64), Gray(128), Gray(192) }, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);
            string videoPath = AssetDatabase.GetAssetPath(video);
            FrameVideoEncodeReviewWindow review = FrameVideoEncodeReviewWindow.Open(video);

            FrameVideoImporter importer = (FrameVideoImporter)AssetImporter.GetAtPath(videoPath);
            SerializedObject settings = new SerializedObject(importer);
            settings.FindProperty(nameof(FrameVideoImporter.frameRate)).floatValue = 15;
            settings.ApplyModifiedPropertiesWithoutUndo();
            importer.SaveAndReimport();

            Assert.IsNotNull(review.reviewedVideo);
            Assert.AreEqual(15f, review.reviewedVideo.framesPerSecond);
            Assert.IsNotNull(review.VideoFrameAt(0));
        }

        [Test]
        public void FindRepeatedImages_RepeatsAndALastRepeat_ListsAllButTheLast()
        {
            // a, a, b, b, b: images 1 and 3 repeat the image before. Image 4 repeats too, but the last image always stays.
            string a = WriteImage(Path.Combine(folder, "a.png"), 8, 8, (x, y) => Gray(64));
            string b = WriteImage(Path.Combine(folder, "b.png"), 8, 8, (x, y) => Gray(128));
            List<string> images = new List<string>();
            string[] sources = { a, a, b, b, b };

            for (int i = 0; i < sources.Length; i++)
            {
                string image = Path.Combine(folder, $"f{i}.png");
                File.Copy(sources[i], image);
                images.Add(image);
            }

            CollectionAssert.AreEqual(new[] { 1, 3 }, FrameVideoImageEncoder.FindRepeatedImages(images));
        }

        [Test]
        public void FindRepeatedImages_SameLengthOtherBytes_IsNoRepeat_AndARepeatAfterALengthChangeIsFound()
        {
            // Image 1 has image 0's length but other bytes, so it is no repeat. Image 2 repeats image 1.
            // Image 3's length differs, so neither it nor image 2 is compared; image 4 repeats image 3, which is read only then.
            string[] contents = { "abc", "abd", "abd", "abcd", "abcd", "z" };
            List<string> images = new List<string>();

            for (int i = 0; i < contents.Length; i++)
            {
                string image = Path.Combine(folder, $"g{i}.png");
                File.WriteAllText(image, contents[i]);
                images.Add(image);
            }

            CollectionAssert.AreEqual(new[] { 2, 4 }, FrameVideoImageEncoder.FindRepeatedImages(images));
        }

        [Test]
        public void EncodeAndBake_RepeatedImages_BakesEveryFrameAndStoresTheRepeatOnce([Values(false, true)] bool hasAlpha)
        {
            // Image 1 repeats image 0, so the encode leaves it out. The video then averages 3 frames over 4/30 s, 22.5 fps,
            // so a bake at 30 fps shows the bake took the images' rate. The decode shows frame 0 again in frame 1's place, an exact copy.
            byte alpha = hasAlpha ? (byte)128 : (byte)255;
            Color32[] colors =
            {
                new Color32(64, 64, 64, alpha),
                new Color32(64, 64, 64, alpha),
                new Color32(128, 128, 128, alpha),
                new Color32(192, 192, 192, alpha),
            };

            string imageFolder = AssetFolder + "/Held";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteImages(FrameVideoSources.PhysicalPath(imageFolder), new[] { "h0", "h1", "h2", "h3" }, colors, 64, 48);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);

            Assert.IsNotNull(video);
            Assert.IsTrue(video.isBaked);
            Assert.AreEqual(hasAlpha ? TextureFormat.BC7 : TextureFormat.DXT1, video.textureFormat);
            Assert.AreEqual(4, video.frameCount);
            Assert.AreEqual(30f, video.framesPerSecond);

            using (FileStream stream = new FileStream(video.streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long[] offsets = FrameVideoStreamFormat.ReadHeader(stream).frameOffsets;

                Assert.AreEqual(offsets[0], offsets[1], "frame 1 shares frame 0's bytes");
                Assert.AreNotEqual(offsets[0], offsets[2]);
                Assert.AreNotEqual(offsets[2], offsets[3]);
                Assert.AreNotEqual(offsets[0], offsets[3]);
            }
        }

        internal static Color32 Gray(byte value)
        {
            return new Color32(value, value, value, 255);
        }

        internal static List<string> WriteImages(string directory, string[] names, Color32[] colors, int width, int height)
        {
            List<string> paths = new List<string>();

            for (int i = 0; i < names.Length; i++)
            {
                Color32 color = colors[i];
                paths.Add(WriteImage(Path.Combine(directory, names[i] + ".png"), width, height, (x, y) => color));
            }

            ImageSequenceOrder.Sort(paths);
            return paths;
        }

        internal static string WriteImage(string path, int width, int height, Func<int, int, Color32> colorAt)
        {
            Color32[] pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    pixels[y * width + x] = colorAt(x, y);
                }
            }

            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            texture.SetPixels32(pixels);
            texture.Apply();
            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            return path;
        }

        List<byte[]> Decode(string videoFile, int width, int height, string decoder)
        {
            List<byte[]> frames = new List<byte[]>();
            string Arguments(string outputPath)
            {
                return FfmpegArguments.Decode(videoFile, "30", width, height, decoder, outputPath, FfmpegArguments.HostRules);
            }

            using (FfmpegProcess ffmpeg = FfmpegProcess.StartDecoding(ffmpegPath, Arguments))
            {
                while (true)
                {
                    byte[] frame = new byte[width * height * 4];
                    int read = ffmpeg.ReadFrame(frame, () => false);
                    if (read < frame.Length)
                        break;

                    frames.Add(frame);
                }

                ffmpeg.CheckExitCode();
            }

            return frames;
        }

        internal static void AssertMeanColor(byte[] rgba, Color32 expected, int tolerance, string what)
        {
            long red = 0;
            long green = 0;
            long blue = 0;
            int count = rgba.Length / 4;

            for (int i = 0; i < count; i++)
            {
                red += rgba[i * 4];
                green += rgba[i * 4 + 1];
                blue += rgba[i * 4 + 2];
            }

            Color32 mean = new Color32((byte)(red / count), (byte)(green / count), (byte)(blue / count), 255);
            bool isClose = Math.Abs(mean.r - expected.r) <= tolerance && Math.Abs(mean.g - expected.g) <= tolerance && Math.Abs(mean.b - expected.b) <= tolerance;
            Assert.That(isClose, $"{what}: mean {mean} isn't within {tolerance} of {expected}");
        }
    }
}
