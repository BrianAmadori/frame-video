namespace Brian.FrameVideo
{
    /// <summary>
    /// The BC7 rate-distortion pass, <see cref="FrameVideoBc7Rdo.Apply"/>, as Burst-compiled code when com.unity.burst is installed,
    /// and as managed code otherwise. The bake runs it on each frame before LZ4 packs the frame.
    /// </summary>
    /// <remarks>
    /// Burst compiles every Burst entry of a class as one group, and one error drops the whole group to managed code,
    /// so the pass keeps a class of its own, apart from the BC1 pass's, Boludin's and the LZ4 encoder's.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoBc7RdoBurst
    {
        /// <summary>See <see cref="FrameVideoBc7Rdo.Apply"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Apply(byte* blocks, byte* pixels, int blockCount, int lambda, byte* scratch)
        {
            return FrameVideoBc7Rdo.Apply(blocks, pixels, blockCount, lambda, scratch);
        }

        /// <summary>
        /// Sets <paramref name="isBurst"/> to 1 when this call ran as Burst-compiled code, and to 0 when it ran as managed code,
        /// so a test can check that Burst takes the pass's calls.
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
