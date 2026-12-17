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
        public void LinearToSrgbFilters_Opaque_ReachesFloatRgbaThroughZscaleThenExposesAndAppliesTheCurve()
        {
            LinearToSrgb step = new LinearToSrgb { exposure = -1 };

            Assert.AreEqual("zscale,format=gbrapf32le,exposure=exposure=-1:black=0,lut1d=file=srgb.cube:interp=linear", FfmpegArguments.LinearToSrgbFilters(step));
        }

        [Test]
        public void LinearToSrgbFilters_WithAlpha_UnpremultipliesBeforeTheExposure()
        {
            LinearToSrgb step = new LinearToSrgb { exposure = -1, unpremultiplies = true };

            Assert.AreEqual("zscale,format=gbrapf32le,unpremultiply=inplace=1,exposure=exposure=-1:black=0,lut1d=file=srgb.cube:interp=linear",
                            FfmpegArguments.LinearToSrgbFilters(step));
        }

        [Test]
        public void LinearToSrgbFilters_WritesTheExposureWithADotAndAtMostThreeDecimals()
        {
            // 1.25 stays 1.25 under a culture that writes 1,25. 0.1234 rounds to 0.123. 0 is 0.
            // The culture is set here rather than with [SetCulture], which Unity's test runner doesn't apply to the test's thread.
            System.Globalization.CultureInfo culture = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

            try
            {
                StringAssert.Contains("exposure=exposure=1.25:", FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb { exposure = 1.25f }));
                StringAssert.Contains("exposure=exposure=0.123:", FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb { exposure = 0.1234f }));
                StringAssert.Contains("exposure=exposure=0:", FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb()));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = culture;
            }
        }

        [Test]
        public void LinearToSrgbFilters_ExposureBeyond3Stops_ChainsFiltersOfAtMost3()
        {
            // ffmpeg's exposure filter takes -3 to 3. -5.14 is -3 then -2.14, 8 is 3, 3 and 2, and exactly -3 or 3 stays one filter.
            Assert.AreEqual("zscale,format=gbrapf32le,exposure=exposure=-3:black=0,exposure=exposure=-2.14:black=0,lut1d=file=srgb.cube:interp=linear",
                            FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb { exposure = -5.14f }));
            Assert.AreEqual("zscale,format=gbrapf32le,exposure=exposure=3:black=0,exposure=exposure=3:black=0,exposure=exposure=2:black=0,lut1d=file=srgb.cube:interp=linear",
                            FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb { exposure = 8 }));
            Assert.AreEqual("zscale,format=gbrapf32le,exposure=exposure=-3:black=0,exposure=exposure=-3:black=0,lut1d=file=srgb.cube:interp=linear",
                            FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb { exposure = -6 }));
            Assert.AreEqual("zscale,format=gbrapf32le,exposure=exposure=-3:black=0,lut1d=file=srgb.cube:interp=linear",
                            FfmpegArguments.LinearToSrgbFilters(new LinearToSrgb { exposure = -3 }));
        }

        [Test]
        public void EncodeImages_WithAColorStep_PutsItBeforeTheScaleToYuv()
        {
            string arguments = FfmpegArguments.EncodeImages("T/%06d.exr", 1136, 768, "30", 12, false, NoDrops, new LinearToSrgb { exposure = -1 }, "Fire/Images.mp4", Windows);

            Assert.AreEqual(
                "-v error -nostdin -y -progress pipe:1 -framerate 30 -start_number 0 -i T/%06d.exr"
                + " -vf zscale,format=gbrapf32le,exposure=exposure=-1:black=0,lut1d=file=srgb.cube:interp=linear,scale=out_color_matrix=bt601:out_range=tv,format=yuv420p"
                + " -c:v libx264 -preset slow -crf 12"
                + " -colorspace smpte170m -color_primaries smpte170m -color_trc smpte170m -color_range tv"
                + " -movflags +faststart Fire/Images.mp4",
                arguments);
        }

        [Test]
        public void EncodeImages_DroppedFramesOddWidthAndAColorStep_SelectsThenColorsThenPads()
        {
            // select counts the images as numbered, so it comes first. The pad then repeats sRGB pixels, not linear ones.
            int[] dropped = { 1, 6 };
            LinearToSrgb color = new LinearToSrgb { exposure = -1, unpremultiplies = true };
            string arguments = FfmpegArguments.EncodeImages("T/%06d.exr", 1135, 768, "30", 12, true, dropped, color, "Fire/Images.webm", Windows);

            StringAssert.Contains(
                " -vf select='not(eq(n\\,1)+eq(n\\,6))',zscale,format=gbrapf32le,unpremultiply=inplace=1,exposure=exposure=-1:black=0,lut1d=file=srgb.cube:interp=linear,"
                + "pad=1136:768:0:0,fillborders=right=1:bottom=0:mode=smear,scale=out_color_matrix=bt601:out_range=tv,format=yuva420p -fps_mode vfr ",
                arguments);
        }

        [Test]
        public void EncodeImages_NullColorStep_MatchesTheOverloadWithout([Values(false, true)] bool hasAlpha, [Values(1135, 1136)] int width)
        {
            int[] dropped = { 1, 6 };
            string without = FfmpegArguments.EncodeImages("T/%06d.png", width, 768, "30", 12, hasAlpha, dropped, "Ember/Images.mp4", Windows);
            string withNull = FfmpegArguments.EncodeImages("T/%06d.png", width, 768, "30", 12, hasAlpha, dropped, null, "Ember/Images.mp4", Windows);

            Assert.AreEqual(without, withNull);
            StringAssert.DoesNotContain("zscale", withNull);
            StringAssert.DoesNotContain("exposure", withNull);
            StringAssert.DoesNotContain("lut1d", withNull);
            StringAssert.DoesNotContain("gbrapf32le", withNull);
        }

        [Test]
        public void EncodeImages_WithAColorStepOnUnix_QuotesTheFiltersAndLeavesTheTableNameAlone()
        {
            LinearToSrgb color = new LinearToSrgb { exposure = -1 };
            string arguments = FfmpegArguments.EncodeImages("T/%06d.exr", 1136, 768, "30", 12, false, NoDrops, color, "Fire/Images.mp4", Unix);

            StringAssert.Contains(" -vf \"zscale,format=gbrapf32le,exposure=exposure=-1:black=0,lut1d=file=srgb.cube:interp=linear,scale=out_color_matrix=bt601:out_range=tv,format=yuv420p\" ", arguments);
        }

        [Test]
        public void DecodeImages_ReadsTheListThroughConcatAndWritesOneRgbaFramePerImageBottomRowFirst()
        {
            string arguments = FfmpegArguments.DecodeImages("T/images.ffconcat", null, null, Windows);

            Assert.AreEqual("-v error -nostdin -f concat -safe 0 -i T/images.ffconcat -vf vflip -fps_mode passthrough -f rawvideo -pix_fmt rgba -", arguments);
        }

        [Test]
        public void DecodeImages_WithAColorStepToANamedPipe_ColorsBeforeTheFlipAndWritesStraightThrough()
        {
            string arguments = FfmpegArguments.DecodeImages("T/images.ffconcat", new LinearToSrgb { exposure = 2 }, @"\\.\pipe\FrameVideo-1", Windows);

            Assert.AreEqual(
                "-v error -nostdin -f concat -safe 0 -i T/images.ffconcat"
                + " -vf zscale,format=gbrapf32le,exposure=exposure=2:black=0,lut1d=file=srgb.cube:interp=linear,vflip"
                + @" -fps_mode passthrough -f rawvideo -pix_fmt rgba -avioflags direct -y \\.\pipe\FrameVideo-1",
                arguments);
        }

        [Test]
        public void ConcatList_WritesAQuotedFileLineAndADurationPerImageInOrder()
        {
            Assert.AreEqual("ffconcat version 1.0\nfile 'C:/A/b.exr'\nduration 1\nfile 'C:/A/c.exr'\nduration 1\n", FfmpegArguments.ConcatList(new[] { "C:/A/b.exr", "C:/A/c.exr" }));
        }

        [Test]
        public void ConcatList_PathWithAnApostrophe_ClosesTheQuoteAroundAnEscapedOne()
        {
            // It's becomes 'It'\''s': the quote ends, an escaped ' follows, and a new quote starts.
            Assert.AreEqual("ffconcat version 1.0\nfile 'C:/It'\\''s/a.exr'\nduration 1\n", FfmpegArguments.ConcatList(new[] { "C:/It's/a.exr" }));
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
