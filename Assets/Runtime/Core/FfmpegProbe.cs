using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// What ffprobe reports about a source video's first video stream: the size, frame rate and alpha the bake needs.
    /// Read it from the JSON output of the <see cref="FfmpegArguments.Probe"/> command with <see cref="Parse"/>.
    /// </summary>
    public sealed class FfmpegProbe
    {
        /// <summary>The width ffmpeg decodes frames at, after it turns a rotated video upright.</summary>
        public int width;

        /// <summary>The height ffmpeg decodes frames at, after it turns a rotated video upright.</summary>
        public int height;

        /// <summary>The frame rate as ffprobe prints it, such as 30/1 or 30000/1001, which ffmpeg's fps filter reads exactly.</summary>
        public string frameRate;

        /// <summary>The frame rate as a number of frames per second.</summary>
        public float framesPerSecond;

        /// <summary>The ffmpeg pixel format of the stream, such as yuv420p or yuva420p.</summary>
        public string pixelFormat;

        /// <summary>The ffmpeg codec name of the stream, such as h264 or vp9.</summary>
        public string codecName;

        /// <summary>True when the stream carries alpha: an alpha pixel format, or a VP8 or VP9 stream that stores alpha beside its color.</summary>
        public bool hasAlpha;

        /// <summary>The decoder that keeps the stream's alpha, such as libvpx-vp9, or null when ffmpeg's default decoder keeps it.</summary>
        public string decoder;

        /// <summary>The stream's length in seconds, or 0 when ffprobe doesn't know it.</summary>
        public double duration;

        /// <summary>
        /// Reads ffprobe's JSON output. Throws <see cref="InvalidDataException"/> when the output names no video stream
        /// with a size and a frame rate.
        /// </summary>
        public static FfmpegProbe Parse(string json)
        {
            Dictionary<string, object> root = JsonText.Parse(json) as Dictionary<string, object>;
            List<object> streams = Member(root, "streams") as List<object>;

            bool hasStream = streams != null && streams.Count > 0;
            if (!hasStream)
                throw new InvalidDataException("ffprobe found no video stream in the source.");

            Dictionary<string, object> stream = streams[0] as Dictionary<string, object>;
            Dictionary<string, object> tags = Member(stream, "tags") as Dictionary<string, object>;
            Dictionary<string, object> format = Member(root, "format") as Dictionary<string, object>;

            FfmpegProbe probe = new FfmpegProbe
            {
                width = (int)NumberMember(stream, "width"),
                height = (int)NumberMember(stream, "height"),
                pixelFormat = Member(stream, "pix_fmt") as string,
                codecName = Member(stream, "codec_name") as string,
            };

            bool hasSize = probe.width > 0 && probe.height > 0;
            if (!hasSize)
                throw new InvalidDataException("ffprobe reported no frame size for the source's video stream.");

            probe.frameRate = Member(stream, "avg_frame_rate") as string;
            if (!TryParseRate(probe.frameRate, out probe.framesPerSecond))
                probe.frameRate = Member(stream, "r_frame_rate") as string;

            if (!TryParseRate(probe.frameRate, out probe.framesPerSecond))
                throw new InvalidDataException("ffprobe reported no frame rate for the source's video stream.");

            bool isTurnedSideways = Math.Abs(Rotation(stream, tags)) % 180 == 90;
            if (isTurnedSideways)
            {
                int sourceWidth = probe.width;
                probe.width = probe.height;
                probe.height = sourceWidth;
            }

            probe.hasAlpha = HasAlphaChannel(probe.pixelFormat);

            // libvpx stores a VP8 or VP9 video's alpha beside its color, and only the libvpx decoders read it back.
            // Matroska tags every stream with alpha this way, such as FFV1 in yuva420p, whose pixel format already says so.
            bool hasVpxAlpha = Member(tags, "alpha_mode") as string == "1";
            if (hasVpxAlpha)
            {
                if (probe.codecName == "vp9")
                    probe.decoder = "libvpx-vp9";
                else if (probe.codecName == "vp8")
                    probe.decoder = "libvpx";

                if (probe.decoder != null)
                    probe.hasAlpha = true;
            }

            probe.duration = DurationMember(stream);
            if (probe.duration <= 0)
                probe.duration = DurationMember(format);

            return probe;
        }

        /// <summary>
        /// Reads a frame rate as ffprobe prints it: a fraction such as 30000/1001 or a number such as 25.
        /// Returns false for a missing rate, a rate of 0, and ffprobe's 0/0.
        /// </summary>
        public static bool TryParseRate(string text, out float framesPerSecond)
        {
            framesPerSecond = 0;
            if (string.IsNullOrEmpty(text))
                return false;

            double rate;
            int slash = text.IndexOf('/');

            if (slash >= 0)
            {
                if (!double.TryParse(text.Substring(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator))
                    return false;

                if (!double.TryParse(text.Substring(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator))
                    return false;

                if (denominator <= 0)
                    return false;

                rate = numerator / denominator;
            }
            else if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out rate))
            {
                return false;
            }

            if (rate <= 0)
                return false;

            framesPerSecond = (float)rate;
            return true;
        }

        /// <summary>
        /// Returns true when the ffmpeg pixel format <paramref name="pixelFormat"/> has an alpha channel:
        /// the rgba, argb, bgra and abgr layouts, and the yuva, gbrap, ya, ayuv and vuya families.
        /// Formats with a padding byte, such as rgb0 or bgr0, have no alpha.
        /// </summary>
        public static bool HasAlphaChannel(string pixelFormat)
        {
            if (string.IsNullOrEmpty(pixelFormat))
                return false;

            string[] alphaLayouts = { "rgba", "argb", "bgra", "abgr" };
            string[] alphaFamilies = { "yuva", "gbrap", "ya", "ayuv", "vuya" };

            for (int i = 0; i < alphaLayouts.Length; i++)
            {
                if (pixelFormat.StartsWith(alphaLayouts[i], StringComparison.Ordinal))
                    return true;
            }

            for (int i = 0; i < alphaFamilies.Length; i++)
            {
                if (pixelFormat.StartsWith(alphaFamilies[i], StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Returns the rotation in degrees ffmpeg applies to show the stream upright, from its display matrix or its rotate tag, or 0.
        /// </summary>
        static int Rotation(Dictionary<string, object> stream, Dictionary<string, object> tags)
        {
            if (Member(stream, "side_data_list") is List<object> sideData)
            {
                for (int i = 0; i < sideData.Count; i++)
                {
                    if (Member(sideData[i] as Dictionary<string, object>, "rotation") is double rotation)
                        return (int)Math.Round(rotation);
                }
            }

            bool hasRotateTag = int.TryParse(Member(tags, "rotate") as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rotate);
            if (hasRotateTag)
                return rotate;

            return 0;
        }

        static double DurationMember(Dictionary<string, object> members)
        {
            bool hasDuration = double.TryParse(Member(members, "duration") as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration);
            if (!hasDuration)
                return 0;

            return duration;
        }

        static double NumberMember(Dictionary<string, object> members, string name)
        {
            if (Member(members, name) is double number)
                return number;

            return 0;
        }

        /// <summary>
        /// Returns the member <paramref name="name"/> of a JSON object, matching the name without case, or null when it's missing.
        /// </summary>
        static object Member(Dictionary<string, object> members, string name)
        {
            if (members == null)
                return null;

            if (members.TryGetValue(name, out object value))
                return value;

            foreach (KeyValuePair<string, object> member in members)
            {
                if (string.Equals(member.Key, name, StringComparison.OrdinalIgnoreCase))
                    return member.Value;
            }

            return null;
        }
    }
}
