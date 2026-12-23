using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FfmpegProbeTests
    {
        [Test]
        public void Parse_LavfiTestPattern_ReadsSizeRateAndNoAlpha()
        {
            // Trimmed from real ffprobe output for testsrc=size=32x16:rate=10.
            const string Json = @"{
    ""streams"": [
        {
            ""index"": 0,
            ""codec_name"": ""wrapped_avframe"",
            ""codec_type"": ""video"",
            ""width"": 32,
            ""height"": 16,
            ""pix_fmt"": ""rgb24"",
            ""r_frame_rate"": ""10/1"",
            ""avg_frame_rate"": ""10/1"",
            ""time_base"": ""1/10"",
            ""disposition"": { ""default"": 0, ""attached_pic"": 0 }
        }
    ],
    ""format"": { ""format_name"": ""lavfi"", ""duration"": ""2.000000"" }
}";

            FfmpegProbe probe = FfmpegProbe.Parse(Json);

            Assert.AreEqual(32, probe.width);
            Assert.AreEqual(16, probe.height);
            Assert.AreEqual("10/1", probe.frameRate);
            Assert.AreEqual(10f, probe.framesPerSecond);
            Assert.AreEqual("rgb24", probe.pixelFormat);
            Assert.IsFalse(probe.hasAlpha);
            Assert.IsNull(probe.decoder);
            Assert.AreEqual(2.0, probe.duration);
        }

        [Test]
        public void Parse_NtscRate_KeepsTheFractionAndItsValue()
        {
            // 30000/1001 = 29.97002997 frames per second.
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"width\": 1920, \"height\": 1080, \"pix_fmt\": \"yuv420p\", \"avg_frame_rate\": \"30000/1001\", \"r_frame_rate\": \"30000/1001\", \"duration\": \"5.338667\""));

            Assert.AreEqual("30000/1001", probe.frameRate);
            Assert.AreEqual(29.97002997f, probe.framesPerSecond, 1e-5f);
            Assert.AreEqual(5.338667, probe.duration, 1e-9);
        }

        [Test]
        public void Parse_UnknownAverageRate_FallsBackToTheBaseRate()
        {
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"width\": 64, \"height\": 64, \"pix_fmt\": \"yuv420p\", \"avg_frame_rate\": \"0/0\", \"r_frame_rate\": \"25/1\""));

            Assert.AreEqual("25/1", probe.frameRate);
            Assert.AreEqual(25f, probe.framesPerSecond);
        }

        [Test]
        public void Parse_AlphaPixelFormat_HasAlpha()
        {
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"codec_name\": \"prores\", \"width\": 64, \"height\": 64, \"pix_fmt\": \"yuva444p10le\", \"avg_frame_rate\": \"24/1\""));

            Assert.IsTrue(probe.hasAlpha);
            Assert.IsNull(probe.decoder);
        }

        [Test]
        public void Parse_Vp9WithAlphaMode_HasAlphaAndNeedsTheLibvpxDecoder()
        {
            // ffprobe reports yuv420p and the alpha_mode tag, because libvpx stores VP9 alpha beside the color.
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"codec_name\": \"vp9\", \"width\": 64, \"height\": 64, \"pix_fmt\": \"yuv420p\", \"avg_frame_rate\": \"30/1\", \"tags\": { \"ALPHA_MODE\": \"1\" }"));

            Assert.IsTrue(probe.hasAlpha);
            Assert.AreEqual("libvpx-vp9", probe.decoder);
        }

        [Test]
        public void Parse_Ffv1InMkvWithAlphaMode_KeepsItsAlphaAndTheDefaultDecoder()
        {
            // Trimmed from real ffprobe output for FFV1 in yuva420p inside an .mkv: Matroska adds the alpha_mode tag to any stream with alpha.
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"codec_name\": \"ffv1\", \"width\": 16, \"height\": 16, \"pix_fmt\": \"yuva420p\", \"avg_frame_rate\": \"10/1\", \"tags\": { \"alpha_mode\": \"1\" }"));

            Assert.IsTrue(probe.hasAlpha);
            Assert.IsNull(probe.decoder);
        }

        [Test]
        public void Parse_H264InMkvWithoutAlpha_IsOpaque()
        {
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"codec_name\": \"h264\", \"width\": 16, \"height\": 16, \"pix_fmt\": \"yuv420p\", \"avg_frame_rate\": \"10/1\""));

            Assert.IsFalse(probe.hasAlpha);
        }

        [Test]
        public void Parse_VideoTurnedSideways_SwapsWidthAndHeight()
        {
            // A phone video stored 1920x1080 with a -90 degree display matrix decodes upright at 1080x1920.
            FfmpegProbe probe = FfmpegProbe.Parse(StreamJson("\"width\": 1920, \"height\": 1080, \"pix_fmt\": \"yuv420p\", \"avg_frame_rate\": \"30/1\", \"side_data_list\": [ { \"side_data_type\": \"Display Matrix\", \"rotation\": -90 } ]"));

            Assert.AreEqual(1080, probe.width);
            Assert.AreEqual(1920, probe.height);
        }

        [Test]
        public void Parse_NoVideoStream_Throws()
        {
            Assert.Throws<InvalidDataException>(() => FfmpegProbe.Parse("{ \"streams\": [], \"format\": {} }"));
        }

        [Test]
        public void HasAlphaChannel_KnowsAlphaFormatsFromPaddedOnes()
        {
            string[] alphaFormats = { "rgba", "bgra", "argb", "abgr", "rgba64le", "yuva420p", "gbrap", "gbrapf32le", "ya8", "ayuv64le" };
            string[] opaqueFormats = { "rgb24", "bgr0", "rgb0", "yuv420p", "yuvj420p", "gray", "gbrp", "pal8", "nv12" };

            for (int i = 0; i < alphaFormats.Length; i++)
            {
                Assert.IsTrue(FfmpegProbe.HasAlphaChannel(alphaFormats[i]), alphaFormats[i]);
            }

            for (int i = 0; i < opaqueFormats.Length; i++)
            {
                Assert.IsFalse(FfmpegProbe.HasAlphaChannel(opaqueFormats[i]), opaqueFormats[i]);
            }
        }

        [Test]
        public void HasAlphaChannel_TheFormatsEXRTGAAndTIFFDecodeTo()
        {
            // EXR decodes to gbrap or gbrp in 16 or 32-bit float, TGA to bgra or bgr24, and 16-bit TIFF to rgba64le or rgb48le.
            string[] alphaFormats = { "gbrapf32le", "gbrapf16le", "bgra", "rgba64le" };
            string[] opaqueFormats = { "gbrpf32le", "gbrpf16le", "bgr24", "rgb48le" };

            for (int i = 0; i < alphaFormats.Length; i++)
            {
                Assert.IsTrue(FfmpegProbe.HasAlphaChannel(alphaFormats[i]), alphaFormats[i]);
            }

            for (int i = 0; i < opaqueFormats.Length; i++)
            {
                Assert.IsFalse(FfmpegProbe.HasAlphaChannel(opaqueFormats[i]), opaqueFormats[i]);
            }
        }

        static string StreamJson(string streamMembers)
        {
            return "{ \"streams\": [ { " + streamMembers + " } ], \"format\": { \"duration\": \"1.0\" } }";
        }
    }
}
