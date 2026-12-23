namespace Brian.FrameVideo
{
    /// <summary>Picks the block format that a video bakes to, from its <see cref="FrameVideo.format"/> setting and source.</summary>
    /// <remarks>
    /// Always get the format from here, so a new format, or a choice that depends on the build target, only changes one place.
    /// </remarks>
    static class FrameVideoFormatChoice
    {
        /// <summary>
        /// Returns the block format for the <paramref name="requested"/> setting.
        /// <see cref="FrameVideoFormat.Auto"/> picks BC7 when the source has alpha, and BC1 otherwise.
        /// </summary>
        public static FrameVideoBlockFormat Pick(FrameVideoFormat requested, bool sourceHasAlpha)
        {
            switch (requested)
            {
                case FrameVideoFormat.BC1:
                    return FrameVideoBlockFormat.Bc1;

                case FrameVideoFormat.BC7:
                    return FrameVideoBlockFormat.Bc7;

                default:
                    return sourceHasAlpha ? FrameVideoBlockFormat.Bc7 : FrameVideoBlockFormat.Bc1;
            }
        }

        /// <summary>
        /// Gets the block format that <paramref name="video"/> baked to. Returns false when it isn't baked or its format is unknown.
        /// </summary>
        public static bool TryBaked(FrameVideo video, out FrameVideoBlockFormat format)
        {
            format = default;
            return video != null && video.isBaked && FrameVideoBlockFormat.TryOf((int)video.textureFormat, out format);
        }
    }
}
