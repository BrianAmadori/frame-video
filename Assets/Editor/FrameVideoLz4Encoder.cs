using K4os.Compression.LZ4;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs baked frames into LZ4 blocks with K4os.Compression.LZ4 1.3.8, the bundled editor-only plugin. The runtime never references K4os:
    /// it decodes with <see cref="FrameVideoLz4Decoder"/>.
    /// </summary>
    static class FrameVideoLz4Encoder
    {
        /// <summary>
        /// LZ4's high-compression level 9. It packs BC1 frames 8 to 13 points smaller than the fast level, in the same block format, which decodes as fast.
        /// The levels above it saved under half a point on the measured videos.
        /// </summary>
        public const LZ4Level Level = LZ4Level.L09_HC;

        /// <summary>
        /// Packs <paramref name="sourceLength"/> bytes of <paramref name="source"/> into the first <paramref name="destinationLength"/> bytes of
        /// <paramref name="destination"/> as one LZ4 block, and returns the packed size, or a negative number when the block doesn't fit.
        /// A <see cref="FrameVideoFramePacker"/>.
        /// </summary>
        public static int Pack(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            return LZ4Codec.Encode(source, 0, sourceLength, destination, 0, destinationLength, Level);
        }

        /// <summary>The largest packed size of <paramref name="sourceLength"/> bytes, for a destination that always fits.</summary>
        public static int MaximumPackedSize(int sourceLength)
        {
            return LZ4Codec.MaximumOutputSize(sourceLength);
        }
    }
}
