namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs <see cref="FrameVideoBc1Rdo"/> as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.
    /// </summary>
    /// <remarks>
    /// The pass must keep a class of its own, because Burst compiles all the entry points of a class as one group,
    /// and one error drops the whole group to managed code.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoBc1RdoBurst
    {
        /// <summary>Runs <see cref="FrameVideoBc1Rdo.Apply"/> through Burst.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Apply(byte* blocks, byte* pixels, int blockCount, int lambda, int hasAlpha, byte* scratch)
        {
            return FrameVideoBc1Rdo.Apply(blocks, pixels, blockCount, lambda, hasAlpha, scratch);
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
