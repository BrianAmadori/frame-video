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
        public void BakeImages_OpaqueFrame_KeepsOnlyTheBottomLeftBlockAndRebuildsItInPlace()
        {
            // A 16x16 black frame with white only in its bottom-left 4x4 block bakes to BC1 with that one block stored.
            string image = WriteImage("frame_0.png", 16, 16, Black, 0, 0, White);
            string streamPath = Path.Combine(folder, "Opaque.fvstream");

            bool isBaked = FrameVideoBaker.BakeImages(video, new[] { image }, streamPath);

            Assert.IsTrue(isBaked);
            Assert.AreEqual(TextureFormat.DXT1, video.textureFormat);

            Color32[] pixels = ReadBackFirstFrame(streamPath, out bool[] storedBlocks);

            bool[] expectedStored = new bool[16];
            expectedStored[0] = true;
            CollectionAssert.AreEqual(expectedStored, storedBlocks);

            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    bool isInContentBlock = x < 4 && y < 4;
                    Color32 pixel = pixels[y * 16 + x];

                    if (isInContentBlock)
                        Assert.That(pixel.r >= 250 && pixel.g >= 250 && pixel.b >= 250, $"pixel ({x},{y}) is {pixel}, not white");
                    else
                        Assert.That(pixel.r <= 5 && pixel.g <= 5 && pixel.b <= 5, $"pixel ({x},{y}) is {pixel}, not black");
                }
            }
        }

        [Test]
        public void BakeImages_FrameWithAlpha_BakesToBc7AndKeepsTheRestTransparent()
        {
            // An 8x8 transparent frame with one opaque red block at the top right bakes to BC7 with only that block stored.
            string image = WriteImage("frame_0.png", 8, 8, Transparent, 4, 4, Red);
            string streamPath = Path.Combine(folder, "Alpha.fvstream");

            bool isBaked = FrameVideoBaker.BakeImages(video, new[] { image }, streamPath);

            Assert.IsTrue(isBaked);
            Assert.AreEqual(TextureFormat.BC7, video.textureFormat);

            Color32[] pixels = ReadBackFirstFrame(streamPath, out bool[] storedBlocks);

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

        string WriteImage(string fileName, int width, int height, Color32 fill, int blockX, int blockY, Color32 blockColor)
        {
            Color32[] pixels = new Color32[width * height];

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool isInBlock = x >= blockX && x < blockX + 4 && y >= blockY && y < blockY + 4;

                    if (isInBlock)
                        pixels[y * width + x] = blockColor;
                    else
                        pixels[y * width + x] = fill;
                }
            }

            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            texture.SetPixels32(pixels);
            texture.Apply();

            string path = Path.Combine(folder, fileName);
            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            return path;
        }

        static Color32[] ReadBackFirstFrame(string streamPath, out bool[] storedBlocks)
        {
            FrameVideoStreamHeader header;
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
