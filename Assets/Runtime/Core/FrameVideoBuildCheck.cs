using System.Collections.Generic;

namespace Brian.FrameVideo
{
    /// <summary>
    /// What a build needs to know about one frame video to ship its stream file.
    /// </summary>
    public struct FrameVideoBuildEntry
    {
        /// <summary>The frame video's name or asset path, for messages.</summary>
        public string name;

        /// <summary>The ID that names its stream file in the build.</summary>
        public string streamId;

        /// <summary>True when a bake has written frames for it.</summary>
        public bool isBaked;

        /// <summary>Why its stream file can't ship, such as a missing file, or null when the file is fine.</summary>
        public string streamProblem;
    }

    /// <summary>
    /// Finds the frame videos whose stream files a build can't ship, so the build stops with a clear message
    /// instead of a player that shows nothing.
    /// </summary>
    public static class FrameVideoBuildCheck
    {
        /// <summary>
        /// Returns one message per problem among <paramref name="entries"/>, in their order: an unbaked frame video,
        /// one with no stream ID, a stream problem, or two frame videos that share a stream ID. Returns an empty list when all can ship.
        /// </summary>
        public static List<string> FindProblems(IReadOnlyList<FrameVideoBuildEntry> entries)
        {
            List<string> problems = new List<string>();
            Dictionary<string, string> nameByStreamId = new Dictionary<string, string>();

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
                    problems.Add($"{entry.name} has no stream ID. Bake it again.");
                    continue;
                }

                if (nameByStreamId.TryGetValue(entry.streamId, out string firstName))
                {
                    problems.Add($"{entry.name} and {firstName} share the stream ID {entry.streamId}. Reimport the copy so it gets its own ID and bake.");
                    continue;
                }

                nameByStreamId.Add(entry.streamId, entry.name);

                if (entry.streamProblem != null)
                    problems.Add($"{entry.name}: {entry.streamProblem}");
            }

            return problems;
        }
    }
}
