namespace Brian.FrameVideo
{
    /// <summary>
    /// Sizes the padding a bake adds so a frame splits into whole 4x4 blocks, and the UV rectangle that crops it away.
    /// The padding goes on the right and top edges, so the source picture keeps the bottom-left corner.
    /// </summary>
    public static class FrameVideoPadding
    {
        /// <summary>
        /// Returns <paramref name="size"/> rounded up to the next multiple of 4.
        /// </summary>
        public static int PadToBlock(int size)
        {
            int blockPixels = FrameVideoBlockMap.BlockPixels;
            return (size + blockPixels - 1) / blockPixels * blockPixels;
        }

        /// <summary>
        /// Returns the fraction of a padded frame's width or height that the source picture covers:
        /// the UV width or height that shows the picture without its padding.
        /// </summary>
        public static float ContentUvSize(int contentSize, int paddedSize)
        {
            return (float)contentSize / paddedSize;
        }
    }
}
