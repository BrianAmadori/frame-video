using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Image folders of EXR, TGA and TIFF. The tests write their images at run time: EXR from raw planar floats through ffmpeg, which fixes
    /// whether the file has an alpha channel and its float size, TGA with Unity's encoder, and TIFF through ffmpeg from a PNG.
    /// Expected EXR colors come from the sRGB curve: linear 0.5 is 0.735357 of 255, so 188, and linear 0.25 is 0.537099, so 137.
    /// </summary>
    public class FrameVideoImageFormatTests
    {
        const string AssetFolder = "Assets/FrameVideoImageFormatTests";

        string folder;
        string ffmpegPath;
        string ffprobePath;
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

            FrameVideoFfmpeg.hasFilterForTests = null;
            FrameVideoBaker.CancelsForTests = () => false;
            FrameVideoImports.isBakingPaused = wasBakingPaused;
            AssetDatabase.DeleteAsset(AssetFolder);

            if (folder != null && Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [TestCase(0.5f, 0f, 188, TestName = "Linear 0.5 at exposure 0 is sRGB 188")]
        [TestCase(0.5f, -1f, 137, TestName = "Linear 0.5 at exposure -1 is 0.25, so 137")]
        [TestCase(1f, -1f, 188, TestName = "Linear 1 at exposure -1 is 0.5, so 188")]
        [TestCase(2f, -1f, 255, TestName = "Linear 2 at exposure -1 is 1, so 255")]
        [TestCase(4f, -1f, 255, TestName = "Linear 4 at exposure -1 is 2, which clips to 255")]
        [TestCase(0.25f, 1f, 188, TestName = "Linear 0.25 at exposure +1 is 0.5, so 188")]
        [TestCase(4f, -3f, 188, TestName = "Linear 4 at exposure -3 is 0.5, so 188")]
        [TestCase(4f, -5f, 99, TestName = "Linear 4 at exposure -5, past one ffmpeg filter's 3 stops, is 0.125, so 99")]
        [TestCase(0.25f, 5f, 255, TestName = "Linear 0.25 at exposure +5 is 8, which clips to 255")]
        public void Encode_OpaqueFloatExr_ExposesThenTurnsLinearLightIntoSrgb(float linear, float exposure, int expected)
        {
            List<string> images = WriteExrs(folder, "e", 3, 16, 8, (x, y) => Rgba(linear, 1), false, false);
            string videoFile = Path.Combine(folder, "Fire.mp4");

            Assert.AreEqual(false, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, images));
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, false, exposure, videoFile));

            List<byte[]> frames = Decode(videoFile, 16, 8, null);
            Assert.AreEqual(3, frames.Count);
            for (int i = 0; i < frames.Count; i++)
                FrameVideoImageEncoderTests.AssertMeanColor(frames[i], Gray(expected), 3, $"frame {i}");
        }

        [TestCase(false, -2f, 255, TestName = "Half 4 without alpha at exposure -2 keeps its light: 255")]
        [TestCase(false, -3f, 188, TestName = "Half 4 without alpha at exposure -3 keeps its light: 188")]
        [TestCase(true, -2f, 255, TestName = "Half 4 with an alpha channel at exposure -2 keeps its light: 255")]
        [TestCase(true, -3f, 188, TestName = "Half 4 with an alpha channel at exposure -3 keeps its light: 188")]
        [TestCase(false, -5f, 99, TestName = "Half 4 at exposure -5 keeps its light through two exposure filters: 99")]
        public void Encode_HalfExrAbove1_KeepsTheLightUntilTheExposure(bool hasAlphaChannel, float exposure, int expected)
        {
            // A scaler that clips to 1 before the exposure would give 4 -> 1 -> 0.25, 0.125 or 0.03125: 137, 99 or 50.
            List<string> images = WriteExrs(folder, "h", 2, 16, 8, (x, y) => Rgba(4, 1), hasAlphaChannel, true);
            string videoFile = Path.Combine(folder, "Half.mp4");

            Assert.AreEqual(false, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, images), "alpha 1 everywhere is opaque");
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, false, exposure, videoFile));

            foreach (byte[] frame in Decode(videoFile, 16, 8, null))
                FrameVideoImageEncoderTests.AssertMeanColor(frame, Gray(expected), 3, "half EXR frame");
        }

        [Test]
        public void Encode_ExrWithFfmpegLackingZscale_FailsAndSaysWhatToInstall_ButTgaStillEncodes()
        {
            FrameVideoFfmpeg.hasFilterForTests = (path, filter) => filter != "zscale";

            List<string> exrs = WriteExrs(folder, "e", 2, 16, 8, (x, y) => Rgba(0.5f, 1), false, false);
            LogAssert.Expect(LogType.Error, new Regex("no zscale filter, which EXR images need"));
            Assert.IsFalse(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, exrs, 30, 12, false, 0, Path.Combine(folder, "Exr.mp4")));

            string tgaFolder = Path.Combine(folder, "tga");
            Directory.CreateDirectory(tgaFolder);
            List<string> tgas = WriteTgas(tgaFolder, "t", 2, 16, 8, (x, y) => Gray(128));
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, tgas, 30, 12, false, 0, Path.Combine(folder, "Tga.mp4")));
        }

        [Test]
        public void FindAlpha_ExrWithOnePixelAtHalfAlpha_IsTrue_AndTheWebmKeepsIt()
        {
            List<string> images = WriteExrs(folder, "a", 2, 16, 8, (x, y) => x == 3 && y == 2 ? Rgba(0.25f, 0.5f) : Rgba(0.5f, 1), true, false);

            Assert.AreEqual(true, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, images));

            string videoFile = Path.Combine(folder, "Smoke.webm");
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, true, 0, videoFile));
            FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoFile, FfmpegArguments.HostRules)));
            Assert.IsTrue(probe.hasAlpha);
        }

        [Test]
        public void FindAlpha_ExrWithoutAnAlphaChannel_IsFalseWithoutDecodingIt()
        {
            List<string> images = WriteExrs(folder, "o", 3, 16, 8, (x, y) => Rgba(0.5f, 1), false, false);
            int decodes = FrameVideoImageEncoder.alphaDecodeCount;

            Assert.AreEqual(false, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, images));
            Assert.AreEqual(decodes, FrameVideoImageEncoder.alphaDecodeCount);
        }

        [Test]
        public void Encode_PremultipliedExr_UnpremultipliesSoTheEdgeKeepsItsColor()
        {
            // The left half stores color 0.25 at alpha 0.5, which is straight color 0.5: 188, at alpha 128. The right half is opaque 0.5.
            List<string> images = WriteExrs(folder, "p", 2, 16, 8, (x, y) => x < 8 ? Rgba(0.25f, 0.5f) : Rgba(0.5f, 1), true, false);
            string videoFile = Path.Combine(folder, "Edge.webm");

            Assert.AreEqual(true, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, images));
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, true, 0, videoFile));

            FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoFile, FfmpegArguments.HostRules)));
            byte[] frame = Decode(videoFile, 16, 8, probe.decoder)[0];

            // Columns 1 to 5 stay clear of the chroma that 4:2:0 shares with the opaque half.
            for (int y = 0; y < 8; y++)
            {
                for (int x = 1; x < 6; x++)
                {
                    int pixel = (y * 16 + x) * 4;
                    Assert.That(Math.Abs(frame[pixel] - 188) <= 3 && Math.Abs(frame[pixel + 1] - 188) <= 3 && Math.Abs(frame[pixel + 2] - 188) <= 3,
                                $"pixel ({x},{y}) is {frame[pixel]},{frame[pixel + 1]},{frame[pixel + 2]}, not 188");
                    Assert.That(Math.Abs(frame[pixel + 3] - 128) <= 3, $"pixel ({x},{y}) has alpha {frame[pixel + 3]}, not 128");
                }
            }
        }

        [Test]
        public void Encode_TgaFolder_GivesTheSameFramesAsThePngs([Values(false, true)] bool hasAlpha)
        {
            Func<int, int, Color32> pictureAt = Picture(hasAlpha);
            List<string> pngs = WritePngs(Path.Combine(folder, "png"), 3, pictureAt);
            List<string> tgas = WriteTgas(Directory.CreateDirectory(Path.Combine(folder, "tga")).FullName, "t", 3, 32, 16, pictureAt);

            AssertSameFrames(pngs, tgas, hasAlpha);
        }

        [Test]
        public void Encode_TiffFolder_GivesTheSameFramesAsThePngs([Values(false, true)] bool hasAlpha)
        {
            List<string> pngs = WritePngs(Path.Combine(folder, "png"), 3, Picture(hasAlpha));
            string tiffFolder = Directory.CreateDirectory(Path.Combine(folder, "tif")).FullName;
            List<string> tiffs = new List<string>();

            for (int i = 0; i < pngs.Count; i++)
            {
                string tiff = Path.Combine(tiffFolder, $"t{i}.tif");
                FfmpegProcess.Run(ffmpegPath, $"-v error -nostdin -y -i {Quote(pngs[i])} -c:v tiff -f image2 -update 1 {Quote(tiff)}");
                tiffs.Add(tiff);
            }

            AssertSameFrames(pngs, tiffs, hasAlpha);
        }

        [Test]
        public void FindAlpha_SingleChannelFloatTiff_SaysToExportAnotherFormat()
        {
            string tiff = Path.Combine(folder, "f0.tif");
            File.WriteAllBytes(tiff, FloatTiff(4, 4, 0.5f));

            InvalidDataException exception = Assert.Throws<InvalidDataException>(() => FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, new[] { tiff }));
            StringAssert.Contains("isn't an image ffmpeg can read", exception.Message);
        }

        [Test]
        public void Encode_OddSizedExr_ReadsItsSizeThroughFfprobeAndPadsIt()
        {
            List<string> images = WriteExrs(folder, "o", 2, 17, 9, (x, y) => Rgba(0.5f, 1), false, false);

            FrameVideoImageEncoder.ReadImageSize(ffprobePath, images[0], out int width, out int height);
            Assert.AreEqual(17, width);
            Assert.AreEqual(9, height);

            string videoFile = Path.Combine(folder, "Odd.mp4");
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, images, 30, 12, false, 0, videoFile));
            FfmpegProbe probe = FfmpegProbe.Parse(FfmpegProcess.Run(ffprobePath, FfmpegArguments.Probe(videoFile, FfmpegArguments.HostRules)));
            Assert.AreEqual(18, probe.width);
            Assert.AreEqual(10, probe.height);
            FrameVideoImageEncoderTests.AssertMeanColor(Decode(videoFile, 18, 10, null)[0], Gray(188), 3, "padded frame");
        }

        [Test]
        public void Encode_FolderMixingTifAndTiff_Encodes_ButExrWithPngFails()
        {
            List<string> pngs = WritePngs(Path.Combine(folder, "png"), 2, (x, y) => Gray(100));
            string tiffFolder = Directory.CreateDirectory(Path.Combine(folder, "tif")).FullName;
            string[] names = { "m0.tif", "m1.tiff" };
            List<string> tiffs = new List<string>();

            for (int i = 0; i < names.Length; i++)
            {
                string tiff = Path.Combine(tiffFolder, names[i]);
                FfmpegProcess.Run(ffmpegPath, $"-v error -nostdin -y -i {Quote(pngs[i])} -c:v tiff -f image2 -update 1 {Quote(tiff)}");
                tiffs.Add(tiff);
            }

            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, tiffs, 30, 12, false, 0, Path.Combine(folder, "Tiff.mp4")));

            List<string> mixed = WriteExrs(folder, "x", 1, 32, 16, (x, y) => Rgba(0.5f, 1), false, false);
            mixed.Add(pngs[0]);
            LogAssert.Expect(LogType.Error, new Regex("The folder mixes image types"));
            Assert.IsFalse(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, mixed, 30, 12, false, 0, Path.Combine(folder, "Mixed.mp4")));
        }

        [Test]
        public void EncodeAndBake_ExrFolder_KeepsTheExposureInTheSettingsAndAcrossASecondEncode()
        {
            string imageFolder = AssetFolder + "/Fire";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteExrs(FrameVideoSources.PhysicalPath(imageFolder), "fire_", 3, 64, 48, (x, y) => Rgba(2, 1), false, false);
            AssetDatabase.Refresh();

            Assert.IsTrue(FrameVideoSources.IsImageFolder(imageFolder));
            Assert.AreEqual(ImageColor.Linear, FrameVideoSources.ImageColorOf(FrameVideoSources.ListImages(imageFolder)));

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, -2, null);
            Assert.IsNotNull(video);
            Assert.IsTrue(video.isBaked);
            Assert.AreEqual(TextureFormat.DXT1, video.textureFormat);
            string videoPath = AssetDatabase.GetAssetPath(video);
            Assert.AreEqual(-2f, video.encodeExposure);
            Assert.AreEqual(-2f, ((FrameVideoImporter)AssetImporter.GetAtPath(videoPath)).encodeExposure);

            FrameVideo encodedAgain = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, -1, video);

            Assert.AreEqual(videoPath, AssetDatabase.GetAssetPath(encodedAgain));
            Assert.AreEqual(-1f, encodedAgain.encodeExposure);
            Assert.AreEqual(-1f, ((FrameVideoImporter)AssetImporter.GetAtPath(videoPath)).encodeExposure);
        }

        [Test]
        public void EncodeAndBake_AgainButTheBakeIsCanceled_PutsBackTheEarlierExposure()
        {
            string imageFolder = AssetFolder + "/Fire";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteExrs(FrameVideoSources.PhysicalPath(imageFolder), "fire_", 3, 64, 48, (x, y) => Rgba(2, 1), false, false);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, -2, null);
            string videoPath = AssetDatabase.GetAssetPath(video);

            FrameVideoBaker.CancelsForTests = () => true;
            FrameVideo encodedAgain = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 24, 11, -1, video);

            Assert.AreEqual(videoPath, AssetDatabase.GetAssetPath(encodedAgain));
            Assert.AreEqual(-2f, encodedAgain.encodeExposure);
            Assert.AreEqual(12, encodedAgain.encodeQuality);
            Assert.AreEqual(30f, encodedAgain.encodeFrameRate);
        }

        [Test]
        public void ListsFilter_MatchesTheWholeNameInTheNameColumn()
        {
            // Trimmed from ffmpeg -filters: a legend, then flags, name, inputs and outputs, and a description.
            const string List = "Filters:\n  T.. = Timeline support\n  V = Video input/output\n"
                                + " TS exposure          V->V       Adjust exposure of the video stream.\n"
                                + " .. scale             V->V       Scale the input video size and/or convert the image format.\r\n";

            Assert.IsTrue(FrameVideoFfmpeg.ListsFilter(List, "exposure"));
            Assert.IsTrue(FrameVideoFfmpeg.ListsFilter(List, "scale"));
            Assert.IsFalse(FrameVideoFfmpeg.ListsFilter(List, "zscale"), "scale isn't zscale");
            Assert.IsFalse(FrameVideoFfmpeg.ListsFilter(List, "V->V"));
            Assert.IsFalse(FrameVideoFfmpeg.ListsFilter(List, "="));
        }

        [Test]
        public void HasFilter_TheFfmpegInUse_HasEveryFilterTheExrChainUses()
        {
            foreach (string filter in new[] { "zscale", "exposure", "lut1d", "unpremultiply" })
                Assert.IsTrue(FrameVideoFfmpeg.HasFilter(ffmpegPath, filter), $"{ffmpegPath} has no {filter} filter");
        }

        [Test]
        public void Review_ExrFolder_ShowsTheImagesAtTheDraftExposure_AndEncodesAgainAtIt()
        {
            // Linear 0.5 shows as 188 at exposure 0. At -1 it is 0.25, which shows as 137, on the images side at once,
            // and in the frame video once it is encoded again at -1.
            string imageFolder = AssetFolder + "/Fire";
            Directory.CreateDirectory(FrameVideoSources.PhysicalPath(imageFolder));
            WriteExrs(FrameVideoSources.PhysicalPath(imageFolder), "fire_", 3, 64, 48, (x, y) => Rgba(0.5f, 1), false, false);
            AssetDatabase.Refresh();

            FrameVideo video = FrameVideoImageEncoder.EncodeAndBake(imageFolder, 30, 12, 0, null);
            FrameVideoEncodeReviewWindow review = FrameVideoEncodeReviewWindow.Open(video);
            Assert.AreEqual(0f, review.exposureDraft);
            AssertAllPixels(review.ImageAt(0), Gray(188), 1, "image at exposure 0");

            review.exposureDraft = -1;
            AssertAllPixels(review.ImageAt(0), Gray(137), 1, "image at the draft exposure -1");
            FrameVideoImageEncoderTests.AssertMeanColor(TestFrameVideos.ToBytes(review.VideoFrameAt(0).GetPixels32()), Gray(188), 6, "frame video before the new encode");

            review.EncodeAgainAtDraftExposure();

            Assert.AreEqual(-1f, review.reviewedVideo.encodeExposure);
            Assert.AreEqual(-1f, review.exposureDraft);
            AssertAllPixels(review.ImageAt(0), Gray(137), 1, "image after the new encode");
            FrameVideoImageEncoderTests.AssertMeanColor(TestFrameVideos.ToBytes(review.VideoFrameAt(0).GetPixels32()), Gray(137), 6, "frame video after the new encode");
        }

        [Test]
        public void Review_TgaFolder_ShowsTheSamePixelsAsThePngs()
        {
            Func<int, int, Color32> pictureAt = Picture(true);
            string pngFolder = AssetFolder + "/Png";
            string tgaFolder = AssetFolder + "/Tga";
            WritePngs(FrameVideoSources.PhysicalPath(pngFolder), 2, pictureAt);
            WriteTgas(Directory.CreateDirectory(FrameVideoSources.PhysicalPath(tgaFolder)).FullName, "t", 2, 32, 16, pictureAt);
            AssetDatabase.Refresh();

            FrameVideo pngVideo = FrameVideoImageEncoder.EncodeAndBake(pngFolder, 30, 12, 0, null);
            FrameVideo tgaVideo = FrameVideoImageEncoder.EncodeAndBake(tgaFolder, 30, 12, 0, null);

            Color32[] pngPixels = FrameVideoEncodeReviewWindow.Open(pngVideo).ImageAt(1).GetPixels32();
            Color32[] tgaPixels = FrameVideoEncodeReviewWindow.Open(tgaVideo).ImageAt(1).GetPixels32();

            CollectionAssert.AreEqual(TestFrameVideos.ToBytes(pngPixels), TestFrameVideos.ToBytes(tgaPixels));
        }

        [Test]
        public void ImageColorOf_ExrIsLinear_AndEveryOtherImageTypeIsSrgb()
        {
            Assert.AreEqual(ImageColor.Linear, FrameVideoSources.ImageColorOf(new[] { "C:/Fire/f0.exr" }));
            Assert.AreEqual(ImageColor.Linear, FrameVideoSources.ImageColorOf(new[] { "C:/Fire/F0.EXR" }));

            foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".tga", ".tif", ".tiff" })
                Assert.AreEqual(ImageColor.Srgb, FrameVideoSources.ImageColorOf(new[] { "C:/Fire/f0" + extension }), extension);
        }

        [Test]
        public void IsImageFile_TakesTgaTiffAndExr()
        {
            foreach (string name in new[] { "a.tga", "a.TGA", "a.tif", "a.tiff", "a.exr", "a.png", "a.jpeg" })
                Assert.IsTrue(FrameVideoSources.IsImageFile(name), name);

            foreach (string name in new[] { "a.psd", "a.hdr", "a.webp", "a.exr.meta" })
                Assert.IsFalse(FrameVideoSources.IsImageFile(name), name);
        }

        static void AssertAllPixels(Texture2D texture, Color32 expected, int tolerance, string what)
        {
            Assert.IsNotNull(texture, what);
            Color32[] pixels = texture.GetPixels32();

            for (int i = 0; i < pixels.Length; i++)
            {
                bool isClose = Math.Abs(pixels[i].r - expected.r) <= tolerance && Math.Abs(pixels[i].g - expected.g) <= tolerance
                               && Math.Abs(pixels[i].b - expected.b) <= tolerance && pixels[i].a == expected.a;
                Assert.That(isClose, $"{what}: pixel {i} is {pixels[i]}, not within {tolerance} of {expected}");
            }
        }

        void AssertSameFrames(List<string> pngs, List<string> others, bool hasAlpha)
        {
            Assert.AreEqual(hasAlpha, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, pngs));
            Assert.AreEqual(hasAlpha, FrameVideoImageEncoder.FindAlpha(ffmpegPath, ffprobePath, others));

            string extension = FrameVideoImageEncoder.VideoExtension(hasAlpha);
            string pngVideo = Path.Combine(folder, "Png" + extension);
            string otherVideo = Path.Combine(folder, "Other" + extension);
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, pngs, 30, 12, hasAlpha, 0, pngVideo));
            Assert.IsTrue(FrameVideoImageEncoder.Encode(ffmpegPath, ffprobePath, others, 30, 12, hasAlpha, 0, otherVideo));

            string decoder = hasAlpha ? "libvpx-vp9" : null;
            List<byte[]> pngFrames = Decode(pngVideo, 32, 16, decoder);
            List<byte[]> otherFrames = Decode(otherVideo, 32, 16, decoder);
            Assert.AreEqual(pngFrames.Count, otherFrames.Count);

            for (int i = 0; i < pngFrames.Count; i++)
            {
                for (int b = 0; b < pngFrames[i].Length; b++)
                    Assert.That(Math.Abs(pngFrames[i][b] - otherFrames[i][b]) <= 1, $"frame {i}, byte {b}: {pngFrames[i][b]} against {otherFrames[i][b]}");
            }
        }

        /// <summary>A picture whose rows and columns all differ, so a flipped or mirrored decode shows. With alpha, the alpha falls along x.</summary>
        static Func<int, int, Color32> Picture(bool hasAlpha)
        {
            return (x, y) => new Color32((byte)(x * 8), (byte)(y * 16), (byte)(128 + x * 2 - y * 4), hasAlpha ? (byte)(255 - x * 6) : (byte)255);
        }

        static List<string> WritePngs(string directory, int count, Func<int, int, Color32> colorAt)
        {
            Directory.CreateDirectory(directory);
            List<string> paths = new List<string>();

            for (int i = 0; i < count; i++)
                paths.Add(FrameVideoImageEncoderTests.WriteImage(Path.Combine(directory, $"p{i}.png"), 32, 16, colorAt));

            return paths;
        }

        static List<string> WriteTgas(string directory, string prefix, int count, int width, int height, Func<int, int, Color32> colorAt)
        {
            List<string> paths = new List<string>();
            Color32[] pixels = new Color32[width * height];

            // The same layout WriteImage gives the PNGs, so a TGA that decodes flipped shows against them.
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                    pixels[y * width + x] = colorAt(x, y);
            }

            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false);

            try
            {
                texture.SetPixels32(pixels);
                texture.Apply();

                for (int i = 0; i < count; i++)
                {
                    string path = Path.Combine(directory, $"{prefix}{i}.tga");
                    File.WriteAllBytes(path, texture.EncodeToTGA());
                    paths.Add(path);
                }
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }

            return paths;
        }

        /// <summary>
        /// Writes <paramref name="count"/> EXR images through ffmpeg from raw planar floats: gbrpf32le without an alpha channel, gbrapf32le with one,
        /// stored as half floats when <paramref name="isHalf"/>. Never converts the floats with a format filter, which would clip them to 1.
        /// </summary>
        List<string> WriteExrs(string directory, string prefix, int count, int width, int height, Func<int, int, float[]> rgbaAt, bool hasAlphaChannel, bool isHalf)
        {
            int planes = hasAlphaChannel ? 4 : 3;
            byte[] raw = new byte[width * height * planes * 4];

            // gbrp planes come in the order G, B, R, then A.
            int[] channelOfPlane = { 1, 2, 0, 3 };
            for (int plane = 0; plane < planes; plane++)
            {
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        float value = rgbaAt(x, y)[channelOfPlane[plane]];
                        Buffer.BlockCopy(BitConverter.GetBytes(value), 0, raw, ((plane * height + y) * width + x) * 4, 4);
                    }
                }
            }

            string rawPath = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".raw");
            File.WriteAllBytes(rawPath, raw);
            string pixelFormat = hasAlphaChannel ? "gbrapf32le" : "gbrpf32le";
            string floatSize = isHalf ? "half" : "float";
            List<string> paths = new List<string>();

            for (int i = 0; i < count; i++)
            {
                string path = Path.Combine(directory, $"{prefix}{i}.exr");
                FfmpegProcess.Run(ffmpegPath, $"-v error -nostdin -y -f rawvideo -pix_fmt {pixelFormat} -s {width}x{height} -i {Quote(rawPath)} -c:v exr -format {floatSize} -f image2 -update 1 {Quote(path)}");
                paths.Add(path);
            }

            File.Delete(rawPath);
            return paths;
        }

        /// <summary>The bytes of a little-endian TIFF of one 32-bit float channel, a format ffmpeg can't decode: a header, one IFD, then the pixels.</summary>
        static byte[] FloatTiff(int width, int height, float value)
        {
            ushort[,] entries =
            {
                // tag, type (3 short, 4 long), value
                { 256, 3, (ushort)width }, { 257, 3, (ushort)height }, { 258, 3, 32 }, { 259, 3, 1 }, { 262, 3, 1 },
                { 273, 4, 0 }, { 277, 3, 1 }, { 278, 3, (ushort)height }, { 279, 4, (ushort)(width * height * 4) }, { 339, 3, 3 },
            };

            int entryCount = entries.GetLength(0);
            int pixelsOffset = 8 + 2 + entryCount * 12 + 4;
            List<byte> bytes = new List<byte> { (byte)'I', (byte)'I', 42, 0 };
            bytes.AddRange(BitConverter.GetBytes(8));
            bytes.AddRange(BitConverter.GetBytes((ushort)entryCount));

            for (int i = 0; i < entryCount; i++)
            {
                ushort tag = entries[i, 0];
                ushort type = entries[i, 1];
                int entryValue = tag == 273 ? pixelsOffset : entries[i, 2];
                bytes.AddRange(BitConverter.GetBytes(tag));
                bytes.AddRange(BitConverter.GetBytes(type));
                bytes.AddRange(BitConverter.GetBytes(1));

                if (type == 3)
                {
                    bytes.AddRange(BitConverter.GetBytes((ushort)entryValue));
                    bytes.AddRange(new byte[2]);
                }
                else
                {
                    bytes.AddRange(BitConverter.GetBytes(entryValue));
                }
            }

            bytes.AddRange(BitConverter.GetBytes(0));

            for (int i = 0; i < width * height; i++)
                bytes.AddRange(BitConverter.GetBytes(value));

            return bytes.ToArray();
        }

        static float[] Rgba(float color, float alpha)
        {
            return new[] { color, color, color, alpha };
        }

        static Color32 Gray(int value)
        {
            return new Color32((byte)value, (byte)value, (byte)value, 255);
        }

        static string Quote(string path)
        {
            return FfmpegArguments.Quote(path, FfmpegArguments.HostRules);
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
    }
}
