namespace Brian.FrameVideo
{
    /// <summary>Whether a stream file plays from disk or from memory, like an audio clip's Load Type.</summary>
    /// <remarks>The Compressed In Memory option of a surface overrides it.</remarks>
    public enum FrameVideoLoadType
    {
        /// <summary>Loads the file into memory once a second reader opens it, if it fits both limits.</summary>
        /// <remarks>
        /// The limits are the per-file limit and the budget in Project Settings > Frame Video. A file past either one plays from disk.
        /// </remarks>
        Auto,

        /// <summary>Plays from disk, or from memory when another reader already started to load the file.</summary>
        /// <remarks>A reader that opened the file before the load keeps reading from disk.</remarks>
        Streaming,

        /// <summary>Plays from memory, where the frames stay packed. Loads the file even past the limits.</summary>
        /// <remarks>The first reader loads the file. Logs one warning when the cache goes past its budget.</remarks>
        CompressedInMemory,
    }
}
