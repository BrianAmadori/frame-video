using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FfmpegArgumentsTests
    {
        const FfmpegArguments.CommandLineRules Windows = FfmpegArguments.CommandLineRules.Windows;
        const FfmpegArguments.CommandLineRules Unix = FfmpegArguments.CommandLineRules.Unix;

        [Test]
        public void Decode_ScalesToTheFrameSizeAtTheRateAndFlipsRowsBottomUp()
        {
            // in.mp4 at 30 fps and 960x540 decodes its first video stream with fps, scale and vflip, to raw RGBA on standard output.
            string arguments = FfmpegArguments.Decode("in.mp4", "30", 960, 540, null, Windows);

            Assert.AreEqual("-v error -nostdin -i in.mp4 -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_SourcePathWithSpaces_IsQuoted()
        {
            string arguments = FfmpegArguments.Decode("My Clips/in 1.mp4", "30", 960, 540, null, Windows);

            Assert.AreEqual("-v error -nostdin -i \"My Clips/in 1.mp4\" -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_WithDecoder_NamesItBeforeTheInputAndKeepsAFractionalRate()
        {
            string arguments = FfmpegArguments.Decode("alpha.webm", "30000/1001", 64, 32, "libvpx-vp9", Windows);

            Assert.AreEqual("-v error -nostdin -c:v libvpx-vp9 -i alpha.webm -map 0:v:0 -vf fps=30000/1001,scale=64:32,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_OnUnix_AlwaysQuotesThePathAndEscapesShellCharacters()
        {
            // Bob's clips/in $1.mp4: the apostrophe is literal inside double quotes, and the dollar sign gets a backslash.
            string arguments = FfmpegArguments.Decode("Bob's clips/in $1.mp4", "30", 960, 540, null, Unix);

            Assert.AreEqual("-v error -nostdin -i \"Bob's clips/in \\$1.mp4\" -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Probe_AsksForTheFirstVideoStreamAndTheFormatAsJson()
        {
            string arguments = FfmpegArguments.Probe("C:\\My Clips\\in.mp4", Windows);

            Assert.AreEqual("-v error -select_streams v:0 -show_streams -show_format -of json \"C:\\My Clips\\in.mp4\"", arguments);
        }

        [Test]
        public void Quote_OnWindows_EscapesQuotesAndTheBackslashesBeforeThem()
        {
            Assert.AreEqual("in.mp4", FfmpegArguments.Quote("in.mp4", Windows));
            Assert.AreEqual("\"a\\\"b c\"", FfmpegArguments.Quote("a\"b c", Windows));
            Assert.AreEqual("\"C:\\My Dir\\\\\"", FfmpegArguments.Quote("C:\\My Dir\\", Windows));
            Assert.AreEqual("\"\"", FfmpegArguments.Quote("", Windows));
        }

        [Test]
        public void Quote_OnUnix_EscapesQuoteBackslashDollarAndBacktick()
        {
            // a"b\c$d`e becomes "a\"b\\c\$d\`e", and a plain name is still quoted.
            Assert.AreEqual("\"in.mp4\"", FfmpegArguments.Quote("in.mp4", Unix));
            Assert.AreEqual("\"a\\\"b\\\\c\\$d\\`e\"", FfmpegArguments.Quote("a\"b\\c$d`e", Unix));
            Assert.AreEqual("\"it's\"", FfmpegArguments.Quote("it's", Unix));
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
