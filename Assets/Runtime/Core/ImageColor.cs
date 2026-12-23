namespace Brian.FrameVideo
{
    /// <summary>Whether an image folder holds display color, or linear light that an encode converts first.</summary>
    public enum ImageColor
    {
        /// <summary>Display color, 8 or 16 bits per channel: PNG, JPG, TGA and TIFF.</summary>
        Srgb,

        /// <summary>Linear light in floats, often above 1: EXR.</summary>
        Linear,
    }
}
