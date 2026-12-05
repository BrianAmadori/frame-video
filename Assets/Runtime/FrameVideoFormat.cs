namespace Brian.FrameVideo
{
    /// <summary>
    /// The GPU block-compressed format a frame video bakes its frames into.
    /// </summary>
    public enum FrameVideoFormat
    {
        /// <summary>BC7 when any source pixel has alpha below 255, otherwise BC1.</summary>
        Auto,

        /// <summary>BC1 (DXT1): 8 bytes per 4x4 block, no alpha.</summary>
        BC1,

        /// <summary>BC7: 16 bytes per 4x4 block, with alpha.</summary>
        BC7,
    }
}
