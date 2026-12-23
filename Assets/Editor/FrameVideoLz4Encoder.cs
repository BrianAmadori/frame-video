namespace Brian.FrameVideo
{
    /// <summary>Packs baked frames into LZ4 blocks with <see cref="FrameVideoLz4HcEncoder"/>, a port of LZ4 1.9.4's high-compression encoder.</summary>
    /// <remarks>
    /// Runs as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.
    /// <see cref="FrameVideoLz4Decoder"/> unpacks the frames.
    /// The port writes the same bytes as K4os.Compression.LZ4 1.3.8, which packed the bake's frames before it.
    /// Under Unity's Mono, even without Burst, it packs about 2.6 times as fast as K4os did.
    /// Each thread keeps its own encoder state, so several threads can pack frames at once.
    /// </remarks>
    static unsafe class FrameVideoLz4Encoder
    {
        /// <summary>The level that packs the frames, LZ4's high-compression level 9.</summary>
        /// <remarks>
        /// It packs BC1 frames 8 to 13 points smaller than the fast level, and they unpack as fast.
        /// The levels above it saved under half a point on the measured videos.
        /// </remarks>
        public const int Level = 9;

        /// <summary>The encoder's hash and chain tables, 256 KB per thread.</summary>
        /// <remarks>A thread pool thread keeps its own for as long as it lives.</remarks>
        [System.ThreadStatic]
        static byte[] state;

        /// <summary>
        /// Packs <paramref name="source"/> into <paramref name="destination"/> as one LZ4 block. Returns the packed size, or 0 when it doesn't fit.
        /// </summary>
        /// <remarks>
        /// Writes only to the first <paramref name="destinationLength"/> bytes of <paramref name="destination"/>. Several threads can call it at once.
        /// Matches the <see cref="FrameVideoFramePacker"/> delegate.
        /// </remarks>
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

        /// <summary>Returns the largest size that <paramref name="sourceLength"/> bytes can pack to.</summary>
        public static int MaximumPackedSize(int sourceLength)
        {
            return FrameVideoLz4HcEncoder.CompressBound(sourceLength);
        }
    }
}
