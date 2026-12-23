using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Tests <see cref="FrameVideoBc7Decoder"/> against Unity's own BC7 decode, on 1,024 pseudo-random blocks per mode.
    /// Random blocks give every mode, partition, rotation and index selection, which Unity's encoder alone might never write.
    /// Modes 0 and 2 appeared in neither BC7 study clip.
    /// </summary>
    public unsafe class FrameVideoBc7DecoderEditorTests
    {
        const int BlocksPerMode = 1024;

        // One block per row of blocks, so block i covers rows 4i to 4i + 3.
        const int Width = 4;
        const int Height = 4 * BlocksPerMode;

        [Test]
        public void MatchesUnityOnEveryMode_CpuDecode([NUnit.Framework.Range(0, 7)] int mode)
        {
            byte[] blocks = FrameVideoBc7DecoderTests.RandomBlocks(BlocksPerMode)[mode];
            Texture2D texture = Upload(blocks);
            try
            {
                AssertMatches(blocks, texture.GetPixels32(), mode);
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void MatchesUnityOnEveryMode_GpuDecode([NUnit.Framework.Range(0, 7)] int mode)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("No graphics device, so the GPU decodes nothing.");

            byte[] blocks = FrameVideoBc7DecoderTests.RandomBlocks(BlocksPerMode)[mode];
            Texture2D texture = Upload(blocks);
            RenderTexture target = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Texture2D readBack = new Texture2D(Width, Height, TextureFormat.RGBA32, false, true);
            RenderTexture previousActive = RenderTexture.active;
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                readBack.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
                readBack.Apply();
                AssertMatches(blocks, readBack.GetPixels32(), mode);
            }
            finally
            {
                RenderTexture.active = previousActive;
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(readBack);
                target.Release();
                Object.DestroyImmediate(target);
            }
        }

        static Texture2D Upload(byte[] blocks)
        {
            Texture2D texture = new Texture2D(Width, Height, TextureFormat.BC7, false, true);
            texture.LoadRawTextureData(blocks);
            texture.Apply(false, false);
            return texture;
        }

        /// <summary>Compares every block's 16 pixels, row by row, with Unity's, and names the first block that differs.</summary>
        static void AssertMatches(byte[] blocks, Color32[] unity, int mode)
        {
            Assert.AreEqual(Width * Height, unity.Length);

            byte[] rgba = new byte[FrameVideoBc7Decoder.BlockPixelBytes];
            fixed (byte* blockPointer = blocks)
            fixed (byte* rgbaPointer = rgba)
            {
                for (int block = 0; block < BlocksPerMode; block++)
                {
                    Assert.IsTrue(FrameVideoBc7Decoder.Decode(blockPointer + block * FrameVideoBc7Decoder.BlockBytes, rgbaPointer));
                    for (int pixel = 0; pixel < 16; pixel++)
                    {
                        Color32 expected = unity[(block * 4 + pixel / 4) * Width + pixel % 4];
                        int offset = pixel * 4;
                        if (rgba[offset] != expected.r || rgba[offset + 1] != expected.g || rgba[offset + 2] != expected.b || rgba[offset + 3] != expected.a)
                        {
                            Assert.Fail($"Mode {mode}, block {block}, pixel {pixel}: decoded ({rgba[offset]}, {rgba[offset + 1]}, {rgba[offset + 2]}, {rgba[offset + 3]}), "
                                + $"Unity ({expected.r}, {expected.g}, {expected.b}, {expected.a}). Block bytes: {System.BitConverter.ToString(blocks, block * 16, 16)}");
                        }
                    }
                }
            }
        }
    }
}
