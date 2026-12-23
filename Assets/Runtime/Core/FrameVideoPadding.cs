namespace Brian.FrameVideo
{
    /// <summary>
    /// Sizes the padding that splits a frame into whole blocks, and the UV rectangle that crops it away.
    /// </summary>
    /// <remarks>
    /// The padding goes on the right and top edges, so the picture stays in the bottom-left corner.
    /// </remarks>
    public static class FrameVideoPadding
    {
        /// <summary>
        /// Returns <paramref name="size"/> rounded up to a multiple of 4.
        /// </summary>
        public static int PadToBlock(int size)
        {
            int blockPixels = FrameVideoBlockMap.BlockPixels;
            return (size + blockPixels - 1) / blockPixels * blockPixels;
        }

        /// <summary>
        /// Returns the UV width or height that shows the picture without its padding.
        /// </summary>
        public static float ContentUvSize(int contentSize, int paddedSize)
        {
            return (float)contentSize / paddedSize;
        }
    }
}
