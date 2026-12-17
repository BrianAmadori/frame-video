namespace Brian.FrameVideo
{
    /// <summary>What the pixels of an image folder's images hold, which decides whether an encode turns them into display color first.</summary>
    public enum ImageColor
    {
        /// <summary>Display color, 8 or 16 bits per channel: PNG, JPG, TGA and TIFF.</summary>
        Srgb,

        /// <summary>Scene light in floats, often above 1: EXR.</summary>
        Linear,
    }
}
