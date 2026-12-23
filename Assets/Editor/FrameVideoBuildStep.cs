using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Adds every frame video's stream file to a player build, at StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream,
    /// where <see cref="FrameVideo.streamPath"/> looks for it.
    /// </summary>
    /// <remarks>
    /// The build never bakes, because each video file's import already did. This step copies the stream files, named by stream ID,
    /// into a staging folder under Library, which the build adds to StreamingAssets.
    /// It doesn't write into the Assets folder, so a failed build leaves no files to clean up there.
    /// A frame video that can't ship (an unbaked one, or one without a stream file) stops the build at its start,
    /// through <see cref="FrameVideoBuildStepCheck"/>, which runs after this step.
    /// </remarks>
    class FrameVideoBuildStep : BuildPlayerProcessor
    {
        /// <summary>The staging folder, relative to the project folder. The build copies it into StreamingAssets/FrameVideos.</summary>
        internal const string StagingFolder = "Library/FrameVideoBuild";

        /// <summary>True from this step until the check at the build's start.</summary>
        /// <remarks>
        /// The end of a successful build and the editor's next update reset it too, so a failed build doesn't count for a later one.
        /// A build runs synchronously, so that update always comes after it.
        /// </remarks>
        static bool isPrepared;

        /// <summary>The target of the build that this step prepared.</summary>
        static BuildTarget preparedTarget;

        /// <summary>Why the build can't ship the frame videos, or empty when it can.</summary>
        static List<string> problems = new List<string>();

        public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
        {
            Prepare(FrameVideoSources.FindAll(), buildPlayerContext.BuildPlayerOptions.target, Path.GetFullPath(StagingFolder),
                staging => buildPlayerContext.AddAdditionalPathToStreamingAssets(staging, FrameVideoBuildPath.Folder));
        }

        /// <summary>
        /// Copies the stream files of <paramref name="videos"/> into <paramref name="staging"/> and passes it to
        /// <paramref name="addToStreamingAssets"/>, when all of them can ship on <paramref name="target"/>.
        /// </summary>
        /// <remarks>Keeps the problems for <see cref="StopOnProblems"/> instead of throwing.</remarks>
        internal static void Prepare(IReadOnlyList<FrameVideo> videos, BuildTarget target, string staging, Action<string> addToStreamingAssets)
        {
            isPrepared = true;
            preparedTarget = target;
            problems = new List<string>();

            // Reset on the next update too, because OnPostprocessBuild only runs when a build succeeds.
            EditorApplication.delayCall -= ResetState;
            EditorApplication.delayCall += ResetState;

            try
            {
                ClearStaging(staging);

                problems = Check(videos, target);

                bool canStage = problems.Count == 0 && videos.Count > 0;
                if (!canStage)
                    return;

                Stage(videos, staging);
                addToStreamingAssets(staging);
            }
            catch (Exception exception)
            {
                problems.Add($"Copying the stream files failed: {exception.Message}");
            }
        }

        /// <summary>
        /// Stops the build for <paramref name="target"/> when its frame videos can't ship, or when <see cref="Prepare"/> didn't run for it.
        /// </summary>
        /// <remarks>
        /// Throws <see cref="BuildFailedException"/>. Without a run, it only throws when <paramref name="hasFrameVideos"/> returns true.
        /// A run for another target, or from before the last check or build end, doesn't count.
        /// Call it at the build's start, after <see cref="PrepareForBuild"/>.
        /// </remarks>
        internal static void StopOnProblems(BuildTarget target, Func<bool> hasFrameVideos)
        {
            bool wasPrepared = isPrepared && preparedTarget == target;
            List<string> found = problems;
            ResetState();

            if (!wasPrepared)
            {
                if (hasFrameVideos())
                    throw new BuildFailedException("Frame Video: its build step didn't run before this build, so the frame videos' stream files wouldn't be in the player.");

                return;
            }

            if (found.Count == 0)
                return;

            StringBuilder message = new StringBuilder();
            message.Append(found.Count == 1 ? "Frame Video: a frame video can't ship in this build:" : $"Frame Video: {found.Count} frame videos can't ship in this build:");

            foreach (string problem in found)
            {
                message.Append("\n- ").Append(problem);
            }

            throw new BuildFailedException(message.ToString());
        }

        /// <summary>Clears what the last <see cref="Prepare"/> found, so it doesn't count for a later build.</summary>
        internal static void ResetState()
        {
            isPrepared = false;
            problems = new List<string>();
        }

        /// <summary>
        /// Returns one message per frame video that can't ship on <paramref name="target"/>, or a single one when the target can't play any.
        /// </summary>
        /// <remarks>Only reads the header of each stream file, so it doesn't need ffmpeg.</remarks>
        internal static List<string> Check(IReadOnlyList<FrameVideo> videos, BuildTarget target)
        {
            bool hasNoStreamingFolder = target == BuildTarget.Android || target == BuildTarget.WebGL;
            if (hasNoStreamingFolder && videos.Count > 0)
                return new List<string> { $"Frame videos can't play on {target}: StreamingAssets there is inside the app package or on a web server, not a folder the reader can open as a file." };

            List<FrameVideoBuildEntry> entries = new List<FrameVideoBuildEntry>(videos.Count);

            foreach (FrameVideo video in videos)
            {
                string assetPath = AssetDatabase.GetAssetPath(video);
                string name = string.IsNullOrEmpty(assetPath) ? video.name : assetPath;

                entries.Add(new FrameVideoBuildEntry
                {
                    name = name,
                    streamId = video.streamId,
                    isBaked = video.isBaked,
                    streamProblem = video.isBaked ? StreamProblemOf(video) : null,
                });
            }

            return FrameVideoBuildCheck.FindProblems(entries);
        }

        /// <summary>Returns why the stream file of <paramref name="video"/> can't ship, or null when it can.</summary>
        internal static string StreamProblemOf(FrameVideo video)
        {
            string path = video.streamPath;
            bool hasStream = path != null && File.Exists(path);
            if (!hasStream)
                return "its import has no stream file. Reimport the video file.";

            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!MatchesBakeResult(video, FrameVideoStreamFormat.ReadHeader(stream)))
                        return "its stream file doesn't match the bake result on the frame video. Reimport the video file.";
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException)
            {
                return $"its stream file {path} can't be read: {exception.Message} Reimport the video file.";
            }

            return null;
        }

        /// <summary>Returns true when <paramref name="header"/> matches the bake result of <paramref name="video"/>.</summary>
        static bool MatchesBakeResult(FrameVideo video, FrameVideoStreamHeader header)
        {
            return header.frameCount == video.frameCount && header.width == video.width && header.height == video.height
                   && header.contentWidth == video.contentWidth && header.contentHeight == video.contentHeight
                   && header.framesPerSecond == video.framesPerSecond && header.textureFormat == (int)video.textureFormat;
        }

        /// <summary>
        /// Copies each frame video's stream file into <paramref name="folder"/>, named &lt;streamId&gt;.fvstream.
        /// </summary>
        internal static void Stage(IReadOnlyList<FrameVideo> videos, string folder)
        {
            Directory.CreateDirectory(folder);

            foreach (FrameVideo video in videos)
            {
                string destination = Path.Combine(folder, FrameVideoBuildPath.FileName(video.streamId));
                File.Copy(video.streamPath, destination, true);

                // Clear the read-only flag that File.Copy keeps, because Directory.Delete fails on it.
                ClearReadOnly(destination);
            }
        }

        /// <summary>Deletes the staging folder and the stream copies in it.</summary>
        internal static void ClearStaging(string staging)
        {
            if (!Directory.Exists(staging))
                return;

            foreach (string file in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
            {
                ClearReadOnly(file);
            }

            Directory.Delete(staging, true);
        }

        static void ClearReadOnly(string file)
        {
            FileAttributes attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
    }

    /// <summary>Stops a build whose frame videos can't ship, and deletes the staging folder after a successful one.</summary>
    class FrameVideoBuildStepCheck : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            FrameVideoBuildStep.StopOnProblems(report.summary.platform, () => FrameVideoSources.FindAll().Count > 0);
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            FrameVideoBuildStep.ResetState();
            FrameVideoBuildStep.ClearStaging(Path.GetFullPath(FrameVideoBuildStep.StagingFolder));
        }
    }
}
