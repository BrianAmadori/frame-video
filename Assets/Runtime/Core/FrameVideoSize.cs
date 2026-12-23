using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Sizes a baked frame from the size of its source and the largest size allowed.
    /// </summary>
    public static class FrameVideoSize
    {
        /// <summary>
        /// Scales a source size down until its larger side is at most <paramref name="maxSize"/>, and keeps its aspect ratio.
        /// </summary>
        /// <remarks>
        /// A source that already fits keeps its size. Each side rounds to the nearest whole pixel, and is at least 1.
        /// </remarks>
        public static void Fit(int sourceWidth, int sourceHeight, int maxSize, out int width, out int height)
        {
            float scale = Math.Min(1f, (float)maxSize / Math.Max(sourceWidth, sourceHeight));
            width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        }
    }
}
