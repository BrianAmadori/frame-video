using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Proves that a refactor changes no baked byte. It bakes a fixed matrix of settings from two small clips that ffmpeg generates,
    /// and writes one SHA-256 per case, with the bake result, to a file outside the repo. Run it on main, then on the branch, and compare the files.
    /// </summary>
    /// <remarks>
    /// The hashes depend on the ffmpeg build and on Unity's compressor, so they stay on this machine, in
    /// %LOCALAPPDATA%\FrameVideoBench\identity\&lt;commit&gt;-&lt;time&gt;.txt, and never in the repo. The test is Explicit, so a normal run skips it.
    /// Run it twice on the same commit first: two runs that differ mean the compressor isn't deterministic here, and a comparison proves nothing.
    /// </remarks>
    [Explicit("Writes bake hashes outside the repo, to compare a branch with main. Run it by name.")]
    public class FrameVideoBakeIdentityTests
    {
        struct BakeCase
        {
            public string name;
            public bool isAlphaClip;
            public FrameVideoFormat format;
            public FrameVideoLosslessPass lossless;
            public int strength;
            public bool motion;
            public float frameRate;
            public int blackThreshold;
            public int maxSize;
        }

        // The clips run at 15 fps, so a rate of 30 shows every frame twice and makes held frames. A max size of 32 scales the 62x38 clip down.
        static readonly BakeCase[] Matrix =
        {
            new BakeCase { name = "bc1-none",                format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.None },
            new BakeCase { name = "bc1-lz4-strength16",      format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Lz4, strength = 16 },
            new BakeCase { name = "bc1-boludin",             format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Boludin },
            new BakeCase { name = "bc1-auto-strength16-motion", format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Auto, strength = 16, motion = true },
            new BakeCase { name = "bc1-auto-held",           format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Auto, frameRate = 30 },
            new BakeCase { name = "bc1-black40-max32",       format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Auto, blackThreshold = 40, maxSize = 32 },
            new BakeCase { name = "bc7-forced-lz4",          format = FrameVideoFormat.BC7, lossless = FrameVideoLosslessPass.Lz4 },
            new BakeCase { name = "bc7-alpha-auto-held",     isAlphaClip = true, format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Auto, frameRate = 30 },
            new BakeCase { name = "bc7-alpha-boludin-strength16-motion", isAlphaClip = true, format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Boludin, strength = 16, motion = true },
            new BakeCase { name = "bc7-alpha-none",          isAlphaClip = true, format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.None },
            new BakeCase { name = "bc7-alpha-auto-strength0", isAlphaClip = true, format = FrameVideoFormat.Auto, lossless = FrameVideoLosslessPass.Auto },
            new BakeCase { name = "bc1-forced-on-alpha-strength8", isAlphaClip = true, format = FrameVideoFormat.BC1, lossless = FrameVideoLosslessPass.Lz4, strength = 8 },
        };

        string folder;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void WriteBakeHashes()
        {
            if (!FrameVideoFfmpeg.TryFind(out string ffmpegPath, out string ffprobePath, out FrameVideoFfmpeg.Location _))
                Assert.Ignore("ffmpeg wasn't found. Set its path in Preferences > Frame Video.");

            // testsrc2 moves, so motion finds vectors. The alpha clip has a transparent band that slides across, so BC7 skips its blocks.
            // FFV1 is lossless, so the clips decode the same every time.
            string opaqueClip = MakeClip(ffmpegPath, "-f lavfi -i testsrc2=size=62x38:rate=15 -t 2 -pix_fmt yuv444p", "opaque.mkv");
            string alphaClip = MakeClip(ffmpegPath,
                "-f lavfi -i testsrc2=size=62x38:rate=15 -t 2 -vf \"format=rgba,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='if(lt(mod(X+3*N,62),20),0,if(lt(Y,10),128,255))'\" -pix_fmt bgra",
                "alpha.mkv");

            StringBuilder report = new StringBuilder();
            report.AppendLine($"# Frame Video bake identity, {Commit()}, Unity {Application.unityVersion}");

            foreach (BakeCase bake in Matrix)
            {
                FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
                try
                {
                    video.name = bake.name;
                    video.format = bake.format;
                    video.losslessPass = bake.lossless;
                    video.compressionStrength = bake.strength;
                    video.interpolateMotion = bake.motion;
                    video.storedFrameInterval = 2;
                    video.frameRate = bake.frameRate;
                    video.blackThreshold = bake.blackThreshold;
                    video.maxSize = bake.maxSize > 0 ? bake.maxSize : 2048;

                    string streamPath = Path.Combine(folder, bake.name + ".fvstream");
                    FrameVideoBakeResult result = FrameVideoBaker.BakeVideoFile(video, ffmpegPath, ffprobePath, bake.isAlphaClip ? alphaClip : opaqueClip, streamPath);
                    Assert.AreEqual(FrameVideoBakeResult.Baked, result, $"{bake.name} didn't bake.");

                    report.AppendLine($"{bake.name} {Sha256(streamPath)} {new FileInfo(streamPath).Length} bytes, {video.width}x{video.height} "
                                      + $"(content {video.contentWidth}x{video.contentHeight}), {video.frameCount} frames at {video.framesPerSecond}, {video.textureFormat}, "
                                      + $"motion {video.motionInterval}/{video.motionSourceFrames}, lossless \"{video.losslessPassResult}\", motion \"{video.motionResult}\"");
                }
                finally
                {
                    Object.DestroyImmediate(video);
                }
            }

            string outputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameVideoBench", "identity");
            Directory.CreateDirectory(outputFolder);
            string outputPath = Path.Combine(outputFolder, $"{Commit()}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(outputPath, report.ToString());
            UnityEngine.Debug.Log($"Frame Video bake identity written to {outputPath}:\n{report}");
        }

        string MakeClip(string ffmpegPath, string inputArguments, string fileName)
        {
            string clipPath = Path.Combine(folder, fileName);
            ProcessStartInfo startInfo = new ProcessStartInfo(ffmpegPath, $"-y -v error -nostdin {inputArguments} -c:v ffv1 \"{clipPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };

            using (Process process = Process.Start(startInfo))
            {
                string errors = process.StandardError.ReadToEnd();
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode, $"ffmpeg couldn't make the clip: {errors}");
            }

            return clipPath;
        }

        static string Sha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>The project's checked-out commit, short, or "unknown" when git can't say.</summary>
        static string Commit()
        {
            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo("git", "rev-parse --short HEAD")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = Path.GetFullPath("."),
                };

                using (Process process = Process.Start(startInfo))
                {
                    string output = process.StandardOutput.ReadToEnd().Trim();
                    process.WaitForExit();
                    return process.ExitCode == 0 && output.Length > 0 ? output : "unknown";
                }
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception || exception is InvalidOperationException)
            {
                return "unknown";
            }
        }
    }
}
