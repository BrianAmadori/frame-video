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
    /// First, the step bakes every frame video whose latest bake has no stream file on this machine yet, as on a fresh build machine.
    /// The streams are then copied, named by stream ID, into a staging folder under Library, which the build adds to StreamingAssets.
    /// Nothing is written into the project's Assets folder, so a failed build leaves nothing to clean up there.
    /// A frame video that can't ship, such as an unbaked one or one whose bake failed with no stream to fall back on, stops the build
    /// through <see cref="FrameVideoBuildStepCheck"/>, which runs at the build's start, after this step.
    /// A stream an older version of the package baked, with no bake record, still ships with a warning when its bake fails here.
    /// </remarks>
    class FrameVideoBuildStep : BuildPlayerProcessor
    {
        /// <summary>The staging folder the build copies into StreamingAssets/FrameVideos, relative to the project folder.</summary>
        internal const string StagingFolder = "Library/FrameVideoBuild";

        /// <summary>
        /// True between this step and the check at the build's start, so the check knows the streams were added.
        /// The check, a successful build's end, and the editor's next update after the build all reset it,
        /// so a build that stopped or failed in between can't vouch for a later one.
        /// </summary>
        static bool isPrepared;

        /// <summary>The target of the build this step prepared, which the check compares with its own build's.</summary>
        static BuildTarget preparedTarget;

        /// <summary>Why the build can't ship the frame videos, empty when it can. The check at the build's start reports them.</summary>
        static List<string> problems = new List<string>();

        public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
        {
            List<FrameVideo> assetVideos = FrameVideoSources.FindAll();
            BakeMissingStreams(assetVideos);

            // A video file's own frame video bakes in its import, so the build only checks and ships it.
            List<FrameVideo> videos = FrameVideoImports.FindAll();
            videos.AddRange(assetVideos);

            Prepare(videos, buildPlayerContext.BuildPlayerOptions.target, Path.GetFullPath(StagingFolder),
                staging => buildPlayerContext.AddAdditionalPathToStreamingAssets(staging, FrameVideoBuildPath.Folder));
        }

        /// <summary>
        /// Syncs each stream ID, then bakes every frame video among <paramref name="videos"/> that has no stream file of its latest bake on this machine.
        /// A bake that fails or is canceled leaves the stream missing, which <see cref="Check"/> then judges.
        /// </summary>
        internal static void BakeMissingStreams(IReadOnlyList<FrameVideo> videos)
        {
            foreach (FrameVideo video in videos)
            {
                try
                {
                    FrameVideoStreams.SyncStreamId(video);
                    FrameVideoStreams.MoveStreamFromBesideAsset(video);

                    if (FrameVideoStreams.BakesFromImageFolder(video))
                    {
                        FrameVideoStreams.AdoptUnrecordedStream(video);
                        continue;
                    }

                    if (!FrameVideoStreams.IsMissingHere(video))
                        continue;

                    FrameVideoStreams.BakeMissing(video);
                }
                catch (Exception exception)
                {
                    // One frame video that can't bake leaves its stream missing, which Check reports. The others still bake.
                    UnityEngine.Debug.LogException(exception, video);
                }
            }
        }

        /// <summary>
        /// Checks <paramref name="videos"/> for <paramref name="target"/>, and when all can ship, copies their streams into
        /// <paramref name="staging"/> and hands that folder to <paramref name="addToStreamingAssets"/>.
        /// The problems wait for <see cref="StopOnProblems"/> at the build's start.
        /// </summary>
        internal static void Prepare(IReadOnlyList<FrameVideo> videos, BuildTarget target, string staging, Action<string> addToStreamingAssets)
        {
            isPrepared = true;
            preparedTarget = target;
            problems = new List<string>();

            // A build runs synchronously, so the editor's next update comes after it ends, however it ended.
            // OnPostprocessBuild runs only for a build that succeeds.
            EditorApplication.delayCall -= ResetState;
            EditorApplication.delayCall += ResetState;

            try
            {
                ClearStaging(staging);

                if (videos.Count == 0)
                    return;

                problems = Check(videos, target);
                if (problems.Count > 0)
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
        /// Stops the build for <paramref name="target"/> when <see cref="Prepare"/> found frame videos that can't ship, or when it
        /// didn't run for this build (not since the last check or build end, or for another target) while <paramref name="hasFrameVideos"/>
        /// says the project has some. Called at the build's start, after <see cref="PrepareForBuild"/>.
        /// </summary>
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

        /// <summary>Forgets what the last <see cref="Prepare"/> found, as <see cref="StopOnProblems"/> does after reporting it.</summary>
        internal static void ResetState()
        {
            isPrepared = false;
            problems = new List<string>();
        }

        /// <summary>
        /// Returns one message per frame video among <paramref name="videos"/> whose stream file can't ship on <paramref name="target"/>,
        /// or a single message when the target can't play frame videos at all. Reads each stream's header,
        /// but never bakes or reads a source, so a build machine needs no ffmpeg.
        /// </summary>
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

        /// <summary>
        /// Returns why <paramref name="video"/>'s stream file can't ship: it is missing, unreadable, or doesn't match the asset's bake result.
        /// Returns null when it can.
        /// </summary>
        internal static string StreamProblemOf(FrameVideo video)
        {
            bool isImported = FrameVideoImporter.IsImportedBy(AssetDatabase.GetAssetPath(video));
            if (isImported)
            {
                if (FrameVideoArtifacts.StreamPathOf(video.streamId) == null)
                    return "its import has no stream file. Click Bake in its inspector.";
            }
            else if (FrameVideoStreams.IsMissingHere(video))
            {
                if (FrameVideoStreams.BakesFromImageFolder(video))
                    return "this machine has no stream file of its latest bake, and its source is an image folder, which can't bake. Encode Images to Video in its inspector.";

                // A stream an older version of the package baked ships, as it did then, when this machine can't bake it again.
                // Nothing records it, so the next bake that succeeds replaces it.
                if (!FrameVideoStreams.IsOlderStreamOfSameSize(video))
                    return "this machine has no stream file of its latest bake, and baking it failed. The console says why.";

                UnityEngine.Debug.LogWarning($"Frame video '{video.name}' ships the stream an older version of the package baked, because this machine couldn't bake it again. "
                                             + "It may hold an older bake of the same size. Bake it once this machine can.", video);
                return null;
            }

            string path = video.streamPath;

            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!FrameVideoStreams.MatchesBakeResult(video, FrameVideoStreamFormat.ReadHeader(stream)))
                        return "its stream file doesn't match the bake result on the asset. Bake it again.";
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException)
            {
                return $"its stream file {path} can't be read: {exception.Message} Bake it again.";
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

                // A copy keeps a read-only source's flag, as in a read-only working copy, which would stop the folder's deletion.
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

    /// <summary>
    /// Stops a build at its start when <see cref="FrameVideoBuildStep"/> found frame videos that can't ship,
    /// and deletes the staged stream copies once the build has its own.
    /// </summary>
    class FrameVideoBuildStepCheck : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            FrameVideoBuildStep.StopOnProblems(report.summary.platform, () => FrameVideoImports.FindAll().Count > 0 || FrameVideoSources.FindAll().Count > 0);
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            FrameVideoBuildStep.ResetState();
            FrameVideoBuildStep.ClearStaging(Path.GetFullPath(FrameVideoBuildStep.StagingFolder));
        }
    }
}
