using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Checks the GPU path against <see cref="FrameVideoBlockMap.Expand"/>, which the CPU path uploads.
    /// Tests that need the GPU path are ignored on a device that can't take it, such as a -nographics run.
    /// </summary>
    public class FrameVideoGpuScatterTests
    {
        string folder;
        readonly List<Object> created = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoGpuScatter.isEnabled = true;

            foreach (Object item in created)
            {
                if (item != null)
                    Object.DestroyImmediate(item);
            }

            created.Clear();

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [TestCase(TextureFormat.DXT1)]
        [TestCase(TextureFormat.BC7)]
        public void Upload_FramesInARow_EachReadsBackAsExpandRebuildsIt(TextureFormat format)
        {
            IgnoreUnlessSupported(format);

            // 64x32 pixels: 16x8 blocks. A dense frame, then a sparse one and an empty one, so a block a frame stored must not survive the next.
            const int BlocksWide = 16;
            const int BlocksHigh = 8;
            int blockSize = BlockFormatOf(format).blockBytes;
            FrameVideoStreamHeader header = Header(BlocksWide, BlocksHigh, format);
            Random random = new Random(3);

            Texture2D texture = Track(new Texture2D(header.width, header.height, format, false, false));
            texture.Apply(false, true);

            FrameVideoGpuScatter scatter = new FrameVideoGpuScatter();

            try
            {
                double[] storedChances = { 1, 0.2, 0 };

                for (int i = 0; i < storedChances.Length; i++)
                {
                    byte[] frameData = MakeFrameData(header.blockCount, blockSize, storedChances[i], random);
                    byte[] expanded = new byte[header.expandedFrameSize];
                    FrameVideoBlockMap.Expand(frameData, frameData.Length, header.blockCount, header.emptyBlock, expanded);

                    scatter.Upload(StoredFrame(frameData, header), header, texture);

                    CollectionAssert.AreEqual(expanded, FrameVideoGpuScatter.ReadBlocks(texture), $"frame {i}, stored chance {storedChances[i]}");
                }
            }
            finally
            {
                scatter.Dispose();
            }
        }

        [TestCase(FrameVideoLosslessPass.Boludin)]
        [TestCase(FrameVideoLosslessPass.Lz4)]
        [TestCase(FrameVideoLosslessPass.None)]
        public void Surface_OnTheGpuPath_ShowsEachFrameAsExpandRebuildsItAndKeepsNoCpuCopy(FrameVideoLosslessPass pass)
        {
            IgnoreUnlessSupported(TextureFormat.DXT1);
            FrameVideo video = Track(BakeSparse("Sparse", 4, pass));
            FrameVideoSurface surface = Track(new GameObject("Frame Video GPU Test")).AddComponent<FrameVideoSurface>();

            using (FileStream stream = new FileStream(video.streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);

                for (int frame = 0; frame < header.frameCount; frame++)
                {
                    surface.Show(video, (frame + 0.5f) / video.framesPerSecond);
                    Assert.AreEqual(frame, surface.showingFrame);
                    Assert.IsFalse(surface.textures.current.isReadable, "the GPU path keeps no CPU copy");

                    int size = TestFrameVideos.ReadUnpackedFrame(stream, header, frame, out byte[] frameData);
                    byte[] expanded = new byte[header.expandedFrameSize];
                    FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);

                    byte[] shown = FrameVideoGpuScatter.ReadBlocks(surface.textures.current);
                    CollectionAssert.AreEqual(expanded, shown, $"frame {frame}");
                }

                // Showing frame 0 again after the last frame is a seek back: no block of the last frame may remain.
                surface.Show(video, 0.5f / video.framesPerSecond);
                int firstSize = TestFrameVideos.ReadUnpackedFrame(stream, header, 0, out byte[] firstData);
                byte[] firstExpanded = new byte[header.expandedFrameSize];
                FrameVideoBlockMap.Expand(firstData, firstSize, header.blockCount, header.emptyBlock, firstExpanded);
                CollectionAssert.AreEqual(firstExpanded, FrameVideoGpuScatter.ReadBlocks(surface.textures.current), "frame 0 after a seek back");
            }
        }

        [Test]
        public void Textures_MotionVideoOnTheGpuPath_PlaceTheCurrentAndNextFrameAsExpandRebuildsThem()
        {
            IgnoreUnlessSupported(TextureFormat.DXT1);

            // 12 decoded frames, every other one stored, with a motion field between each stored pair.
            FrameVideo video = Track(BakeSparse("Motion", 12, FrameVideoLosslessPass.Auto, true));
            FrameVideoFrameTextures textures = new FrameVideoFrameTextures();
            FrameVideoReader reader = new FrameVideoReader(FrameVideoFrameLayout.StoredRuns);

            try
            {
                using (FileStream stream = new FileStream(video.streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    FrameVideoStreamHeader fileHeader = FrameVideoStreamFormat.ReadHeader(stream);
                    Assert.IsTrue(fileHeader.hasMotion, "the video was baked with motion");
                    Assert.Greater(fileHeader.frameCount, 2);

                    // Forward play swaps the next texture in, then a seek back to frame 0 uploads both again.
                    List<int> frames = new List<int>();
                    for (int frame = 0; frame < fileHeader.frameCount; frame++)
                    {
                        frames.Add(frame);
                    }

                    frames.Add(0);
                    Texture previousNext = null;
                    int previousFrame = -1;

                    foreach (int frame in frames)
                    {
                        Assert.IsTrue(reader.TakeStored(video, frame, out FrameVideoStoredFrame stored), $"frame {frame} read");
                        textures.Prepare(reader.header, video.streamPath, video.name, true);
                        textures.ShowStoredFrame(frame, stored);

                        if (previousNext != null && frame == previousFrame + 1)
                            Assert.AreSame(previousNext, textures.current, $"frame {frame}: a step forward swaps the next texture in");

                        Assert.IsFalse(textures.current.isReadable, "the GPU path keeps no CPU copy");

                        bool isLast = frame == fileHeader.frameCount - 1;
                        if (isLast)
                        {
                            Assert.IsFalse(textures.IsWaitingForNext(0.5), "the last frame has no next frame to blend toward");
                            CollectionAssert.AreEqual(Expanded(stream, fileHeader, frame), FrameVideoGpuScatter.ReadBlocks(textures.current), $"frame {frame}");
                            continue;
                        }

                        // The next frame uploads right after the current one, through the same buffers, with no readback between them.

                        for (int attempt = 0; attempt < 200 && !textures.canBlend; attempt++)
                        {
                            textures.UpdateNext(reader);
                            if (!textures.canBlend)
                                System.Threading.Thread.Sleep(5);
                        }

                        Assert.IsTrue(textures.canBlend, $"frame {frame} got its next frame and field");
                        Texture2D next = (Texture2D)textures.next;
                        Assert.IsFalse(next.isReadable, "the next frame keeps no CPU copy either");
                        previousNext = next;
                        previousFrame = frame;
                        CollectionAssert.AreEqual(Expanded(stream, fileHeader, frame), FrameVideoGpuScatter.ReadBlocks(textures.current), $"frame {frame}");
                        CollectionAssert.AreEqual(Expanded(stream, fileHeader, frame + 1), FrameVideoGpuScatter.ReadBlocks(next), $"the frame after {frame}");
                    }
                }
            }
            finally
            {
                reader.Dispose();
                textures.Release();
            }
        }

        [Test]
        public void Surface_WithTheGpuPathOff_UploadsTheFullFrameIntoAReadableTexture()
        {
            FrameVideoGpuScatter.isEnabled = false;
            FrameVideo video = Track(BakeSparse("Cpu", 2));
            FrameVideoSurface surface = Track(new GameObject("Frame Video CPU Test")).AddComponent<FrameVideoSurface>();

            surface.Show(video, 0);

            Assert.IsTrue(surface.textures.current.isReadable);

            using (FileStream stream = new FileStream(video.streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                int size = TestFrameVideos.ReadUnpackedFrame(stream, header, 0, out byte[] frameData);
                byte[] expanded = new byte[header.expandedFrameSize];
                FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);

                CollectionAssert.AreEqual(expanded, surface.textures.current.GetRawTextureData());
            }
        }

        [TestCase(FrameVideoLosslessPass.Boludin)]
        [TestCase(FrameVideoLosslessPass.Lz4)]
        [TestCase(FrameVideoLosslessPass.None)]
        public void TakeStored_RunsPlacedOnTheCpu_MatchTake(FrameVideoLosslessPass pass)
        {
            // Needs no GPU: it checks that the reader hands over the same frame in both layouts, after each lossless pass is undone.
            FrameVideo video = Track(BakeSparse("Layouts", 5, pass));

            using (FrameVideoReader expandedReader = new FrameVideoReader())
            using (FrameVideoReader storedReader = new FrameVideoReader(FrameVideoFrameLayout.StoredRuns))
            {
                for (int frame = 0; frame < 5; frame++)
                {
                    byte[] expanded = expandedReader.Take(video, frame);
                    Assert.IsTrue(storedReader.TakeStored(video, frame, out FrameVideoStoredFrame stored), $"frame {frame} reads");

                    FrameVideoStreamHeader header = storedReader.header;
                    byte[] placed = new byte[header.expandedFrameSize];
                    for (int block = 0; block < header.blockCount; block++)
                    {
                        Buffer.BlockCopy(header.emptyBlock, 0, placed, block * header.blockSize, header.blockSize);
                    }

                    for (int run = 0; run < stored.runCount; run++)
                    {
                        int firstBlock = stored.runs[run * FrameVideoBlockMap.IntsPerRun];
                        int length = stored.runs[run * FrameVideoBlockMap.IntsPerRun + 1];
                        int firstStored = stored.runs[run * FrameVideoBlockMap.IntsPerRun + 2];
                        Buffer.BlockCopy(stored.data, stored.storedStart + firstStored * header.blockSize, placed, firstBlock * header.blockSize, length * header.blockSize);
                    }

                    Assert.AreEqual(stored.storedLength, CountStoredBlocks(stored) * header.blockSize, $"frame {frame}: the runs cover the stored bytes");
                    CollectionAssert.AreEqual(expanded, placed, $"frame {frame}");
                }
            }
        }

        [Test]
        public void TakeStored_OnAnExpandedReader_Throws()
        {
            using (FrameVideoReader reader = new FrameVideoReader())
            {
                Assert.Throws<InvalidOperationException>(() => reader.TakeStored(null, 0, out _));
            }
        }

        [Test]
        public void IsSameStoredFrame_TrueOnlyForFramesThatShareTheirBytes()
        {
            // Frame 1 holds frame 0: same offset and sizes. Frame 2 has its own bytes.
            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                frameCount = 3,
                frameOffsets = new long[] { 0, 0, 40 },
                packedFrameSizes = new[] { 40, 40, 30 },
                frameSizes = new[] { 60, 60, 50 },
            };

            Assert.IsTrue(FrameVideoFrameTextures.IsSameStoredFrame(header, 1, 0));
            Assert.IsTrue(FrameVideoFrameTextures.IsSameStoredFrame(header, 0, 1), "playing backward");
            Assert.IsFalse(FrameVideoFrameTextures.IsSameStoredFrame(header, 2, 1));
            Assert.IsFalse(FrameVideoFrameTextures.IsSameStoredFrame(header, 1, -1), "nothing shown");
        }

        [Test]
        public void IsSupported_WithTheGpuPathOff_IsFalse()
        {
            FrameVideoGpuScatter.isEnabled = false;

            Assert.IsFalse(FrameVideoGpuScatter.IsSupported(TextureFormat.DXT1));
            Assert.IsFalse(FrameVideoGpuScatter.IsSupported(TextureFormat.BC7));
        }

        [TestCase(TextureFormat.DXT1, TextureFormat.ETC2_RGB)]
        [TestCase(TextureFormat.BC7, TextureFormat.ETC2_RGBA8)]
        [TestCase(TextureFormat.BC7, TextureFormat.ASTC_4x4)]
        public void IsSupported_AfterAFormatOfTheSameBlockSizePasses_StillTestsItsOwnFormat(TextureFormat passing, TextureFormat unsampled)
        {
            // Keyed by block size, the self-test's result for BC1 would answer for ETC2 RGB, which this GPU can't sample.
            FrameVideoGpuScatter.ForgetSelfTests();
            IgnoreUnlessSupported(passing);
            if (SystemInfo.IsFormatSupported(GraphicsFormatUtility.GetGraphicsFormat(unsampled, true), FormatUsage.Sample))
                Assert.Ignore($"{SystemInfo.graphicsDeviceType} samples {unsampled}, so this check needs a GPU that doesn't.");

            Assert.IsFalse(FrameVideoGpuScatter.IsSupported(unsampled));
        }

        [Test]
        public void TryKnownBlock_Bc1IsRed_AndBc7IsOpaqueWhite()
        {
            Assert.IsTrue(FrameVideoGpuScatter.TryKnownBlock(FrameVideoBlockFormat.Bc1, out byte[] bc1, out Color32 bc1Color));
            CollectionAssert.AreEqual(new byte[] { 0x00, 0xF8, 0x00, 0xF8, 0, 0, 0, 0 }, bc1);
            Assert.AreEqual(new Color32(255, 0, 0, 255), bc1Color);

            Assert.IsTrue(FrameVideoGpuScatter.TryKnownBlock(FrameVideoBlockFormat.Bc7, out byte[] bc7, out Color32 bc7Color));
            CollectionAssert.AreEqual(new byte[] { 0xC0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0, 0, 0, 0, 0, 0, 0 }, bc7);
            Assert.AreEqual(new Color32(255, 255, 255, 255), bc7Color);
        }

        static void IgnoreUnlessSupported(TextureFormat format)
        {
            if (!FrameVideoGpuScatter.IsSupported(format))
                Assert.Ignore($"{SystemInfo.graphicsDeviceType} can't place {format} blocks on the GPU, so surfaces use the CPU path here.");
        }

        /// <summary>
        /// Bakes opaque 64x32 frames, black but for a square that moves and grows, so each frame stores a different few blocks,
        /// with <paramref name="pass"/> as the lossless pass. Checks the stream got that pass.
        /// </summary>
        FrameVideo BakeSparse(string name, int frameCount, FrameVideoLosslessPass pass = FrameVideoLosslessPass.Auto, bool withMotion = false)
        {
            const int Width = 64;
            const int Height = 32;
            List<byte[]> frames = new List<byte[]>(frameCount);

            for (int frame = 0; frame < frameCount; frame++)
            {
                byte[] pixels = new byte[Width * Height * 4];
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }

                int size = 4 + frame * 4;
                for (int y = frame * 2; y < Math.Min(Height, frame * 2 + size); y++)
                {
                    for (int x = frame * 6; x < Math.Min(Width, frame * 6 + size); x++)
                    {
                        int pixel = (y * Width + x) * 4;
                        pixels[pixel] = (byte)(60 + frame * 30);
                        pixels[pixel + 1] = 200;
                        pixels[pixel + 2] = (byte)(x * 4);
                    }
                }

                frames.Add(pixels);
            }

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = name;
            video.frameRate = 10;
            video.streamId = name + "-id";
            video.losslessPass = pass;

            if (withMotion)
            {
                video.interpolateMotion = true;
                video.storedFrameInterval = 2;
            }

            string streamPath = Path.Combine(folder, name + ".fvstream");
            Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, frames, Width, Height, false, streamPath), $"{name} didn't bake");
            video.streamPathOverride = streamPath;

            if (pass != FrameVideoLosslessPass.Auto)
            {
                using (FileStream stream = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    Assert.AreEqual(CompressionOf(pass), FrameVideoStreamFormat.ReadHeader(stream).compression, $"{name} has the {pass} pass");
                }
            }

            return video;
        }

        /// <summary>Frame <paramref name="frame"/> of the stream, rebuilt by <see cref="FrameVideoBlockMap.Expand"/>, as the CPU path uploads it.</summary>
        static byte[] Expanded(FileStream stream, FrameVideoStreamHeader header, int frame)
        {
            int size = TestFrameVideos.ReadUnpackedFrame(stream, header, frame, out byte[] frameData);
            byte[] expanded = new byte[header.expandedFrameSize];
            FrameVideoBlockMap.Expand(frameData, size, header.blockCount, header.emptyBlock, expanded);
            return expanded;
        }

        static int CompressionOf(FrameVideoLosslessPass pass)
        {
            switch (pass)
            {
                case FrameVideoLosslessPass.Boludin:
                    return FrameVideoStreamFormat.CompressionBoludin;
                case FrameVideoLosslessPass.Lz4:
                    return FrameVideoStreamFormat.CompressionLz4;
                default:
                    return FrameVideoStreamFormat.CompressionNone;
            }
        }

        static FrameVideoStreamHeader Header(int blocksWide, int blocksHigh, TextureFormat format)
        {
            int blockSize = BlockFormatOf(format).blockBytes;

            return new FrameVideoStreamHeader
            {
                width = blocksWide * FrameVideoBlockMap.BlockPixels,
                height = blocksHigh * FrameVideoBlockMap.BlockPixels,
                textureFormat = (int)format,
                blockSize = blockSize,
                emptyBlock = BlockFormatOf(format).EmptyBlock(),
            };
        }

        static FrameVideoBlockFormat BlockFormatOf(TextureFormat format)
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf((int)format, out FrameVideoBlockFormat blockFormat), $"{format} is a stream format");
            return blockFormat;
        }

        /// <summary>Writes one frame's data: a block map with each block stored at <paramref name="storedChance"/>, then random stored blocks.</summary>
        static byte[] MakeFrameData(int blockCount, int blockSize, double storedChance, Random random)
        {
            bool[] stored = new bool[blockCount];
            for (int i = 0; i < blockCount; i++)
            {
                stored[i] = random.NextDouble() < storedChance;
            }

            MemoryStream data = new MemoryStream();
            FrameVideoBlockMap.Write(stored, data);

            byte[] block = new byte[blockSize];
            for (int i = 0; i < blockCount; i++)
            {
                if (!stored[i])
                    continue;

                random.NextBytes(block);
                data.Write(block, 0, blockSize);
            }

            return data.ToArray();
        }

        static FrameVideoStoredFrame StoredFrame(byte[] frameData, FrameVideoStreamHeader header)
        {
            int[] runs = null;
            int runCount = FrameVideoBlockMap.GetStoredRuns(frameData, frameData.Length, header.blockCount, header.blockSize, ref runs, out int storedStart);

            return new FrameVideoStoredFrame
            {
                data = frameData,
                storedStart = storedStart,
                storedLength = frameData.Length - storedStart,
                runs = runs,
                runCount = runCount,
            };
        }

        static int CountStoredBlocks(FrameVideoStoredFrame stored)
        {
            int count = 0;
            for (int run = 0; run < stored.runCount; run++)
            {
                count += stored.runs[run * FrameVideoBlockMap.IntsPerRun + 1];
            }

            return count;
        }

        T Track<T>(T item) where T : Object
        {
            created.Add(item);
            return item;
        }
    }
}
