namespace Brian.FrameVideo
{
    /// <summary>
    /// The color step an encode of linear float images takes before the frames become 8-bit video: an exposure, then the sRGB curve.
    /// <see cref="FfmpegArguments.LinearToSrgbFilters"/> turns it into ffmpeg filters.
    /// </summary>
    public sealed class LinearToSrgb
    {
        /// <summary>Stops of light added before the curve: +1 doubles the light, -1 halves it. Light still above 1 after it clips to white.</summary>
        public float exposure;

        /// <summary>True when the images have alpha. EXR stores color premultiplied by alpha, so the color is divided by alpha first.</summary>
        public bool unpremultiplies;
    }
}
