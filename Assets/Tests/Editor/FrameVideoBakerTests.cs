using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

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
        public void BakeFrames_StreamFileLockedForAMoment_WritesItOnceFreed()
        {
            // A 1-frame bake leaves a stream that another process holds for 300 ms, without sharing delete, as an antivirus scan does.
            // A 2-frame bake to the same path waits the lock out and writes over it.
            string streamPath = Path.Combine(folder, "Locked.fvstream");
            byte[] frame = Frame(16, 8, Black, 4, 0, 4, White);
            Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, new[] { frame }, 16, 8, false, streamPath));

            FileStream holder = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            System.Threading.Thread release = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(300);
                holder.Dispose();
            });
            release.Start();

            FrameVideoBakeResult result = TestFrameVideos.Bake(video, new[] { frame, frame }, 16, 8, false, streamPath);
            release.Join();

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(2, video.frameCount);
            using (FileStream stream = File.OpenRead(streamPath))
            {
                Assert.AreEqual(2, FrameVideoStreamFormat.ReadHeader(stream).frameCount);
            }
        }

        [Test]
        public void BakeFrames_Canceled_DeletesThePartialStreamAndKeepsTheEarlierBakeResult()
        {
            // A 1-frame bake succeeds first. A cancel at the first frame of a 2-frame bake then ends it after it created its stream file,
            // which goes, and the frame video keeps the 1-frame bake result.
            byte[] frame = Frame(16, 8, Black, 4, 0, 4, White);
            Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, new[] { frame }, 16, 8, false, Path.Combine(folder, "Baked.fvstream")));
            Assert.AreEqual(1, video.frameCount);

            string streamPath = Path.Combine(folder, "Canceled.fvstream");
            FrameVideoBaker.CancelsForTests = () => true;

            FrameVideoBakeResult result;
            try
            {
                result = TestFrameVideos.Bake(video, new[] { frame, frame }, 16, 8, false, streamPath);
            }
            finally
            {
                FrameVideoBaker.CancelsForTests = () => false;
            }

            Assert.AreEqual(FrameVideoBakeResult.Canceled, result);
            Assert.IsFalse(File.Exists(streamPath), streamPath);
            Assert.AreEqual(1, video.frameCount);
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
        public void BakeVideoFile_RateAboveTheSources_StoresEachRepeatedFrameOnce()
        {
            // A 2-second test pattern at 10 fps, baked at 20 fps, shows each source frame twice: 40 frames, at most 20 of them stored.
            // Which frames pair up is ffmpeg's rounding, so only the counts are checked.
            string ffmpegPath = FindFfmpegOrIgnore(out string ffprobePath);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=32x16:rate=10 -t 2", "pattern10.mkv");
            string streamPath = Path.Combine(folder, "Pattern10.fvstream");
            video.frameRate = 20;

            FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, streamPath);

            Assert.AreEqual(FrameVideoBakeResult.Baked, result);
            Assert.AreEqual(40, video.frameCount);

            using (FileStream stream = File.OpenRead(streamPath))
            {
                long[] offsets = FrameVideoStreamFormat.ReadHeader(stream).frameOffsets;
                int held = 0;
                for (int frame = 1; frame < offsets.Length; frame++)
                {
                    if (offsets[frame] == offsets[frame - 1])
                        held++;
                }

                Assert.GreaterOrEqual(held, 20);
                Assert.LessOrEqual(new HashSet<long>(offsets).Count, 20);
            }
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
            CollectionAssert.AreEqual(FrameVideoBlockFormat.Bc1.EmptyBlock(), header.emptyBlock);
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

            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, backgroundStream, true));
            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, videoPath, inlineStream, false));

            CollectionAssert.AreEqual(File.ReadAllBytes(inlineStream), File.ReadAllBytes(backgroundStream));
        }

        // BC1: 23 frames of 512x512 store 12,288 of their 16,384 blocks each, the black band a quarter of the rows. That is 282,624 blocks,
        // past one 262,144-block chunk, so frames wait on two chunks. BC7: 7 frames of 256x128. 23 and 7 are no multiple of 4 threads.
        // Frame 5 repeats frame 4, as a held drawing does.
        [TestCase(false, 512, 512, 23, FrameVideoLosslessPass.Lz4)]
        [TestCase(true, 256, 128, 7, FrameVideoLosslessPass.Lz4)]
        [TestCase(false, 512, 512, 23, FrameVideoLosslessPass.Boludin)]
        [TestCase(true, 256, 128, 7, FrameVideoLosslessPass.Boludin)]
        public void BakeFrames_PackingOnSeveralThreads_WritesTheSameStreamAsOnOne(bool hasAlpha, int width, int height, int frameCount, FrameVideoLosslessPass losslessPass)
        {
            List<byte[]> frames = PatternFrames(width, height, frameCount, hasAlpha);
            video.losslessPass = losslessPass;

            byte[] oneThread = BakeOnThreads(frames, width, height, hasAlpha, 1, "OneThread.fvstream");
            byte[] fourThreads = BakeOnThreads(frames, width, height, hasAlpha, 4, "FourThreads.fvstream");

            CollectionAssert.AreEqual(oneThread, fourThreads);

            using (MemoryStream stream = new MemoryStream(fourThreads))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                Assert.AreEqual(frameCount, header.frameCount);

                int expectedCompression = losslessPass == FrameVideoLosslessPass.Boludin ? FrameVideoStreamFormat.CompressionBoludin : FrameVideoStreamFormat.CompressionLz4;
                Assert.AreEqual(expectedCompression, header.compression);
                Assert.AreEqual(header.frameSizes[4], header.frameSizes[5]);

                // The gradients compress, so packing shrinks at least one frame, and the comparison covers packed frames.
                bool hasPackedFrame = false;
                for (int i = 0; i < frameCount; i++)
                {
                    hasPackedFrame |= header.packedFrameSizes[i] < header.frameSizes[i];
                }

                Assert.IsTrue(hasPackedFrame, "no frame packed smaller");

                if (!hasAlpha)
                    Assert.Greater(StoredBlockCount(stream, header), 262144, "the frames fit in one chunk");
            }
        }

        // 23 BC1 frames of 512x512 run past one chunk, so frames take their blocks and pixels from two chunks. Frame 5 repeats frame 4.
        [Test]
        public unsafe void BakeFrames_CompressionStrength_WritesThePlainBlocksAfterThePassOverTheirOwnPixels()
        {
            const int Lambda = 16;
            int changedBlocks = AssertBakeIsPlainBlocksAfterPass(512, 512, 23, false, Lambda, (blocks, pixels, count, scratch) =>
                FrameVideoBc1Rdo.Apply(blocks, pixels, count, Lambda, 0, scratch), FrameVideoBc1Rdo.ScratchBytes);

            Assert.Greater(changedBlocks, 0, "the pass changed no block, so the test compares nothing");
        }

        // BC7 frames with alpha: the stream is the plain bake's blocks after the BC7 pass at the strength's lambda, on one thread or four.
        [Test]
        public unsafe void BakeFrames_CompressionStrengthOnBc7_WritesThePlainBlocksAfterTheBc7PassOverTheirOwnPixels()
        {
            const int Strength = 1000;
            int lambda = FrameVideoBc7Rdo.LambdaOf(Strength);
            int changedBlocks = AssertBakeIsPlainBlocksAfterPass(256, 128, 7, true, Strength, (blocks, pixels, count, scratch) =>
                FrameVideoBc7Rdo.Apply(blocks, pixels, count, lambda, scratch), FrameVideoBc7Rdo.ScratchBytes);

            Assert.Greater(changedBlocks, 0, "the pass changed no block, so the test compares nothing");
        }

        unsafe delegate int PassCall(byte* blocks, byte* pixels, int count, byte* scratch);

        /// <summary>
        /// Bakes the pattern frames plain, then at <paramref name="strength"/> on one thread and on four, and checks the two RDO bakes are the same file,
        /// smaller than the plain one, and that each frame is the plain frame's blocks after <paramref name="pass"/> over their own pixels.
        /// Returns how many blocks the pass changed.
        /// </summary>
        int AssertBakeIsPlainBlocksAfterPass(int width, int height, int frameCount, bool hasAlpha, int strength, PassCall pass, int scratchBytes)
        {
            List<byte[]> frames = PatternFrames(width, height, frameCount, hasAlpha);
            video.losslessPass = FrameVideoLosslessPass.Lz4;

            byte[] plain = BakeOnThreads(frames, width, height, hasAlpha, 4, "Plain.fvstream");
            video.compressionStrength = strength;
            byte[] oneThread = BakeOnThreads(frames, width, height, hasAlpha, 1, "RdoOneThread.fvstream");
            byte[] fourThreads = BakeOnThreads(frames, width, height, hasAlpha, 4, "RdoFourThreads.fvstream");

            CollectionAssert.AreEqual(oneThread, fourThreads);

            int changedBlocks = 0;
            using (MemoryStream plainStream = new MemoryStream(plain))
            using (MemoryStream rdoStream = new MemoryStream(fourThreads))
            {
                FrameVideoStreamHeader plainHeader = FrameVideoStreamFormat.ReadHeader(plainStream);
                FrameVideoStreamHeader rdoHeader = FrameVideoStreamFormat.ReadHeader(rdoStream);
                Assert.AreEqual(frameCount, rdoHeader.frameCount);

                for (int frame = 0; frame < frameCount; frame++)
                {
                    int plainSize = TestFrameVideos.ReadUnpackedFrame(plainStream, plainHeader, frame, out byte[] plainData);
                    int rdoSize = TestFrameVideos.ReadUnpackedFrame(rdoStream, rdoHeader, frame, out byte[] rdoData);
                    Assert.AreEqual(plainSize, rdoSize, $"frame {frame}");

                    bool[] stored = new bool[plainHeader.blockCount];
                    int mapLength = FrameVideoBlockMap.Read(plainData, plainSize, plainHeader.blockCount, stored);
                    int storedCount = (plainSize - mapLength) / plainHeader.blockSize;

                    // Each stored block's 16 pixels, in stream order, from the frame as baked: a whole number of blocks, so no padding.
                    byte[] pixels = new byte[storedCount * FrameVideoBlockPacker.BlockPixelBytes];
                    int next = 0;
                    for (int block = 0; block < stored.Length; block++)
                    {
                        if (!stored[block])
                            continue;

                        int blockX = block % (width / 4);
                        int blockY = block / (width / 4);
                        for (int row = 0; row < 4; row++)
                        {
                            System.Buffer.BlockCopy(frames[frame], ((blockY * 4 + row) * width + blockX * 4) * 4, pixels, next * 64 + row * 16, 16);
                        }

                        next++;
                    }

                    byte[] expected = Slice(plainData, 0, plainSize);
                    byte[] scratch = new byte[scratchBytes];
                    unsafe
                    {
                        fixed (byte* blocks = expected)
                        fixed (byte* pixelPointer = pixels)
                        fixed (byte* scratchPointer = scratch)
                        {
                            changedBlocks += pass(blocks + mapLength, pixelPointer, storedCount, scratchPointer);
                        }
                    }

                    CollectionAssert.AreEqual(expected, Slice(rdoData, 0, rdoSize), $"frame {frame}");
                }
            }

            Assert.Less(fourThreads.Length, plain.Length, "the pass should make the stream smaller");
            return changedBlocks;
        }

        static long StoredBlockCount(Stream stream, FrameVideoStreamHeader header)
        {
            long stored = 0;
            for (int i = 0; i < header.frameCount; i++)
            {
                int size = TestFrameVideos.ReadUnpackedFrame(stream, header, i, out byte[] frameData);
                int mapLength = FrameVideoBlockMap.Read(frameData, size, header.blockCount, null);
                stored += (size - mapLength) / header.blockSize;
            }

            return stored;
        }

        byte[] BakeOnThreads(List<byte[]> frames, int width, int height, bool hasAlpha, int threadCount, string fileName)
        {
            string streamPath = Path.Combine(folder, fileName);
            FrameVideoBaker.Lz4ThreadsForTests = threadCount;
            FrameVideoBaker.BoludinThreadsForTests = threadCount;

            try
            {
                Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, frames, width, height, hasAlpha, streamPath));
            }
            finally
            {
                FrameVideoBaker.Lz4ThreadsForTests = 0;
                FrameVideoBaker.BoludinThreadsForTests = 0;
            }

            return File.ReadAllBytes(streamPath);
        }

        /// <summary>
        /// Frames of diagonal gradients that move a pixel per frame, with a black band where no block is stored, and frame 5 a copy of frame 4.
        /// With alpha, the gradient's alpha runs across each row.
        /// </summary>
        static List<byte[]> PatternFrames(int width, int height, int frameCount, bool hasAlpha)
        {
            List<byte[]> frames = new List<byte[]>(frameCount);

            for (int frame = 0; frame < frameCount; frame++)
            {
                if (frame == 5)
                {
                    frames.Add(frames[4]);
                    continue;
                }

                byte[] pixels = new byte[width * height * 4];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int pixel = (y * width + x) * 4;
                        bool isBand = y >= height / 4 && y < height / 2;
                        pixels[pixel + 3] = hasAlpha ? (byte)(x * 255 / width) : (byte)255;
                        if (isBand)
                            continue;

                        pixels[pixel] = (byte)(x + y + frame);
                        pixels[pixel + 1] = (byte)(x * 2 - frame * 3);
                        pixels[pixel + 2] = (byte)((x ^ y) & 0xF0);
                    }
                }

                frames.Add(pixels);
            }

            return frames;
        }

        [Test]
        public void FfmpegProcess_DisposedWithFramesUnread_StopsReadingAhead()
        {
            // A 10-second 64x32 pattern holds 300 frames. After one is read, the read-ahead fills its free buffers and waits for one,
            // as a canceled bake leaves it. Disposing kills ffmpeg and ends that wait, so Dispose returns.
            string ffmpegPath = FindFfmpegOrIgnore(out string _);
            string videoPath = MakeVideo(ffmpegPath, "-f lavfi -i testsrc=size=64x32:rate=30 -t 10", "long.mkv");
            byte[] frame = new byte[64 * 32 * 4];

            FfmpegProcess ffmpeg = FfmpegProcess.StartDecoding(ffmpegPath, output => FfmpegArguments.Decode(videoPath, "30", 64, 32, null, output, FfmpegArguments.HostRules));
            Assert.AreEqual(frame.Length, ffmpeg.ReadFrame(frame, () => false));

            Stopwatch timer = Stopwatch.StartNew();
            ffmpeg.Dispose();
            Assert.That(timer.Elapsed.TotalSeconds < 5, $"Dispose took {timer.Elapsed.TotalSeconds:0.0} s");
        }

        [Test]
        public void FfmpegProcess_DecodingAMissingFile_EndsTheFramesAndReportsFfmpegsError()
        {
            // ffmpeg exits without opening its frame output when the source doesn't exist. The frames end at once, and the exit code says why.
            string ffmpegPath = FindFfmpegOrIgnore(out string _);
            string missingPath = Path.Combine(folder, "missing.mkv");
            byte[] frame = new byte[64 * 32 * 4];

            using (FfmpegProcess ffmpeg = FfmpegProcess.StartDecoding(ffmpegPath, output => FfmpegArguments.Decode(missingPath, "30", 64, 32, null, output, FfmpegArguments.HostRules)))
            {
                Assert.AreEqual(0, ffmpeg.ReadFrame(frame, () => false));
                Assert.Throws<InvalidDataException>(() => ffmpeg.CheckExitCode());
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
                int size = TestFrameVideos.ReadUnpackedFrame(stream, header, frame, out byte[] frameData);

                storedBlocks = new bool[header.blockCount];
                FrameVideoBlockMap.Read(frameData, size, header.blockCount, storedBlocks);

                byte[] expanded = new byte[header.expandedFrameSize];
                FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);
                return expanded;
            }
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
                int size = TestFrameVideos.ReadUnpackedFrame(stream, header, 0, out byte[] frameData);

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
