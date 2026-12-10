namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs baked frames into LZ4 blocks with <see cref="FrameVideoLz4HcEncoder"/>, a port of LZ4 1.9.4's high-compression encoder,
    /// as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise. The runtime decodes with <see cref="FrameVideoLz4Decoder"/>.
    /// </summary>
    /// <remarks>
    /// The port writes the same bytes as K4os.Compression.LZ4 1.3.8, which packed the bake's frames before, so existing streams stay valid.
    /// Under Unity's Mono, even without Burst, it packs about 2.6 times as fast as K4os did.
    /// Each thread keeps its own encoder state, so frames may pack on several threads at once.
    /// </remarks>
    static unsafe class FrameVideoLz4Encoder
    {
        /// <summary>
        /// LZ4's high-compression level 9. It packs BC1 frames 8 to 13 points smaller than the fast level, in the same block format, which decodes as fast.
        /// The levels above it saved under half a point on the measured videos.
        /// </summary>
        public const int Level = 9;

        /// <summary>
        /// The encoder's hash and chain tables, 256 KB, one per thread that packs. A thread pool thread keeps its own for as long as it lives.
        /// </summary>
        [System.ThreadStatic]
        static byte[] state;

        /// <summary>
        /// Packs <paramref name="sourceLength"/> bytes of <paramref name="source"/> into the first <paramref name="destinationLength"/> bytes of
        /// <paramref name="destination"/> as one LZ4 block, and returns the packed size, or 0 when the block doesn't fit.
        /// A <see cref="FrameVideoFramePacker"/>. Safe from several threads at once.
        /// </summary>
        public static int Pack(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            if (sourceLength <= 0 || destinationLength <= 0)
                return 0;

            if (state == null)
                state = new byte[FrameVideoLz4HcEncoder.StateSize];

            fixed (byte* from = source)
            fixed (byte* to = destination)
            fixed (byte* tables = state)
            {
                return FrameVideoLz4HcBurst.EncodeLz4Hc(from, sourceLength, to, destinationLength, Level, tables);
            }
        }

        /// <summary>The largest packed size of <paramref name="sourceLength"/> bytes, for a destination that always fits.</summary>
        public static int MaximumPackedSize(int sourceLength)
        {
            return FrameVideoLz4HcEncoder.CompressBound(sourceLength);
        }
    }
}
