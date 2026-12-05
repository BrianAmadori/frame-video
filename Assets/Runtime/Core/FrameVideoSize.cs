using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Sizes a baked frame from its source's size and the frame video's largest allowed size.
    /// </summary>
    public static class FrameVideoSize
    {
        /// <summary>
        /// Scales <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> down, keeping its aspect,
        /// until its larger side is at most <paramref name="maxSize"/>. A source that already fits keeps its size.
        /// Each side rounds to the nearest whole pixel, and is at least 1.
        /// </summary>
        public static void Fit(int sourceWidth, int sourceHeight, int maxSize, out int width, out int height)
        {
            float scale = Math.Min(1f, (float)maxSize / Math.Max(sourceWidth, sourceHeight));
            width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        }
    }
}
