using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FfmpegArgumentsTests
    {
        const FfmpegArguments.CommandLineRules Windows = FfmpegArguments.CommandLineRules.Windows;
        const FfmpegArguments.CommandLineRules Unix = FfmpegArguments.CommandLineRules.Unix;
        static readonly int[] NoDrops = new int[0];

        [Test]
        public void Decode_ScalesToTheFrameSizeAtTheRateAndFlipsRowsBottomUp()
        {
            // in.mp4 at 30 fps and 960x540 decodes its first video stream with fps, scale and vflip, to raw RGBA on standard output.
            string arguments = FfmpegArguments.Decode("in.mp4", "30", 960, 540, null, null, Windows);

            Assert.AreEqual("-v error -nostdin -i in.mp4 -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_SourcePathWithSpaces_IsQuoted()
        {
            string arguments = FfmpegArguments.Decode("My Clips/in 1.mp4", "30", 960, 540, null, null, Windows);

            Assert.AreEqual("-v error -nostdin -i \"My Clips/in 1.mp4\" -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_WithDecoder_NamesItBeforeTheInputAndKeepsAFractionalRate()
        {
            string arguments = FfmpegArguments.Decode("alpha.webm", "30000/1001", 64, 32, "libvpx-vp9", null, Windows);

            Assert.AreEqual("-v error -nostdin -c:v libvpx-vp9 -i alpha.webm -map 0:v:0 -vf fps=30000/1001,scale=64:32,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_OnUnix_AlwaysQuotesThePathAndEscapesShellCharacters()
        {
            // Bob's clips/in $1.mp4: the apostrophe is literal inside double quotes, and the dollar sign gets a backslash.
            string arguments = FfmpegArguments.Decode("Bob's clips/in $1.mp4", "30", 960, 540, null, null, Unix);

            Assert.AreEqual("-v error -nostdin -i \"Bob's clips/in \\$1.mp4\" -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void Decode_ToANamedPipe_WritesStraightThroughAndOverwrites()
        {
            string arguments = FfmpegArguments.Decode("in.mp4", "30", 960, 540, null, @"\\.\pipe\FrameVideo-1", Windows);

            Assert.AreEqual(@"-v error -nostdin -i in.mp4 -map 0:v:0 -vf fps=30,scale=960:540,vflip -f rawvideo -pix_fmt rgba -avioflags direct -y \\.\pipe\FrameVideo-1", arguments);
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
        public void EncodeImages_Opaque_WritesH264In420WithBt601TagsAndProgress()
        {
            string arguments = FfmpegArguments.EncodeImages("T/%06d.png", 1136, 768, "30", 12, false, NoDrops, "Ember/Images.mp4", Windows);

            Assert.AreEqual(
                "-v error -nostdin -y -progress pipe:1 -framerate 30 -start_number 0 -i T/%06d.png"
                + " -vf scale=out_color_matrix=bt601:out_range=tv,format=yuv420p"
                + " -c:v libx264 -preset slow -crf 12"
                + " -colorspace smpte170m -color_primaries smpte170m -color_trc smpte170m -color_range tv"
                + " -movflags +faststart Ember/Images.mp4",
                arguments);
        }

        [Test]
        public void EncodeImages_WithAlpha_WritesVp9WithAlphaAtTheMatchingCrf()
        {
            // CRF 12 of H.264's 51 is 12 * 63 / 51 = 14.8, so VP9 gets CRF 15 of its 63.
            string arguments = FfmpegArguments.EncodeImages("T/%06d.png", 64, 64, "30", 12, true, NoDrops, "Smoke/Images.webm", Windows);

            Assert.AreEqual(
                "-v error -nostdin -y -progress pipe:1 -framerate 30 -start_number 0 -i T/%06d.png"
                + " -vf scale=out_color_matrix=bt601:out_range=tv,format=yuva420p"
                + " -c:v libvpx-vp9 -crf 15 -b:v 0 -row-mt 1 -auto-alt-ref 0"
                + " -colorspace smpte170m -color_primaries smpte170m -color_trc smpte170m -color_range tv"
                + " Smoke/Images.webm",
                arguments);
        }

        [Test]
        public void EncodeImages_OddWidth_PadsOneColumnThatRepeatsTheEdge()
        {
            string arguments = FfmpegArguments.EncodeImages("T/%06d.png", 1135, 768, "30", 12, false, NoDrops, "Ember/Images.mp4", Windows);

            StringAssert.Contains(" -vf pad=1136:768:0:0,fillborders=right=1:bottom=0:mode=smear,scale=out_color_matrix=bt601:out_range=tv,format=yuv420p ", arguments);
        }

        [Test]
        public void EncodeImages_DroppedFrames_SelectsTheRestFirstAndKeepsTheirTimes()
        {
            int[] dropped = { 1, 6 };
            string arguments = FfmpegArguments.EncodeImages("T/%06d.png", 1136, 768, "30", 12, false, dropped, "Ember/Images.mp4", Windows);

            Assert.AreEqual(
                "-v error -nostdin -y -progress pipe:1 -framerate 30 -start_number 0 -i T/%06d.png"
                + " -vf select='not(eq(n\\,1)+eq(n\\,6))',scale=out_color_matrix=bt601:out_range=tv,format=yuv420p -fps_mode vfr"
                + " -c:v libx264 -preset slow -crf 12"
                + " -colorspace smpte170m -color_primaries smpte170m -color_trc smpte170m -color_range tv"
                + " -movflags +faststart Ember/Images.mp4",
                arguments);
        }

        [Test]
        public void EncodeImages_DroppedFramesOnUnix_EscapesTheFilterBackslashes()
        {
            // Mono splits the arguments again without a shell, which gives ffmpeg the filter with one backslash before each comma.
            int[] dropped = { 1, 6 };
            string arguments = FfmpegArguments.EncodeImages("T/%06d.png", 1136, 768, "30", 12, false, dropped, "Ember/Images.mp4", Unix);

            StringAssert.Contains(" -vf \"select='not(eq(n\\\\,1)+eq(n\\\\,6))',scale=out_color_matrix=bt601:out_range=tv,format=yuv420p\" -fps_mode vfr ", arguments);
        }

        [Test]
        public void EncodeImages_DroppedFramesAndOddWidth_SelectsBeforeThePad()
        {
            int[] dropped = { 1, 6 };
            string arguments = FfmpegArguments.EncodeImages("T/%06d.png", 1135, 768, "30", 12, false, dropped, "Ember/Images.mp4", Windows);

            StringAssert.Contains(" -vf select='not(eq(n\\,1)+eq(n\\,6))',pad=1136:768:0:0,", arguments);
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
