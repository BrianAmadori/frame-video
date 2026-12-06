using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBakerTests
    {
        static readonly Color32 Black = new Color32(0, 0, 0, 255);
        static readonly Color32 White = new Color32(255, 255, 255, 255);
        static readonly Color32 Transparent = new Color32(0, 0, 0, 0);
        static readonly Color32 Red = new Color32(255, 0, 0, 255);

        string folder;
        FrameVideo video;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            video = ScriptableObject.CreateInstance<FrameVideo>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(video);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void BakeFrames_OpaqueFrame_KeepsOnlyTheContentBlockAndRebuildsItInPlace()
        {
            // A 16x8 black frame (4x2 blocks) with white only in block 1 (x 4..7, bottom row) bakes to BC1 with that one block stored.
            byte[] frame = Frame(16, 8, Black, 4, 0, 4, White);
            string streamPath = Path.Combine(folder, "Opaque.fvstream");

            FrameVideoBakeResult result = TestFrameVideos.Bake(video, new[] { frame }, 16, 8, false, streamPath);

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(TextureFormat.DXT1, video.textureFormat);

            Color32[] pixels = ReadBackFirstFrame(streamPath, out FrameVideoStreamHeader header, out bool[] storedBlocks);

            CollectionAssert.AreEqual(new[] { false, true, false, false, false, false, false, false }, storedBlocks);
            AssertWhiteSquareOnBlack(pixels, header.width, 16, 8, 4, 0, 4);
        }

        [Test]
        public void BakeFrames_FrameWithAlpha_BakesToBc7AndKeepsTheRestTransparent()
        {
            // An 8x8 transparent frame with one opaque red block at the top right bakes to BC7 with only that block stored.
            byte[] frame = Frame(8, 8, Transparent, 4, 4, 4, Red);
            string streamPath = Path.Combine(folder, "Alpha.fvstream");

            FrameVideoBakeResult result = TestFrameVideos.Bake(video, new[] { frame }, 8, 8, true, streamPath);

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(TextureFormat.BC7, video.textureFormat);

            Color32[] pixels = ReadBackFirstFrame(streamPath, out FrameVideoStreamHeader _, out bool[] storedBlocks);

            CollectionAssert.AreEqual(new[] { false, false, false, true }, storedBlocks);

            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    bool isInContentBlock = x >= 4 && y >= 4;
                    Color32 pixel = pixels[y * 8 + x];

                    if (isInContentBlock)
                        Assert.That(pixel.a >= 250, $"pixel ({x},{y}) has alpha {pixel.a}, not opaque");
                    else
                        Assert.AreEqual(0, pixel.a, $"pixel ({x},{y}) has alpha {pixel.a}, not transparent");
                }
            }
        }

        [Test]
        public void BakeFrames_UnalignedFrame_PadsToWholeBlocksAndKeepsThePictureInPlace()
        {
            // A 6x6 black frame with a white 2x2 square at its top-right corner pads to 8x8, crops with UV 6/8 x 6/8,
            // and reads back with the square where it was. The repeated edges fill block 3 with white, so only block 3 is stored.
            byte[] frame = Frame(6, 6, Black, 4, 4, 2, White);
            string streamPath = Path.Combine(folder, "Padded.fvstream");

            FrameVideoBakeResult result = TestFrameVideos.Bake(video, new[] { frame }, 6, 6, false, streamPath);

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);

            Color32[] pixels = ReadBackFirstFrame(streamPath, out FrameVideoStreamHeader header, out bool[] storedBlocks);

            Assert.AreEqual(8, header.width);
            Assert.AreEqual(8, header.height);
            Assert.AreEqual(0.75f, FrameVideoPadding.ContentUvSize(header.contentWidth, header.width));
            Assert.AreEqual(0.75f, FrameVideoPadding.ContentUvSize(header.contentHeight, header.height));
            CollectionAssert.AreEqual(new[] { false, false, false, true }, storedBlocks);
            AssertWhiteSquareOnBlack(pixels, header.width, 6, 6, 4, 4, 2);
        }

        [Test]
        public void BakeVideoFile_TestPattern_BakesEveryFrameAtTheVideosOwnRateAndSize()
        {
            // A 2-second 32x16 test pattern at 10 fps, with frame rate 0, bakes to 20 opaque BC1 frames of 32x16 at 10 fps.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=10 -t 2", "pattern.mkv");
            video.frameRate = 0;

            FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, Path.Combine(folder, "Pattern.fvstream"));

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(20, video.frameCount);
            Assert.AreEqual(32, video.width);
            Assert.AreEqual(16, video.height);
            Assert.AreEqual(10f, video.framesPerSecond);
            Assert.AreEqual(TextureFormat.DXT1, video.textureFormat);
        }

        [Test]
        public void BakeVideoFile_RequestedFrameRate_BakesAtThatRateInsteadOfTheVideos()
        {
            // A 2-second test pattern at 25 fps, baked at frame rate 10, gives 2 x 10 = 20 frames at 10 fps, not 50.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=25 -t 2", "pattern25.mkv");
            video.frameRate = 10;

            FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, Path.Combine(folder, "Pattern25.fvstream"));

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(20, video.frameCount);
            Assert.AreEqual(10f, video.framesPerSecond);
        }

        [Test]
        public void BakeVideoFile_WhiteTopRightQuarter_ReadsBackWithTheTopRowsOnTop()
        {
            // A 32x16 black video with white at x 16..31 in its top 8 rows, as ffmpeg draws it from the top down.
            // Unity's rows run bottom-up, so the rebuilt frame is black on the left, and on the right white above y 8 and black below.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i color=c=black:s=32x16:r=10:d=1,drawbox=x=16:y=0:w=16:h=8:color=white:t=fill", "quarter.mkv");
            string streamPath = Path.Combine(folder, "Quarter.fvstream");
            video.frameRate = 0;

            FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, streamPath);

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(10, video.frameCount);

            Color32[] pixels = ReadBackFirstFrame(streamPath, out FrameVideoStreamHeader header, out bool[] storedBlocks);

            Assert.AreEqual(32, header.width);
            Assert.AreEqual(16, header.height);

            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 32; x++)
                {
                    bool isWhite = x >= 16 && y >= 8;
                    Color32 pixel = pixels[y * 32 + x];

                    if (isWhite)
                        Assert.That(pixel.r >= 250 && pixel.g >= 250 && pixel.b >= 250, $"pixel ({x},{y}) is {pixel}, not white");
                    else
                        Assert.That(pixel.r <= 5 && pixel.g <= 5 && pixel.b <= 5, $"pixel ({x},{y}) is {pixel}, not black");
                }
            }
        }

        [Test]
        public void BakeFrames_PackedBlocks_CompressAsTheyWouldInTheirWholeFrame()
        {
            // An 8x8 frame stores blocks 0 and 3, each a different gradient. Packed into a chunk and compressed there,
            // they come out byte for byte as Unity compresses them in the whole frame.
            byte[] frame = new byte[8 * 8 * 4];
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    bool isStored = (x < 4 && y < 4) || (x >= 4 && y >= 4);
                    int pixel = (y * 8 + x) * 4;
                    frame[pixel + 3] = 255;

                    if (isStored)
                    {
                        frame[pixel] = (byte)(40 + x * 25);
                        frame[pixel + 1] = (byte)(200 - y * 20);
                        frame[pixel + 2] = (byte)(90 + x * y * 3);
                    }
                }
            }

            string streamPath = Path.Combine(folder, "Packed.fvstream");
            Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, new[] { frame }, 8, 8, false, streamPath));

            Texture2D whole = new Texture2D(8, 8, TextureFormat.RGBA32, false, false);
            whole.LoadRawTextureData(frame);
            EditorUtility.CompressTexture(whole, TextureFormat.DXT1, TextureCompressionQuality.Normal);
            byte[] wholeBlocks = whole.GetRawTextureData();
            Object.DestroyImmediate(whole);

            byte[] baked = ReadExpandedFrame(streamPath, 0, out FrameVideoStreamHeader header, out bool[] storedBlocks);

            CollectionAssert.AreEqual(new[] { true, false, false, true }, storedBlocks);
            CollectionAssert.AreEqual(Slice(wholeBlocks, 0, 8), Slice(baked, 0, 8), "block 0");
            CollectionAssert.AreEqual(Slice(wholeBlocks, 24, 8), Slice(baked, 24, 8), "block 3");
            CollectionAssert.AreEqual(FrameVideoBlockMap.EmptyBlock(false), header.emptyBlock);
        }

        [Test]
        public void BakeVideoFile_DecodingInTheBackground_WritesTheSameStreamAsDecodingInline()
        {
            // The 2-second 32x16 test pattern at 10 fps bakes to the same 20 frames, byte for byte, either way.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=10 -t 2", "pipelined.mkv");
            string backgroundStream = Path.Combine(folder, "Background.fvstream");
            string inlineStream = Path.Combine(folder, "Inline.fvstream");
            video.frameRate = 0;

            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, backgroundStream, null, true));
            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, inlineStream, null, false));

            CollectionAssert.AreEqual(File.ReadAllBytes(inlineStream), File.ReadAllBytes(backgroundStream));
        }

        [Test]
        public void BakeVideoFile_Bc7encAndUnitysCompressor_GiveTheSameFramesWithinRounding()
        {
            // The two encoders pick different block colors, so frames match in count, size and stored blocks, and their pixels within 4.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string bc7encPath = FrameVideoBc7enc.TryFind();
            if (bc7encPath == null)
                Assert.Ignore("bc7enc_rdo wasn't found. Install it from Preferences > Frame Video to run this test.");

            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=10 -t 1", "agree.mkv");
            string unityStream = Path.Combine(folder, "Unity.fvstream");
            string bc7encStream = Path.Combine(folder, "Bc7enc.fvstream");
            video.frameRate = 0;

            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, unityStream));
            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, bc7encStream, bc7encPath));

            for (int frame = 0; frame < 10; frame++)
            {
                Color32[] unityPixels = DecodeFrame(unityStream, frame, out bool[] unityBlocks);
                Color32[] bc7encPixels = DecodeFrame(bc7encStream, frame, out bool[] bc7encBlocks);

                CollectionAssert.AreEqual(unityBlocks, bc7encBlocks, $"frame {frame}'s stored blocks");
                for (int i = 0; i < unityPixels.Length; i++)
                {
                    int difference = Mathf.Max(Mathf.Abs(unityPixels[i].r - bc7encPixels[i].r), Mathf.Abs(unityPixels[i].g - bc7encPixels[i].g), Mathf.Abs(unityPixels[i].b - bc7encPixels[i].b));
                    Assert.That(difference <= 4, $"frame {frame}, pixel {i}: {unityPixels[i]} against {bc7encPixels[i]}");
                }
            }
        }

        [Test]
        public void BakeVideoFile_TwiceWithBc7enc_GivesTheSameBytes()
        {
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string bc7encPath = FrameVideoBc7enc.TryFind();
            if (bc7encPath == null)
                Assert.Ignore("bc7enc_rdo wasn't found. Install it from Preferences > Frame Video to run this test.");

            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=10 -t 1", "twice.mkv");
            string first = Path.Combine(folder, "First.fvstream");
            string second = Path.Combine(folder, "Second.fvstream");
            video.frameRate = 0;

            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, first, bc7encPath));
            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, second, bc7encPath));

            CollectionAssert.AreEqual(File.ReadAllBytes(first), File.ReadAllBytes(second));
        }

        [Test]
        public void BakeVideoFile_Bc7encThatDoesntStart_BakesWithUnitysCompressorInstead()
        {
            // A text file in bc7enc_rdo's place can't start, so the bake starts again with Unity's compressor and writes what it alone writes.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=10 -t 1", "fallback.mkv");
            string brokenBc7enc = Path.Combine(folder, "bc7enc.exe");
            File.WriteAllText(brokenBc7enc, "not a program");
            string unityStream = Path.Combine(folder, "Unity.fvstream");
            string fallbackStream = Path.Combine(folder, "Fallback.fvstream");
            video.frameRate = 0;
            string failedPath = FrameVideoBc7enc.FailedPath;

            try
            {
                Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, unityStream));

                LogAssert.Expect(LogType.Warning, new Regex("bc7enc_rdo failed, so the bake starts again with Unity's compressor"));
                Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, fallbackStream, brokenBc7enc));

                CollectionAssert.AreEqual(File.ReadAllBytes(unityStream), File.ReadAllBytes(fallbackStream));
                Assert.AreEqual(brokenBc7enc, FrameVideoBc7enc.FailedPath);
            }
            finally
            {
                FrameVideoBc7enc.FailedPath = failedPath;
            }
        }

        static byte[] Slice(byte[] bytes, int start, int length)
        {
            byte[] slice = new byte[length];
            System.Buffer.BlockCopy(bytes, start, slice, 0, length);
            return slice;
        }

        static byte[] ReadExpandedFrame(string streamPath, int frame, out FrameVideoStreamHeader header, out bool[] storedBlocks)
        {
            using (FileStream stream = File.OpenRead(streamPath))
            {
                header = FrameVideoStreamFormat.ReadHeader(stream);
                byte[] frameData = new byte[header.largestFrameSize];
                int size = FrameVideoStreamFormat.ReadFrame(stream, header, frame, frameData);

                storedBlocks = new bool[header.blockCount];
                FrameVideoBlockMap.Read(frameData, size, header.blockCount, storedBlocks);

                byte[] expanded = new byte[header.expandedFrameSize];
                FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);
                return expanded;
            }
        }

        static Color32[] DecodeFrame(string streamPath, int frame, out bool[] storedBlocks)
        {
            byte[] expanded = ReadExpandedFrame(streamPath, frame, out FrameVideoStreamHeader header, out storedBlocks);
            Texture2D texture = new Texture2D(header.width, header.height, (TextureFormat)header.textureFormat, false, false);
            texture.LoadRawTextureData(expanded);
            Color32[] pixels = texture.GetPixels32();
            Object.DestroyImmediate(texture);
            return pixels;
        }

        static string FindFfmpegOrIgnore(out string ffprobePath)
        {
            if (!FrameVideoFfmpeg.TryFind(out string ffmpegPath, out ffprobePath, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video to run the video bake tests.");

            return ffmpegPath;
        }

        string MakeVideo(string ffmpegPath, string inputArguments, string fileName)
        {
            // FFV1 is lossless and built into ffmpeg, so the hard edges come back exact and no codec library is needed.
            string videoPath = Path.Combine(folder, fileName);
            ProcessStartInfo startInfo = new ProcessStartInfo(ffmpegPath, $"-y -v error -nostdin {inputArguments} -c:v ffv1 \"{videoPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };

            using (Process process = Process.Start(startInfo))
            {
                string errors = process.StandardError.ReadToEnd();
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode, $"ffmpeg couldn't make the test video: {errors}");
            }

            return videoPath;
        }

        static byte[] Frame(int width, int height, Color32 fill, int squareX, int squareY, int squareSize, Color32 squareColor)
        {
            return TestFrameVideos.ToBytes(Pixels(width, height, fill, squareX, squareY, squareSize, squareColor));
        }

        static Color32[] Pixels(int width, int height, Color32 fill, int squareX, int squareY, int squareSize, Color32 squareColor)
        {
            Color32[] pixels = new Color32[width * height];

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool isInSquare = x >= squareX && x < squareX + squareSize && y >= squareY && y < squareY + squareSize;

                    if (isInSquare)
                        pixels[y * width + x] = squareColor;
                    else
                        pixels[y * width + x] = fill;
                }
            }

            return pixels;
        }

        static void AssertWhiteSquareOnBlack(Color32[] pixels, int rowLength, int width, int height, int squareX, int squareY, int squareSize)
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool isInSquare = x >= squareX && x < squareX + squareSize && y >= squareY && y < squareY + squareSize;
                    Color32 pixel = pixels[y * rowLength + x];

                    if (isInSquare)
                        Assert.That(pixel.r >= 250 && pixel.g >= 250 && pixel.b >= 250, $"pixel ({x},{y}) is {pixel}, not white");
                    else
                        Assert.That(pixel.r <= 5 && pixel.g <= 5 && pixel.b <= 5, $"pixel ({x},{y}) is {pixel}, not black");
                }
            }
        }

        static Color32[] ReadBackFirstFrame(string streamPath, out FrameVideoStreamHeader header, out bool[] storedBlocks)
        {
            byte[] expanded;

            using (FileStream stream = File.OpenRead(streamPath))
            {
                header = FrameVideoStreamFormat.ReadHeader(stream);
                byte[] frameData = new byte[header.largestFrameSize];
                int size = FrameVideoStreamFormat.ReadFrame(stream, header, 0, frameData);

                storedBlocks = new bool[header.blockCount];
                FrameVideoBlockMap.Read(frameData, size, header.blockCount, storedBlocks);

                expanded = new byte[header.expandedFrameSize];
                FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);
            }

            Texture2D uploaded = new Texture2D(header.width, header.height, (TextureFormat)header.textureFormat, false, false);
            uploaded.LoadRawTextureData(expanded);
            uploaded.Apply(false);

            RenderTexture target = new RenderTexture(header.width, header.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Texture2D readBack = new Texture2D(header.width, header.height, TextureFormat.RGBA32, false, false);
            RenderTexture previousActive = RenderTexture.active;

            Graphics.Blit(uploaded, target);
            RenderTexture.active = target;
            readBack.ReadPixels(new Rect(0, 0, header.width, header.height), 0, 0);
            readBack.Apply();
            RenderTexture.active = previousActive;

            Color32[] pixels = readBack.GetPixels32();

            Object.DestroyImmediate(uploaded);
            Object.DestroyImmediate(readBack);
            target.Release();
            Object.DestroyImmediate(target);
            return pixels;
        }
    }
}
