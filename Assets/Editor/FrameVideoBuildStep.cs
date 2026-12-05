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
    /// Ships every frame video's stream file in a player build, at StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream,
    /// where <see cref="FrameVideo.streamPath"/> looks in a build.
    /// </summary>
    /// <remarks>
    /// The streams are copied, named by stream ID, into a staging folder under Library, which the build adds to StreamingAssets.
    /// Nothing is written into the project's Assets folder, so a failed build leaves nothing to clean up there.
    /// A frame video that can't ship, such as an unbaked one or one whose stream is a Git LFS pointer, stops the build
    /// through <see cref="FrameVideoBuildStepCheck"/>, which runs at the build's start, after this step.
    /// </remarks>
    class FrameVideoBuildStep : BuildPlayerProcessor
    {
        /// <summary>The staging folder the build copies into StreamingAssets/FrameVideos, relative to the project folder.</summary>
        internal const string StagingFolder = "Library/FrameVideoBuild";

        /// <summary>True between this step and the check at the build's start, so the check knows the streams were added.</summary>
        static bool isPrepared;

        /// <summary>Why the build can't ship the frame videos, empty when it can. The check at the build's start reports them.</summary>
        static List<string> problems = new List<string>();

        public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
        {
            isPrepared = true;
            problems = new List<string>();

            try
            {
                ClearStaging();

                List<FrameVideo> videos = FrameVideoSources.FindAll();
                problems = Check(videos);

                bool canShip = problems.Count == 0 && videos.Count > 0;
                if (!canShip)
                    return;

                string staging = Path.GetFullPath(StagingFolder);
                Stage(videos, staging);
                buildPlayerContext.AddAdditionalPathToStreamingAssets(staging, FrameVideoBuildPath.Folder);
            }
            catch (Exception exception)
            {
                problems.Add($"Copying the stream files failed: {exception.Message}");
            }
        }

        /// <summary>
        /// Stops the build when this step found frame videos that can't ship, or when it didn't run for this build while the project has frame videos.
        /// Called at the build's start, after <see cref="PrepareForBuild"/>.
        /// </summary>
        internal static void StopOnProblems()
        {
            bool wasPrepared = isPrepared;
            List<string> found = problems;
            isPrepared = false;
            problems = new List<string>();

            if (!wasPrepared)
            {
                bool hasFrameVideos = FrameVideoSources.FindAll().Count > 0;
                if (hasFrameVideos)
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

        /// <summary>
        /// Returns one message per frame video among <paramref name="videos"/> whose stream file can't ship. Reads each stream's header,
        /// but never bakes or reads a source, so a build machine needs no ffmpeg.
        /// </summary>
        internal static List<string> Check(IReadOnlyList<FrameVideo> videos)
        {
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

        /// <summary>
        /// Returns why <paramref name="video"/>'s stream file can't ship: it is missing, unreadable, or doesn't match the asset's bake result.
        /// Returns null when it can.
        /// </summary>
        internal static string StreamProblemOf(FrameVideo video)
        {
            string path = video.streamPath;
            if (path == null || !File.Exists(path))
                return $"its stream file {path} is missing. Bake it again.";

            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                    bool matchesAsset = header.frameCount == video.frameCount && header.width == video.width && header.height == video.height
                        && header.textureFormat == (int)video.textureFormat;

                    if (!matchesAsset)
                        return "its stream file doesn't match the bake result on the asset. Bake it again.";
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException)
            {
                return $"its stream file {path} can't be read: {exception.Message} If the project uses Git LFS, a file that wasn't pulled looks like this: run git lfs pull.";
            }

            return null;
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
            }
        }

        /// <summary>Deletes the staging folder and the stream copies in it.</summary>
        internal static void ClearStaging()
        {
            string staging = Path.GetFullPath(StagingFolder);
            if (Directory.Exists(staging))
                Directory.Delete(staging, true);
        }
    }

    /// <summary>
    /// Stops a build at its start when <see cref="FrameVideoBuildStep"/> found frame videos that can't ship,
    /// and deletes the staged stream copies once the build has its own.
    /// </summary>
    class FrameVideoBuildStepCheck : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            FrameVideoBuildStep.StopOnProblems();
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            FrameVideoBuildStep.ClearStaging();
        }
    }
}
