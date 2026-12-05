using System.Globalization;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Builds the command lines the bake passes to ffprobe and ffmpeg.
    /// </summary>
    public static class FfmpegArguments
    {
        /// <summary>
        /// Returns the ffprobe arguments that print, as JSON, the first video stream of <paramref name="sourcePath"/>
        /// and the container's duration. <see cref="FfmpegProbe.Parse"/> reads the output.
        /// </summary>
        public static string Probe(string sourcePath)
        {
            return $"-v error -select_streams v:0 -show_streams -show_format -of json {Quote(sourcePath)}";
        }

        /// <summary>
        /// Returns the ffmpeg arguments that decode <paramref name="sourcePath"/> and write raw RGBA frames to standard output:
        /// <paramref name="frameRate"/> frames per second, each <paramref name="width"/> x <paramref name="height"/> pixels,
        /// with the bottom row first, as Unity orders a texture's rows.
        /// </summary>
        /// <param name="sourcePath">The video file to decode.</param>
        /// <param name="frameRate">The output frame rate as ffmpeg reads it: a number such as 30 or 12.5, or a fraction such as 30000/1001.</param>
        /// <param name="width">The output frame width in pixels.</param>
        /// <param name="height">The output frame height in pixels.</param>
        /// <param name="decoder">The decoder to read the source with, such as libvpx-vp9 for a VP9 video with alpha, or null for ffmpeg's default.</param>
        public static string Decode(string sourcePath, string frameRate, int width, int height, string decoder)
        {
            // ffmpeg writes rows top-down. vflip turns them bottom-up, as Unity's texture data expects.
            StringBuilder arguments = new StringBuilder("-v error -nostdin ");

            if (!string.IsNullOrEmpty(decoder))
                arguments.Append("-c:v ").Append(decoder).Append(' ');

            arguments.Append("-i ").Append(Quote(sourcePath));
            arguments.Append(" -an -sn");
            arguments.Append(" -vf fps=").Append(frameRate).Append(",scale=").Append(width).Append(':').Append(height).Append(",vflip");
            arguments.Append(" -f rawvideo -pix_fmt rgba -");
            return arguments.ToString();
        }

        /// <summary>
        /// Returns <paramref name="frameRate"/> as text ffmpeg reads, with a dot for decimals whatever the machine's culture.
        /// </summary>
        public static string FormatFrameRate(float frameRate)
        {
            return frameRate.ToString("R", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Returns <paramref name="argument"/> as one command-line argument.
        /// An argument with a space, a tab or a double quote is wrapped in double quotes, with its quotes and the backslashes before them escaped.
        /// Any other argument is returned as it is.
        /// </summary>
        public static string Quote(string argument)
        {
            bool needsQuotes = argument.Length == 0 || argument.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
            if (!needsQuotes)
                return argument;

            // Follows the Windows command-line rules: backslashes count as escapes only before a double quote or the closing quote.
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
