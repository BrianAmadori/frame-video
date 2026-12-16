using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBlockFormatTests
    {
        [Test]
        public void TryOf_Bc1_IsAnOpaque8ByteFormatTheRdoPassRewrites()
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(10, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Bc1, format);
            Assert.AreEqual(8, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsFalse(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsTrue(format.supportsBc1Rdo);
        }

        [Test]
        public void TryOf_Bc7_IsA16ByteFormatWithAlphaTheRdoPassLeavesAlone()
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(25, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Bc7, format);
            Assert.AreEqual(16, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsTrue(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsFalse(format.supportsBc1Rdo);
        }

        [TestCase(0)]
        [TestCase(4)]
        [TestCase(24)]
        [TestCase(46)] // ETC2_RGBA1
        [TestCase(49)] // ASTC_5x5: the block map counts 4x4 blocks, so larger footprints wait for their own work.
        [TestCase(50)] // ASTC_6x6
        [TestCase(51)] // ASTC_8x8
        [TestCase(54)] // ASTC_RGBA_4x4, an obsolete value Unity keeps
        [TestCase(66)] // ASTC_HDR_4x4
        public void TryOf_AFormatNoStreamHolds_IsFalse(int textureFormat)
        {
            Assert.IsFalse(FrameVideoBlockFormat.TryOf(textureFormat, out FrameVideoBlockFormat _));
            Assert.AreEqual(0, FrameVideoStreamFormat.BlockSizeOf(textureFormat));
        }

        [Test]
        public void EmptyBlock_Bc1_IsEightZeroBytes_AndBc7_IsMode6TransparentBlack()
        {
            // The constants every baked stream already stores, so they must never change.
            CollectionAssert.AreEqual(new byte[8], FrameVideoBlockFormat.Bc1.EmptyBlock());
            CollectionAssert.AreEqual(new byte[] { 0x40, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, FrameVideoBlockFormat.Bc7.EmptyBlock());
        }

        [Test]
        public void EmptyBlock_IsANewArrayEachTime()
        {
            byte[] first = FrameVideoBlockFormat.Bc1.EmptyBlock();
            first[0] = 9;

            Assert.AreEqual(0, FrameVideoBlockFormat.Bc1.EmptyBlock()[0]);
        }

        [Test]
        public void BlockSizeOf_FollowsTheFormats()
        {
            Assert.AreEqual(8, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Bc1TextureFormat));
            Assert.AreEqual(16, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Bc7TextureFormat));
            Assert.AreEqual(8, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Etc2RgbTextureFormat));
            Assert.AreEqual(16, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Etc2RgbaTextureFormat));
            Assert.AreEqual(16, FrameVideoStreamFormat.BlockSizeOf(FrameVideoStreamFormat.Astc4x4TextureFormat));
        }

        [Test]
        public void TryOf_Etc2Rgb_IsAnOpaque8ByteFormatWithoutRdo()
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(45, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Etc2Rgb, format);
            Assert.AreEqual(8, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsFalse(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsFalse(format.supportsBc1Rdo);
        }

        [Test]
        public void TryOf_Etc2Rgba_IsA16ByteFormatWithAlpha()
        {
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(47, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Etc2Rgba, format);
            Assert.AreEqual(16, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsTrue(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsFalse(format.supportsBc1Rdo);
        }

        [Test]
        public void TryOf_Astc4x4_IsTheEntryWithAlpha()
        {
            // The texture format can't say whether the video has alpha, and a stream records its own empty block, so the alpha entry stands for both.
            Assert.IsTrue(FrameVideoBlockFormat.TryOf(48, out FrameVideoBlockFormat format));

            Assert.AreEqual(FrameVideoBlockFormat.Astc(4, true), format);
            Assert.AreEqual(16, format.blockBytes);
            Assert.AreEqual(4, format.blockWidth);
            Assert.AreEqual(4, format.blockHeight);
            Assert.IsTrue(format.hasAlpha);
            Assert.IsFalse(format.isHdr);
            Assert.IsFalse(format.supportsBc1Rdo);
        }

        [TestCase(4, 48)]
        [TestCase(5, 49)]
        [TestCase(6, 50)]
        [TestCase(8, 51)]
        public void Astc_EachFootprint_Is16BytesPerBlockOfThatSize(int size, int textureFormat)
        {
            FrameVideoBlockFormat format = FrameVideoBlockFormat.Astc(size, false);

            Assert.AreEqual(textureFormat, format.textureFormat);
            Assert.AreEqual(16, format.blockBytes);
            Assert.AreEqual(size, format.blockWidth);
            Assert.AreEqual(size, format.blockHeight);
            Assert.AreEqual($"ASTC {size}x{size}", format.name);
        }

        [TestCase(3)]
        [TestCase(10)]
        public void Astc_AFootprintAStreamWontHold_Throws(int size)
        {
            Assert.Throws<System.ArgumentOutOfRangeException>(() => FrameVideoBlockFormat.Astc(size, false));
        }

        [Test]
        public void Astc_OpaqueAndAlpha_AreEqual_ButDifferInAlphaAndEmptyBlock()
        {
            FrameVideoBlockFormat opaque = FrameVideoBlockFormat.Astc(6, false);
            FrameVideoBlockFormat alpha = FrameVideoBlockFormat.Astc(6, true);

            Assert.AreEqual(opaque, alpha);
            Assert.AreEqual(opaque.blockBytes, alpha.blockBytes);
            Assert.AreEqual(opaque.blockWidth, alpha.blockWidth);
            Assert.IsFalse(opaque.hasAlpha);
            Assert.IsTrue(alpha.hasAlpha);
            CollectionAssert.AreNotEqual(opaque.EmptyBlock(), alpha.EmptyBlock());
        }

        [Test]
        public void EmptyBlock_Etc2Rgb_IsIndividualModeMinusEight()
        {
            // Base colors 0, table 0, and index 11 in every pixel, which is -8, clamped to 0.
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF }, FrameVideoBlockFormat.Etc2Rgb.EmptyBlock());
        }

        [Test]
        public void EmptyBlock_Etc2Rgba_IsZeroAlphaThenBlack()
        {
            // EAC base 0, multiplier 1, table 0, index 0 in every pixel, which is -3, clamped to 0. Then the ETC2 RGB black block.
            byte[] expected = { 0, 0x10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF };

            CollectionAssert.AreEqual(expected, FrameVideoBlockFormat.Etc2Rgba.EmptyBlock());
        }

        [Test]
        public void EmptyBlock_AstcOpaque_IsVoidExtentOpaqueBlack()
        {
            byte[] expected = { 0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF };

            CollectionAssert.AreEqual(expected, FrameVideoBlockFormat.Astc(4, false).EmptyBlock());
        }

        [Test]
        public void EmptyBlock_AstcAlpha_IsVoidExtentTransparentBlack()
        {
            byte[] expected = { 0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0 };

            CollectionAssert.AreEqual(expected, FrameVideoBlockFormat.Astc(4, true).EmptyBlock());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EmptyBlock_Astc_IsTheSameForEveryFootprint(bool hasAlpha)
        {
            byte[] fourByFour = FrameVideoBlockFormat.Astc(4, hasAlpha).EmptyBlock();

            foreach (int size in new[] { 5, 6, 8 })
                CollectionAssert.AreEqual(fourByFour, FrameVideoBlockFormat.Astc(size, hasAlpha).EmptyBlock(), $"ASTC {size}x{size}");
        }

        [Test]
        public void EmptyBlock_Astc_IsAnLdrVoidExtent()
        {
            byte[] block = FrameVideoBlockFormat.Astc(4, false).EmptyBlock();
            int low = block[0] | block[1] << 8;

            Assert.AreEqual(0x1FC, low & 0x1FF, "bits 0 to 8 mark a void-extent block");
            Assert.AreEqual(0, low >> 9 & 1, "bit 9 is 0 for LDR");
            Assert.AreEqual(3, low >> 10 & 3, "bits 10 and 11 are reserved 1s");
        }
    }
}
