namespace Brian.FrameVideo
{
    /// <summary>Where a <see cref="FrameVideoSurface"/>'s own playback stands. Outside drivers, such as a Timeline track, don't change it.</summary>
    public enum FrameVideoPlaybackState
    {
        /// <summary>Not playing, at the start: frame 0, or the last frame at a negative speed. Also the state before the first play and after a disable.</summary>
        Stopped,

        /// <summary>The clock moves by the surface's speed every frame.</summary>
        Playing,

        /// <summary>Not playing, with the frame it stopped on still showing. Play continues from there.</summary>
        Paused,

        /// <summary>A Hold video reached its end in the direction it played, and holds that frame. Play starts it again from the start.</summary>
        Finished,
    }
}
