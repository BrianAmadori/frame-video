namespace Brian.FrameVideo
{
    /// <summary>
    /// The color step that turns linear float images into display color before they become 8-bit frames: an exposure, then the sRGB curve.
    /// <see cref="FfmpegArguments.LinearToSrgbFilters"/> turns it into ffmpeg filters.
    /// </summary>
    public sealed class LinearToSrgb
    {
        /// <summary>Stops of light added before the curve: +1 doubles the light, -1 halves it. Light still above 1 after it clips to white.</summary>
        public float exposure;

        /// <summary>True when the images have alpha. The color is then divided by alpha first, because EXR stores it premultiplied.</summary>
        public bool unpremultiplies;
    }
}
