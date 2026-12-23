using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>What a build checks about a frame video before it ships the stream file.</summary>
    public struct FrameVideoBuildEntry
    {
        /// <summary>The frame video's name or asset path, for messages.</summary>
        public string name;

        /// <summary>The ID that names its stream file in the build.</summary>
        public string streamId;

        /// <summary>True when a bake has written frames for it.</summary>
        public bool isBaked;

        /// <summary>Why its stream file can't ship, such as a missing file. Null when it can.</summary>
        public string streamProblem;
    }

    /// <summary>Finds the frame videos that a build can't ship, so it can stop with a clear message.</summary>
    public static class FrameVideoBuildCheck
    {
        /// <summary>Returns one message per entry that can't ship, in order, or an empty list.</summary>
        public static List<string> FindProblems(IReadOnlyList<FrameVideoBuildEntry> entries)
        {
            List<string> problems = new List<string>();

            for (int i = 0; i < entries.Count; i++)
            {
                FrameVideoBuildEntry entry = entries[i];

                if (!entry.isBaked)
                {
                    problems.Add($"{entry.name} isn't baked. Bake it, or delete it if the game doesn't use it.");
                    continue;
                }

                if (string.IsNullOrEmpty(entry.streamId))
                {
                    problems.Add($"{entry.name} has no stream ID. Reimport the video file.");
                    continue;
                }

                if (entry.streamProblem != null)
                    problems.Add($"{entry.name}: {entry.streamProblem}");
            }

            return problems;
        }
    }
}
