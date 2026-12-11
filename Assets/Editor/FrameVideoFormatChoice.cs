namespace Brian.FrameVideo
{
    /// <summary>
    /// Picks the block format a video bakes to, from its <see cref="FrameVideo.format"/> setting and its source. Every bake and every
    /// inspector that asks "which format will this be" goes through here, so a new format, or a choice that depends on the build target,
    /// changes one place.
    /// </summary>
    static class FrameVideoFormatChoice
    {
        /// <summary>
        /// The format a video bakes to: the one <paramref name="requested"/> names, or for <see cref="FrameVideoFormat.Auto"/>,
        /// BC7 when the source has alpha and BC1 otherwise.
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
        /// The format <paramref name="video"/> baked to, or false when it isn't baked or its texture format isn't one a stream holds.
        /// </summary>
        public static bool TryBaked(FrameVideo video, out FrameVideoBlockFormat format)
        {
            format = default;
            return video != null && video.isBaked && FrameVideoBlockFormat.TryOf((int)video.textureFormat, out format);
        }
    }
}
