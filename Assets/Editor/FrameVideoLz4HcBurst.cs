namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs <see cref="FrameVideoLz4HcEncoder"/> as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.
    /// </summary>
    /// <remarks>
    /// Burst replaces calls to a <c>[BurstCompile]</c> method with native code (a Burst direct call), from any thread.
    /// The LZ4 encoder must keep a class of its own, because Burst compiles all the entry points of a class as one group,
    /// and one error drops the whole group to managed code.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoLz4HcBurst
    {
        /// <summary>
        /// Packs one LZ4 block like <see cref="FrameVideoLz4HcEncoder.Encode(byte*, int, byte*, int, int, byte*)"/>, through Burst.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int EncodeLz4Hc(byte* source, int sourceLength, byte* destination, int destinationCapacity, int level, byte* state)
        {
            return FrameVideoLz4HcEncoder.Encode(source, sourceLength, destination, destinationCapacity, level, state);
        }

        /// <summary>Sets <paramref name="isBurst"/> to 1 in Burst-compiled code, and to 0 in managed code.</summary>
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
