namespace Brian.FrameVideo
{
    /// <summary>
    /// What a frame video does at its end.
    /// </summary>
    public enum FrameVideoWrap
    {
        /// <summary>Stays on the last frame, or on frame 0 when it plays backward.</summary>
        Hold,

        /// <summary>Starts again from the first frame, or from the last one when it plays backward.</summary>
        Loop,
    }
}
