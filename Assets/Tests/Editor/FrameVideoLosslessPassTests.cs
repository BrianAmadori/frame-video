using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Bakes BC1 and BC7 videos with each Lossless Pass, and checks which one Auto keeps.</summary>
    public class FrameVideoLosslessPassTests
    {
        const int Size = 64;

        string folder;
        readonly List<FrameVideo> videos = new List<FrameVideo>();

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (FrameVideo video in videos)
            {
                Object.DestroyImmediate(video);
            }

            videos.Clear();

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        /// <summary>
        /// Returns 6 frames of <see cref="Size"/> x <see cref="Size"/> pixels. "flat" is one color a frame,
        /// and "palette" gives each block one of 40 colors.
        /// </summary>
        /// <remarks>The blocks of "palette" repeat across the frames, but rarely next to each other.</remarks>
        static List<byte[]> Frames(string content, bool hasAlpha)
        {
            Random random = new Random(5);
            Color32[] palette = Enumerable.Range(0, 40).Select(i => new Color32((byte)(i * 6), (byte)(250 - i * 5), (byte)(i * 37 % 256), 255)).ToArray();
            List<byte[]> frames = new List<byte[]>();

            for (int frame = 0; frame < 6; frame++)
            {
                byte[] pixels = new byte[Size * Size * 4];
                for (int blockY = 0; blockY < Size / 4; blockY++)
                {
                    for (int blockX = 0; blockX < Size / 4; blockX++)
                    {
                        Color32 color = content == "flat" ? palette[frame] : palette[random.Next(palette.Length)];
                        for (int y = blockY * 4; y < blockY * 4 + 4; y++)
                        {
                            for (int x = blockX * 4; x < blockX * 4 + 4; x++)
                            {
                                int i = (y * Size + x) * 4;
                                pixels[i] = color.r;
                                pixels[i + 1] = color.g;
                                pixels[i + 2] = color.b;
                                pixels[i + 3] = hasAlpha ? (byte)128 : (byte)255;
                            }
                        }
                    }
                }

                frames.Add(pixels);
            }

            return frames;
        }

        FrameVideo Bake(string name, List<byte[]> frames, bool hasAlpha, FrameVideoLosslessPass pass)
        {
            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            videos.Add(video);
            video.name = name;
            video.losslessPass = pass;

            string streamPath = Path.Combine(folder, name + ".fvstream");
            Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, frames, Size, Size, hasAlpha, streamPath), $"{name} didn't bake");
            video.streamPathOverride = streamPath;
            return video;
        }

        static FrameVideoStreamHeader HeaderOf(FrameVideo video)
        {
            using (FileStream stream = File.OpenRead(video.streamPathOverride))
            {
                return FrameVideoStreamFormat.ReadHeader(stream);
            }
        }

        static long StoredBytes(FrameVideo video)
        {
            FrameVideoLosslessChoice.MeasureFrames(HeaderOf(video), out long stored, out long _);
            return stored;
        }

        /// <summary>Returns every frame of the stream file, unpacked through <see cref="FrameVideoFrameUnpacker"/>, with Burst when it can.</summary>
        static List<byte[]> UnpackAll(FrameVideo video)
        {
            List<byte[]> frames = new List<byte[]>();
            using (FileStream stream = File.OpenRead(video.streamPathOverride))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                byte[] packed = new byte[header.packedBufferSize];
                byte[] frameData = new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack];

                for (int i = 0; i < header.frameCount; i++)
                {
                    int packedSize = FrameVideoStreamFormat.ReadFrame(stream, header, i, packed);
                    int size = FrameVideoFrameUnpacker.Unpack(header, i, packed, packedSize, frameData);
                    frames.Add(frameData.Take(size).ToArray());
                }
            }

            return frames;
        }

        [TestCase("flat", false)]
        [TestCase("palette", false)]
        [TestCase("flat", true)]
        [TestCase("palette", true)]
        public void Bake_Auto_KeepsTheSmallerOfBoludinAndLz4(string content, bool hasAlpha)
        {
            List<byte[]> frames = Frames(content, hasAlpha);
            long lz4 = StoredBytes(Bake("Lz4", frames, hasAlpha, FrameVideoLosslessPass.Lz4));
            long boludin = StoredBytes(Bake("Boludin", frames, hasAlpha, FrameVideoLosslessPass.Boludin));
            FrameVideo auto = Bake("Auto", frames, hasAlpha, FrameVideoLosslessPass.Auto);

            bool keepsBoludin = boludin < lz4;
            int expected = keepsBoludin ? FrameVideoStreamFormat.CompressionBoludin : FrameVideoStreamFormat.CompressionLz4;
            Assert.AreEqual(expected, HeaderOf(auto).compression, $"Boludin {boludin} bytes, LZ4 {lz4} bytes");
            Assert.AreEqual(Math.Min(boludin, lz4), StoredBytes(auto));

            // The result names the kept pass first, then the one it beat.
            string pattern = keepsBoludin ? @"^Boludin, [\d.]+% \(LZ4: [\d.]+%\)$" : @"^LZ4, [\d.]+% \(Boludin: [\d.]+%\)$";
            StringAssert.IsMatch(pattern, auto.losslessPassResult);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Bake_Boludin_WritesABoludinStreamOfTheSameFrames(bool hasAlpha)
        {
            List<byte[]> frames = Frames("palette", hasAlpha);
            FrameVideo none = Bake("None", frames, hasAlpha, FrameVideoLosslessPass.None);
            FrameVideo boludin = Bake("Boludin", frames, hasAlpha, FrameVideoLosslessPass.Boludin);

            FrameVideoStreamHeader header = HeaderOf(boludin);
            Assert.AreEqual(hasAlpha ? FrameVideoStreamFormat.Bc7TextureFormat : FrameVideoStreamFormat.Bc1TextureFormat, header.textureFormat);
            Assert.AreEqual(hasAlpha ? 4 : 2, header.boludinTables.kindCount);
            Assert.AreEqual(FrameVideoStreamFormat.VersionWithoutMotion, header.version);
            Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, header.compression);
            StringAssert.StartsWith("Boludin, ", boludin.losslessPassResult);

            List<byte[]> expected = UnpackAll(none);
            List<byte[]> actual = UnpackAll(boludin);
            for (int i = 0; i < expected.Count; i++)
            {
                CollectionAssert.AreEqual(expected[i], actual[i], $"frame {i}");
            }
        }

        [Test]
        public void Bake_None_StoresEveryFrameUnpacked()
        {
            FrameVideo none = Bake("None", Frames("palette", false), false, FrameVideoLosslessPass.None);

            Assert.AreEqual(FrameVideoStreamFormat.CompressionNone, HeaderOf(none).compression);
            Assert.AreEqual("None, 100.0%", none.losslessPassResult);
        }

        [Test]
        public void NewFrameVideo_LosslessPassDefaultsToAuto()
        {
            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            videos.Add(video);

            Assert.AreEqual(FrameVideoLosslessPass.Auto, video.losslessPass);
        }
    }
}
