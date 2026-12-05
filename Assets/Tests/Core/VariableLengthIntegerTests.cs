using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class VariableLengthIntegerTests
    {
        [TestCase(4, new byte[] { 0x04 })]
        [TestCase(300, new byte[] { 0xAC, 0x02 })]
        public void Write_SplitsTheValueIntoSevenBitGroupsLowFirst(int value, byte[] expected)
        {
            // 300 = 0b10_0101100: the low 7 bits 0x2C with the continue bit make 0xAC, then 0x02.
            using (MemoryStream output = new MemoryStream())
            {
                int size = VariableLengthInteger.Write(value, output);

                Assert.AreEqual(expected.Length, size);
                CollectionAssert.AreEqual(expected, output.ToArray());
            }
        }

        [TestCase(new byte[] { 0x04 }, 4)]
        [TestCase(new byte[] { 0xAC, 0x02 }, 300)]
        public void Read_ReturnsTheValueAndMovesPastIt(byte[] data, int expected)
        {
            int offset = 0;

            int value = VariableLengthInteger.Read(data, ref offset, data.Length);

            Assert.AreEqual(expected, value);
            Assert.AreEqual(data.Length, offset);
        }

        [Test]
        public void Read_RejectsAValueAboveIntMaxValue()
        {
            // Four full bytes then 0x08 sets bit 31, one past int.MaxValue.
            byte[] data = { 0xFF, 0xFF, 0xFF, 0xFF, 0x08 };
            int offset = 0;

            Assert.Throws<InvalidDataException>(() => VariableLengthInteger.Read(data, ref offset, data.Length));
        }
    }
}
