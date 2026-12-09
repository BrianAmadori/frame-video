namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs <see cref="FrameVideoLz4Decoder"/> as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.
    /// Burst replaces calls to its <c>[BurstCompile]</c> methods with native code (a Burst direct call), from any thread.
    /// </summary>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    public static unsafe class FrameVideoFrameUnpacker
    {
        /// <summary>True when the package was compiled with Burst installed, which defines FRAME_VIDEO_BURST.</summary>
#if FRAME_VIDEO_BURST
        public const bool HasBurst = true;
#else
        public const bool HasBurst = false;
#endif

        /// <summary>
        /// Decodes one LZ4 block, as <see cref="FrameVideoLz4Decoder.Decode(byte*, int, byte*, int, int)"/> does.
        /// Returns the bytes written, or -1 when the block is malformed or doesn't fit.
        /// A <paramref name="destinationCapacity"/> at least <see cref="FrameVideoLz4Decoder.Slack"/> bytes past <paramref name="destinationLength"/>
        /// turns on the fast whole-step copies.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity)
        {
            return FrameVideoLz4Decoder.Decode(source, sourceLength, destination, destinationLength, destinationCapacity);
        }

        /// <summary>
        /// Decodes <paramref name="sourceLength"/> bytes of one LZ4 block from <paramref name="source"/> into the first
        /// <paramref name="destinationLength"/> bytes of <paramref name="destination"/>, through <see cref="Decode(byte*, int, byte*, int, int)"/>.
        /// The rest of the array serves as slack, so an array <see cref="FrameVideoLz4Decoder.Slack"/> bytes longer than the frame decodes fastest,
        /// and the bytes past <paramref name="destinationLength"/> are left undefined.
        /// </summary>
        public static int Decode(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            bool fitsArrays = sourceLength > 0 && sourceLength <= source.Length && destinationLength >= 0 && destinationLength <= destination.Length;
            if (!fitsArrays)
                return -1;

            fixed (byte* from = source)
            {
                fixed (byte* to = destination)
                {
                    return Decode(from, sourceLength, to, destinationLength, destination.Length);
                }
            }
        }

        /// <summary>
        /// Sets <paramref name="isBurst"/> to 1 when this call ran as Burst-compiled code, and to 0 when it ran as managed code.
        /// Burst removes the call to <see cref="MarkManaged"/>, so only managed code clears the flag.
        /// An int, not a bool, so the flag crosses from managed to native code with no marshalling.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void IsBurst(ref int isBurst)
        {
            isBurst = 1;
            MarkManaged(ref isBurst);
        }

#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstDiscard]
#endif
        static void MarkManaged(ref int isBurst)
        {
            isBurst = 0;
        }
    }
}
