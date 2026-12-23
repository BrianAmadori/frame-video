using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Checks the ETC2 and ASTC formats against Unity: their texture format numbers, and the colors that Unity's CPU decoder gives
    /// their empty blocks and the GPU self-test's known blocks. The CPU decoder does the check, because the desktop GPU can't sample these formats.
    /// </summary>
    public class FrameVideoMobileFormatTests
    {
        [Test]
        public void TextureFormatConstants_MatchUnity()
        {
            Assert.AreEqual((int)TextureFormat.DXT1, FrameVideoStreamFormat.Bc1TextureFormat);
            Assert.AreEqual((int)TextureFormat.BC7, FrameVideoStreamFormat.Bc7TextureFormat);
            Assert.AreEqual((int)TextureFormat.ETC2_RGB, FrameVideoStreamFormat.Etc2RgbTextureFormat);
            Assert.AreEqual((int)TextureFormat.ETC2_RGBA8, FrameVideoStreamFormat.Etc2RgbaTextureFormat);
            Assert.AreEqual((int)TextureFormat.ASTC_4x4, FrameVideoBlockFormat.Astc(4, true).textureFormat);
            Assert.AreEqual((int)TextureFormat.ASTC_5x5, FrameVideoBlockFormat.Astc(5, true).textureFormat);
            Assert.AreEqual((int)TextureFormat.ASTC_6x6, FrameVideoBlockFormat.Astc(6, true).textureFormat);
            Assert.AreEqual((int)TextureFormat.ASTC_8x8, FrameVideoBlockFormat.Astc(8, true).textureFormat);
        }

        static readonly object[] EmptyBlocks =
        {
            new object[] { "ETC2 RGB", new Color32(0, 0, 0, 255) },
            new object[] { "ETC2 RGBA8", new Color32(0, 0, 0, 0) },
            new object[] { "ASTC 4x4 opaque", new Color32(0, 0, 0, 255) },
            new object[] { "ASTC 4x4 alpha", new Color32(0, 0, 0, 0) },
            new object[] { "ASTC 6x6 opaque", new Color32(0, 0, 0, 255) },
            new object[] { "ASTC 8x8 alpha", new Color32(0, 0, 0, 0) },
        };

        [TestCaseSource(nameof(EmptyBlocks))]
        public void EmptyBlock_DecodesToBlack(string formatName, Color32 expected)
        {
            FrameVideoBlockFormat format = FormatNamed(formatName);

            AssertDecodesTo(format, format.EmptyBlock(), expected);
        }

        [TestCase("ETC2 RGB")]
        [TestCase("ETC2 RGBA8")]
        [TestCase("ASTC 4x4 opaque")]
        [TestCase("ASTC 4x4 alpha")]
        public void TryKnownBlock_DecodesToTheColorItNames(string formatName)
        {
            FrameVideoBlockFormat format = FormatNamed(formatName);

            Assert.IsTrue(FrameVideoGpuScatter.TryKnownBlock(format, out byte[] block, out Color32 decoded));
            Assert.AreEqual(format.blockBytes, block.Length);
            AssertDecodesTo(format, block, decoded);
        }

        [Test]
        public void TryKnownBlock_Etc2Rgba_IsEacThenEtc2_NotBc1Red()
        {
            Assert.IsTrue(FrameVideoGpuScatter.TryKnownBlock(FrameVideoBlockFormat.Etc2Rgba, out byte[] block, out Color32 decoded));

            CollectionAssert.AreEqual(new byte[] { 0xFF, 0x10, 0, 0, 0, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0xFF, 0, 0 }, block);
            Assert.AreEqual(new Color32(253, 0, 0, 252), decoded);
        }

        [Test]
        public void TryKnownBlock_LargerAstcBlocks_HaveNone()
        {
            Assert.IsFalse(FrameVideoGpuScatter.TryKnownBlock(FrameVideoBlockFormat.Astc(6, false), out byte[] _, out Color32 _));
        }

        static FrameVideoBlockFormat FormatNamed(string formatName)
        {
            switch (formatName)
            {
                case "ETC2 RGB": return FrameVideoBlockFormat.Etc2Rgb;
                case "ETC2 RGBA8": return FrameVideoBlockFormat.Etc2Rgba;
                case "ASTC 4x4 opaque": return FrameVideoBlockFormat.Astc(4, false);
                case "ASTC 4x4 alpha": return FrameVideoBlockFormat.Astc(4, true);
                case "ASTC 6x6 opaque": return FrameVideoBlockFormat.Astc(6, false);
                case "ASTC 8x8 alpha": return FrameVideoBlockFormat.Astc(8, true);
                default: throw new System.ArgumentException(formatName);
            }
        }

        /// <summary>Fills a texture of 2x2 blocks with <paramref name="block"/>, decodes it on the CPU, and checks every pixel.</summary>
        static void AssertDecodesTo(FrameVideoBlockFormat format, byte[] block, Color32 expected)
        {
            const int Blocks = 4;
            byte[] data = new byte[Blocks * format.blockBytes];
            for (int i = 0; i < Blocks; i++)
                System.Buffer.BlockCopy(block, 0, data, i * format.blockBytes, format.blockBytes);

            Texture2D texture = new Texture2D(2 * format.blockWidth, 2 * format.blockHeight, (TextureFormat)format.textureFormat, false, true);

            try
            {
                texture.LoadRawTextureData(data);
                Color32[] pixels = texture.GetPixels32();

                Assert.AreEqual(4 * format.blockWidth * format.blockHeight, pixels.Length);
                foreach (Color32 pixel in pixels)
                    Assert.AreEqual(expected, pixel, $"{format} decodes {string.Join(" ", System.Array.ConvertAll(block, b => b.ToString("X2")))}");
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }
    }
}
