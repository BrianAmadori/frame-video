namespace Brian.FrameVideo
{
    /// <summary>
    /// The bake's LZ4 encoder, as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.
    /// Burst replaces calls to a <c>[BurstCompile]</c> method with native code (a Burst direct call), from any thread.
    /// </summary>
    /// <remarks>
    /// Burst compiles every Burst entry of a class as one group, and one error drops the whole group to managed code,
    /// so the LZ4 encoder keeps a class of its own, apart from Boludin's, as the decoders do.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoLz4HcBurst
    {
        /// <summary>
        /// Packs one LZ4 block at a high-compression level, as <see cref="FrameVideoLz4HcEncoder.Encode"/> does: the Burst-compiled entry point.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int EncodeLz4Hc(byte* source, int sourceLength, byte* destination, int destinationCapacity, int level, byte* state)
        {
            return FrameVideoLz4HcEncoder.Encode(source, sourceLength, destination, destinationCapacity, level, state);
        }

        /// <summary>
        /// Sets <paramref name="isBurst"/> to 1 when this call ran as Burst-compiled code, and to 0 when it ran as managed code,
        /// so a test can check that Burst takes the encoder's calls.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void IsBurst(ref int isBurst)
        {
            isBurst = 1;
            MarkManaged(ref isBurst);
        }

        /// <summary>Clears the flag. Burst removes calls to a <c>[BurstDiscard]</c> method, so only managed code runs it.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstDiscard]
#endif
        static void MarkManaged(ref int isBurst)
        {
            isBurst = 0;
        }
    }
}
