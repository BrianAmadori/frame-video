namespace Brian.FrameVideo
{
    /// <summary>
    /// What a frame video shows once its playback time passes the last frame.
    /// </summary>
    public enum FrameVideoWrap
    {
        /// <summary>Keep showing the last frame.</summary>
        Hold,

        /// <summary>Start again from the first frame.</summary>
        Loop,
    }
}
