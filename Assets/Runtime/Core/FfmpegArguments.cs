using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Builds the command lines the bake passes to ffprobe and ffmpeg.
    /// </summary>
    public static class FfmpegArguments
    {
        /// <summary>
        /// How a process start splits a command line into arguments, which decides how a path is quoted.
        /// </summary>
        public enum CommandLineRules
        {
            /// <summary>Windows: backslashes escape only before a double quote.</summary>
            Windows,

            /// <summary>Mono on macOS and Linux: shell rules, where a backslash escapes a double quote, a backslash, a dollar sign or a backtick.</summary>
            Unix,
        }

        /// <summary>The command-line rules of the machine this code runs on.</summary>
        public static CommandLineRules HostRules
        {
            get
            {
                if (Path.DirectorySeparatorChar == '\\')
                    return CommandLineRules.Windows;

                return CommandLineRules.Unix;
            }
        }

        /// <summary>
        /// Returns the ffprobe arguments that print, as JSON, the first video stream of <paramref name="sourcePath"/>
        /// and the container's duration.
        /// </summary>
        public static string Probe(string sourcePath, CommandLineRules rules)
        {
            return $"-v error -select_streams v:0 -show_streams -show_format -of json {Quote(sourcePath, rules)}";
        }

        /// <summary>
        /// Returns the ffmpeg arguments that decode the first video stream of <paramref name="sourcePath"/>, the one
        /// <see cref="Probe"/> describes, and write raw RGBA frames to standard output or to <paramref name="outputPath"/>:
        /// <paramref name="frameRate"/> frames per second, each <paramref name="width"/> x <paramref name="height"/> pixels,
        /// with the bottom row first, as Unity orders a texture's rows.
        /// </summary>
        /// <param name="sourcePath">The video file to decode.</param>
        /// <param name="frameRate">The output frame rate as ffmpeg reads it: a number such as 30 or 12.5, or a fraction such as 30000/1001.</param>
        /// <param name="width">The output frame width in pixels.</param>
        /// <param name="height">The output frame height in pixels.</param>
        /// <param name="decoder">The decoder to read the source with, such as libvpx-vp9 for a VP9 video with alpha, or null for ffmpeg's default.</param>
        /// <param name="outputPath">
        /// Where the frames go, such as a named pipe, which ffmpeg writes to whole frames at a time and overwrites. Null for standard output.
        /// </param>
        /// <param name="rules">The command-line rules to quote the paths by.</param>
        public static string Decode(string sourcePath, string frameRate, int width, int height, string decoder, string outputPath, CommandLineRules rules)
        {
            // ffmpeg writes rows top-down. vflip turns them bottom-up, as Unity's texture data expects.
            StringBuilder arguments = new StringBuilder("-v error -nostdin ");

            if (!string.IsNullOrEmpty(decoder))
                arguments.Append("-c:v ").Append(decoder).Append(' ');

            arguments.Append("-i ").Append(Quote(sourcePath, rules));
            arguments.Append(" -map 0:v:0");
            arguments.Append(" -vf fps=").Append(frameRate).Append(",scale=").Append(width).Append(':').Append(height).Append(",vflip");
            arguments.Append(" -f rawvideo -pix_fmt rgba");

            if (outputPath == null)
            {
                arguments.Append(" -");
                return arguments.ToString();
            }

            // Writing straight through, without ffmpeg's own 32 KB output buffer, lets each frame reach the reader in large pieces.
            arguments.Append(" -avioflags direct -y ").Append(Quote(outputPath, rules));
            return arguments.ToString();
        }

        /// <summary>
        /// The color tags of an encoded video: BT.601 with limited range, the matrix ffmpeg assumes for an untagged video,
        /// so a decoder that ignores the tags still turns it back into the same RGB.
        /// </summary>
        const string ColorTags = "-colorspace smpte170m -color_primaries smpte170m -color_trc smpte170m -color_range tv";

        /// <summary>The highest CRF H.264 takes, and the quality scale <see cref="EncodeImages"/> reads.</summary>
        public const int MaxQuality = 51;

        /// <summary>The highest CRF VP9 takes.</summary>
        const int MaxVp9Quality = 63;

        /// <summary>
        /// Returns the ffmpeg arguments that encode a numbered image sequence into one video, and report progress on standard output.
        /// An opaque sequence becomes H.264 in 4:2:0. A sequence with alpha becomes VP9 with alpha, which only a .webm holds.
        /// An odd width or height grows by one column or row at the right or the bottom, since 4:2:0 needs even sizes.
        /// The added pixels repeat the edge next to them, so the padding blends into the picture.
        /// The frames in <paramref name="droppedFrames"/> are left out, and every other frame keeps its time, so a decode at
        /// <paramref name="frameRate"/> shows the frame before each dropped one again, an exact copy.
        /// </summary>
        /// <param name="inputPattern">The images, numbered from 0 with six digits, such as C:/Temp/%06d.png.</param>
        /// <param name="width">The images' width in pixels.</param>
        /// <param name="height">The images' height in pixels.</param>
        /// <param name="frameRate">The frame rate as ffmpeg reads it, such as 30 or 30000/1001.</param>
        /// <param name="quality">The H.264 CRF, from 0 (lossless) to 51. VP9 gets the same point on its own 0 to 63 scale.</param>
        /// <param name="hasAlpha">True to keep the images' alpha.</param>
        /// <param name="droppedFrames">The numbers of the images to leave out, in rising order, each repeating the image before it. Never the last image.</param>
        /// <param name="outputPath">The video file to write: an .mp4 for opaque images, a .webm for images with alpha.</param>
        /// <param name="rules">The command-line rules to quote the paths by.</param>
        public static string EncodeImages(string inputPattern, int width, int height, string frameRate, int quality, bool hasAlpha, IReadOnlyList<int> droppedFrames, string outputPath, CommandLineRules rules)
        {
            return EncodeImages(inputPattern, width, height, frameRate, quality, hasAlpha, droppedFrames, null, outputPath, rules);
        }

        /// <summary>
        /// Returns the ffmpeg arguments that encode a numbered image sequence into one video, as the overload without
        /// <paramref name="color"/> does, with the color step <paramref name="color"/> describes for linear float images such as EXR.
        /// With a color step, ffmpeg must run in the folder that holds <see cref="SrgbCube.FileName"/>.
        /// </summary>
        /// <param name="color">The step from linear light to sRGB, or null for images that already hold display color.</param>
        public static string EncodeImages(string inputPattern, int width, int height, string frameRate, int quality, bool hasAlpha, IReadOnlyList<int> droppedFrames, LinearToSrgb color, string outputPath, CommandLineRules rules)
        {
            StringBuilder arguments = new StringBuilder("-v error -nostdin -y -progress pipe:1 ");
            arguments.Append("-framerate ").Append(frameRate).Append(" -start_number 0 -i ").Append(Quote(inputPattern, rules));

            string pixelFormat = "yuv420p";
            if (hasAlpha)
                pixelFormat = "yuva420p";

            string filters = $"scale=out_color_matrix=bt601:out_range=tv,format={pixelFormat}";

            int addedColumns = width % 2;
            int addedRows = height % 2;
            bool isOddSize = addedColumns > 0 || addedRows > 0;
            if (isOddSize)
                filters = $"pad={width + addedColumns}:{height + addedRows}:0:0,fillborders=right={addedColumns}:bottom={addedRows}:mode=smear," + filters;

            // The color step comes before the pad, so the padding repeats sRGB pixels. The frames stay float until scale turns them into YUV.
            if (color != null)
                filters = LinearToSrgbFilters(color) + "," + filters;

            // select comes first, so its frame number n counts the images as they are numbered.
            bool dropsFrames = droppedFrames.Count > 0;
            if (dropsFrames)
                filters = SelectAllBut(droppedFrames) + "," + filters;

            arguments.Append(" -vf ").Append(Quote(filters, rules));

            // Without -fps_mode vfr, the encode would fill each gap with a copy of the frame before, which the encoder would change again.
            if (dropsFrames)
                arguments.Append(" -fps_mode vfr");

            if (hasAlpha)
            {
                int vp9Quality = (int)Math.Round(quality * (double)MaxVp9Quality / MaxQuality);
                arguments.Append(" -c:v libvpx-vp9 -crf ").Append(vp9Quality).Append(" -b:v 0 -row-mt 1 -auto-alt-ref 0");
            }
            else
            {
                arguments.Append(" -c:v libx264 -preset slow -crf ").Append(quality);
            }

            arguments.Append(' ').Append(ColorTags);

            if (!hasAlpha)
                arguments.Append(" -movflags +faststart");

            arguments.Append(' ').Append(Quote(outputPath, rules));
            return arguments.ToString();
        }

        /// <summary>
        /// The filters that bring any EXR, half or float, with or without alpha, to 32-bit float RGBA without clipping light above 1.
        /// swscale clips floats to 1 whenever it changes the pixel format, so zscale makes the change. Any chain that reads EXR light starts with these.
        /// </summary>
        public const string LinearFloatFilters = "zscale,format=gbrapf32le";

        /// <summary>
        /// Returns the filters that turn linear float frames into sRGB float frames: <see cref="LinearFloatFilters"/>, then unpremultiply when
        /// <see cref="LinearToSrgb.unpremultiplies"/>, then the exposure, then the sRGB curve through lut1d and <see cref="SrgbCube"/>.
        /// ffmpeg must run in the folder that holds <see cref="SrgbCube.FileName"/>.
        /// </summary>
        public static string LinearToSrgbFilters(LinearToSrgb step)
        {
            StringBuilder filters = new StringBuilder(LinearFloatFilters).Append(',');

            if (step.unpremultiplies)
                filters.Append("unpremultiply=inplace=1,");

            // ffmpeg's exposure takes at most 3 stops either way, so a larger exposure is several in a row, each of 3 stops but the last.
            // black=0 keeps each a plain multiply of the color, on floats, so the steps multiply exactly. It leaves alpha alone.
            float remaining = step.exposure;
            while (Math.Abs(remaining) > MaxExposureStep)
            {
                float stepStops = Math.Sign(remaining) * MaxExposureStep;
                AppendExposure(filters, stepStops);
                remaining -= stepStops;
            }

            AppendExposure(filters, remaining);
            filters.Append("lut1d=file=").Append(SrgbCube.FileName).Append(":interp=linear");
            return filters.ToString();
        }

        /// <summary>The most stops one ffmpeg exposure filter takes, either way.</summary>
        const float MaxExposureStep = 3;

        static void AppendExposure(StringBuilder filters, float stops)
        {
            // Three decimals at most, with a dot whatever the machine's culture.
            filters.Append("exposure=exposure=").Append(stops.ToString("0.###", CultureInfo.InvariantCulture)).Append(":black=0,");
        }

        /// <summary>
        /// Returns the ffmpeg arguments that decode every image of the ffconcat list at <paramref name="concatListPath"/>, in order, one frame each,
        /// to raw RGBA with the bottom row first, on standard output or to <paramref name="outputPath"/>.
        /// With <paramref name="color"/>, linear images go through that color step first, and ffmpeg must run in the folder that holds <see cref="SrgbCube.FileName"/>.
        /// </summary>
        /// <param name="concatListPath">The list, as <see cref="ConcatList"/> writes it.</param>
        /// <param name="color">The step from linear light to sRGB, or null to decode the pixels as they are.</param>
        /// <param name="outputPath">Where the frames go, such as a named pipe. Null for standard output.</param>
        /// <param name="rules">The command-line rules to quote the paths by.</param>
        public static string DecodeImages(string concatListPath, LinearToSrgb color, string outputPath, CommandLineRules rules)
        {
            StringBuilder arguments = new StringBuilder("-v error -nostdin -f concat -safe 0 -i ").Append(Quote(concatListPath, rules));

            string filters = "vflip";
            if (color != null)
                filters = LinearToSrgbFilters(color) + "," + filters;

            // passthrough keeps one frame per image, at the times the list gives, with no output rate to fill in or drop frames for.
            arguments.Append(" -vf ").Append(Quote(filters, rules));
            arguments.Append(" -fps_mode passthrough -f rawvideo -pix_fmt rgba");

            if (outputPath == null)
            {
                arguments.Append(" -");
                return arguments.ToString();
            }

            arguments.Append(" -avioflags direct -y ").Append(Quote(outputPath, rules));
            return arguments.ToString();
        }

        /// <summary>
        /// Returns the text of an ffconcat list of <paramref name="images"/>, in order: a file line each, with the path in single quotes
        /// and any single quote in it written as '\'', then a duration line. An image has no duration of its own, and without one
        /// ffmpeg gives several images the same time and drops some of them.
        /// </summary>
        public static string ConcatList(IReadOnlyList<string> images)
        {
            StringBuilder list = new StringBuilder("ffconcat version 1.0\n");

            for (int i = 0; i < images.Count; i++)
            {
                list.Append("file '").Append(images[i].Replace("'", "'\\''")).Append("'\nduration 1\n");
            }

            return list.ToString();
        }

        /// <summary>Returns the filter that keeps every frame but <paramref name="droppedFrames"/>, such as select='not(eq(n\,1)+eq(n\,6))'.</summary>
        static string SelectAllBut(IReadOnlyList<int> droppedFrames)
        {
            StringBuilder filter = new StringBuilder("select='not(");

            for (int i = 0; i < droppedFrames.Count; i++)
            {
                if (i > 0)
                    filter.Append('+');

                // The comma is escaped, since the filter graph would otherwise end the filter there.
                filter.Append("eq(n\\,").Append(droppedFrames[i].ToString(CultureInfo.InvariantCulture)).Append(')');
            }

            return filter.Append(")'").ToString();
        }

        /// <summary>
        /// Returns <paramref name="frameRate"/> as text ffmpeg reads, with a dot for decimals whatever the machine's culture.
        /// </summary>
        public static string FormatFrameRate(float frameRate)
        {
            return frameRate.ToString("R", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Returns <paramref name="argument"/> as one command-line argument under <paramref name="rules"/>.
        /// On Windows, an argument with a space, a tab or a double quote is wrapped in double quotes,
        /// with its quotes and the backslashes before them escaped, and any other argument is returned as it is.
        /// On Unix, every argument is wrapped in double quotes, with its double quotes, backslashes, dollar signs and backticks escaped.
        /// </summary>
        public static string Quote(string argument, CommandLineRules rules)
        {
            if (rules == CommandLineRules.Unix)
                return QuoteUnix(argument);

            return QuoteWindows(argument);
        }

        static string QuoteUnix(string argument)
        {
            StringBuilder quoted = new StringBuilder("\"");

            for (int i = 0; i < argument.Length; i++)
            {
                char character = argument[i];
                bool isSpecial = character == '"' || character == '\\' || character == '$' || character == '`';

                if (isSpecial)
                    quoted.Append('\\');

                quoted.Append(character);
            }

            quoted.Append('"');
            return quoted.ToString();
        }

        static string QuoteWindows(string argument)
        {
            bool needsQuotes = argument.Length == 0 || argument.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
            if (!needsQuotes)
                return argument;

            // Backslashes count as escapes only before a double quote or the closing quote.
            StringBuilder quoted = new StringBuilder("\"");
            int backslashes = 0;

            for (int i = 0; i < argument.Length; i++)
            {
                char character = argument[i];

                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (character == '"')
                {
                    quoted.Append('\\', backslashes * 2 + 1);
                    quoted.Append('"');
                }
                else
                {
                    quoted.Append('\\', backslashes);
                    quoted.Append(character);
                }

                backslashes = 0;
            }

            quoted.Append('\\', backslashes * 2);
            quoted.Append('"');
            return quoted.ToString();
        }
    }
}
