using System;
using System.Globalization;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class SrgbCubeTests
    {
        [Test]
        public void Encode_FollowsTheStraightSegmentUpTo0Point0031308()
        {
            // 12.92 x 0.002 = 0.02584. The two segments meet at 0.0031308: 12.92 x 0.0031308 = 0.04045.
            Assert.AreEqual(0, SrgbCube.Encode(0), 1e-12);
            Assert.AreEqual(0.02584, SrgbCube.Encode(0.002), 1e-9);
            Assert.AreEqual(0.04045, SrgbCube.Encode(0.0031308), 1e-6);
        }

        [Test]
        public void Encode_FollowsThePowerCurveAbove()
        {
            // 0.5^(1/2.4) = 0.749154, x 1.055 = 0.790357, - 0.055 = 0.735357, which is 187.5 of 255, so 188.
            // 0.25^(1/2.4) = 0.561231, x 1.055 = 0.592099, - 0.055 = 0.537099, which is 136.96 of 255, so 137.
            Assert.AreEqual(0.735357, SrgbCube.Encode(0.5), 1e-5);
            Assert.AreEqual(0.537099, SrgbCube.Encode(0.25), 1e-5);
            Assert.AreEqual(1, SrgbCube.Encode(1), 1e-12);
            Assert.AreEqual(188, Math.Round(SrgbCube.Encode(0.5) * 255));
            Assert.AreEqual(137, Math.Round(SrgbCube.Encode(0.25) * 255));
        }

        [Test]
        public void Text_IsASizeLineThen4096LinesFrom0To1()
        {
            string[] lines = SrgbCube.Text().Split('\n');

            // The text ends with a newline, which leaves one empty entry after the last line.
            Assert.AreEqual(4098, lines.Length);
            Assert.AreEqual("", lines[4097]);
            Assert.AreEqual("LUT_1D_SIZE 4096", lines[0]);
            Assert.AreEqual("0.0000000 0.0000000 0.0000000", lines[1]);
            Assert.AreEqual("1.0000000 1.0000000 1.0000000", lines[4096]);
        }

        [Test]
        public void Text_Entry8_IsOnTheStraightSegment()
        {
            // Entry 8 is input 8 / 4095 = 0.0019536, below 0.0031308: 12.92 x 8 / 4095 = 0.0252405.
            Assert.AreEqual("0.0252405 0.0252405 0.0252405", SrgbCube.Text().Split('\n')[9]);
        }

        [Test]
        public void Text_WritesADotForDecimalsInAnyCulture()
        {
            // Set here rather than with [SetCulture], which Unity's test runner doesn't apply to the thread the test runs on.
            CultureInfo culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            try
            {
                Assert.AreEqual("0,5", 0.5.ToString(CultureInfo.CurrentCulture), "the culture writes a comma for decimals");
                Assert.AreEqual("0.0252405 0.0252405 0.0252405", SrgbCube.Text().Split('\n')[9]);
                StringAssert.DoesNotContain(",", SrgbCube.Text());
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }
    }
}
