using K4os.Compression.LZ4;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs baked frames into LZ4 blocks with K4os.Compression.LZ4 1.3.8. Editor only: the runtime never references K4os.
    /// </summary>
    static class FrameVideoLz4Encoder
    {
        /// <summary>LZ4's high-compression level 9, the level the plan picks. It writes the same block format the fast level writes, decoded as fast.</summary>
        public const LZ4Level DefaultLevel = LZ4Level.L09_HC;

        /// <summary>
        /// Packs <paramref name="sourceLength"/> bytes of <paramref name="source"/> into the first <paramref name="destinationLength"/> bytes
        /// of <paramref name="destination"/> as one LZ4 block, and returns the packed size, or a negative number when it doesn't fit.
        /// </summary>
        public static int Pack(byte[] source, int sourceLength, byte[] destination, int destinationLength, LZ4Level level = DefaultLevel)
        {
            return LZ4Codec.Encode(source, 0, sourceLength, destination, 0, destinationLength, level);
        }

        /// <summary>The largest packed size of <paramref name="sourceLength"/> bytes, for a destination that always fits.</summary>
        public static int MaximumPackedSize(int sourceLength)
        {
            return LZ4Codec.MaximumOutputSize(sourceLength);
        }
    }
}
