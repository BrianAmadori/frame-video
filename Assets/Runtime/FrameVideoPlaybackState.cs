namespace Brian.FrameVideo
{
    /// <summary>The playback state of a <see cref="FrameVideoSurface"/>'s own video. A track, an Animator or Show don't change it.</summary>
    public enum FrameVideoPlaybackState
    {
        /// <summary>Not playing, with the clock at the start. Also the state before the first play and after a disable.</summary>
        /// <remarks>The start is frame 0, or the last frame at a negative speed.</remarks>
        Stopped,

        /// <summary>The clock moves every frame at the surface's speed, unless a track or a Show call picks the frame.</summary>
        Playing,

        /// <summary>Not playing, and the frame stays on screen. Play continues from there.</summary>
        Paused,

        /// <summary>A Hold video played to its end and stays on that frame. Play starts it again.</summary>
        Finished,
    }
}
