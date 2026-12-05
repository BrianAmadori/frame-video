using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FfmpegArgumentsTests
    {
        [Test]
        public void Decode_ScalesToTheFrameSizeAtTheRateAndFlipsRowsBottomUp()
        {
            // in.mp4 at 30 fps and 960x540 decodes with fps, scale and vflip, to raw RGBA on standard output.
            string arguments = FfmpegArguments.Decode("in.mp4", "30", 960, 540, null);

            Assert.AreEqual("-v error -nostdin -i in.mp4 -an -sn -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_SourcePathWithSpaces_IsQuoted()
        {
            string arguments = FfmpegArguments.Decode("My Clips/in 1.mp4", "30", 960, 540, null);

            Assert.AreEqual("-v error -nostdin -i \"My Clips/in 1.mp4\" -an -sn -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_WithDecoder_NamesItBeforeTheInputAndKeepsAFractionalRate()
        {
            string arguments = FfmpegArguments.Decode("alpha.webm", "30000/1001", 64, 32, "libvpx-vp9");

            Assert.AreEqual("-v error -nostdin -c:v libvpx-vp9 -i alpha.webm -an -sn -vf fps=30000/1001,scale=64:32,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Probe_AsksForTheFirstVideoStreamAndTheFormatAsJson()
        {
            string arguments = FfmpegArguments.Probe("C:\\My Clips\\in.mp4");

            Assert.AreEqual("-v error -select_streams v:0 -show_streams -show_format -of json \"C:\\My Clips\\in.mp4\"", arguments);
        }

        [Test]
        public void Quote_EscapesQuotesAndTheBackslashesBeforeThem()
        {
            Assert.AreEqual("in.mp4", FfmpegArguments.Quote("in.mp4"));
            Assert.AreEqual("\"a\\\"b c\"", FfmpegArguments.Quote("a\"b c"));
            Assert.AreEqual("\"C:\\My Dir\\\\\"", FfmpegArguments.Quote("C:\\My Dir\\"));
            Assert.AreEqual("\"\"", FfmpegArguments.Quote(""));
        }

        [Test]
        [SetCulture("de-DE")]
        public void FormatFrameRate_WritesADotForDecimalsInAnyCulture()
        {
            Assert.AreEqual("12.5", FfmpegArguments.FormatFrameRate(12.5f));
            Assert.AreEqual("30", FfmpegArguments.FormatFrameRate(30f));
        }
    }
}
