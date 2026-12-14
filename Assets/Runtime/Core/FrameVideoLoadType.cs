namespace Brian.FrameVideo
{
    /// <summary>
    /// Whether a frame video's stream file plays from disk or from memory, like an audio clip's Load Type.
    /// A surface's Compressed In Memory overrides it.
    /// </summary>
    public enum FrameVideoLoadType
    {
        /// <summary>
        /// The cache decides: a file at most the per-file limit in Project Settings > Frame Video loads once a second reader opens it,
        /// if the budget has room. Both limits are hard.
        /// </summary>
        Auto,

        /// <summary>
        /// Plays from disk. A reader that opens the file after another reader's load started reads those bytes instead, because they
        /// cost nothing more. A reader that opened it before keeps reading from disk.
        /// </summary>
        Streaming,

        /// <summary>
        /// Keeps the packed stream file in system memory, loaded when the first reader opens it, whatever its size and the budget.
        /// Taking the cache past its budget logs one warning.
        /// </summary>
        CompressedInMemory,
    }
}
