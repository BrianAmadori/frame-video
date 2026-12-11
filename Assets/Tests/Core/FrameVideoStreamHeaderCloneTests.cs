using System;
using System.Reflection;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoStreamHeaderCloneTests
    {
        [Test]
        public void Clone_CopiesEveryField_AndGivesEachArrayItsOwnCopy()
        {
            FrameVideoStreamHeader source = new FrameVideoStreamHeader
            {
                version = 5,
                width = 16,
                height = 8,
                contentWidth = 15,
                contentHeight = 7,
                frameCount = 3,
                framesPerSecond = 12.5f,
                textureFormat = FrameVideoStreamFormat.Bc7TextureFormat,
                blockSize = 16,
                compression = FrameVideoStreamFormat.CompressionLz4,
                emptyBlock = FrameVideoBlockFormat.Bc7.EmptyBlock(),
                frameOffsets = new long[] { 0, 40, 40 },
                packedFrameSizes = new[] { 40, 30, 30 },
                frameSizes = new[] { 50, 31, 31 },
                frameDataStart = 123,
                motionFlags = FrameVideoStreamFormat.MotionFlagHasMotion,
                motionInterval = 2,
                motionBlockSize = 8,
                motionSearchRange = 32,
                motionSourceFrameCount = 5,
                motionDataStart = 456,
                motionOffsets = new long[] { 0, 5 },
                motionPackedSizes = new[] { 5, 0 },
            };

            FrameVideoStreamHeader copy = source.Clone();

            // Every field, by reflection, so a field added to the header later is checked too.
            foreach (FieldInfo field in typeof(FrameVideoStreamHeader).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                object expected = field.GetValue(source);
                object actual = field.GetValue(copy);

                if (expected is Array array)
                {
                    Assert.AreNotSame(array, actual, $"{field.Name} shares its array");
                    CollectionAssert.AreEqual(array, (Array)actual, field.Name);
                }
                else
                {
                    Assert.AreEqual(expected, actual, field.Name);
                }
            }

            copy.frameOffsets[1] = 99;
            copy.emptyBlock[0] = 7;
            Assert.AreEqual(40, source.frameOffsets[1]);
            Assert.AreEqual(0x40, source.emptyBlock[0]);
        }
    }
}
