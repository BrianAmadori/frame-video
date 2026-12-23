namespace Brian.FrameVideo
{
    /// <summary>The block format setting of a frame video.</summary>
    public enum FrameVideoFormat
    {
        /// <summary>BC7 when the source video has alpha, otherwise BC1.</summary>
        Auto,

        /// <summary>BC1 (DXT1): 8 bytes per 4x4 block, no alpha.</summary>
        BC1,

        /// <summary>BC7: 16 bytes per 4x4 block, with alpha.</summary>
        BC7,
    }
}
