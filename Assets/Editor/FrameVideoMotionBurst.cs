namespace Brian.FrameVideo
{
    /// <summary>
    /// The motion search's loops, <see cref="FrameVideoMotion.SearchRow"/> and <see cref="FrameVideoMotion.Rebuild"/>, as Burst-compiled code
    /// when com.unity.burst is installed, and as managed code otherwise. Both give the same bytes, since the loops use integer math only.
    /// </summary>
    /// <remarks>
    /// Burst compiles every Burst entry of a class as one group, and one error drops the whole group to managed code,
    /// so the motion loops keep a class of their own.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoMotionBurst
    {
        /// <summary>The kernels the bake passes to <see cref="FrameVideoMotionField.Build"/>.</summary>
        public static readonly FrameVideoMotionKernels Kernels = new FrameVideoMotionKernels(SearchRow, Rebuild);

        /// <summary>See <see cref="FrameVideoMotion.SearchRow"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void SearchRow(byte* a, byte* b, byte* quarterA, byte* quarterB, int width, int height, int blockSize, int searchRange, int row,
            sbyte* vectorsX, sbyte* vectorsY)
        {
            FrameVideoMotion.SearchRow(a, b, quarterA, quarterB, width, height, blockSize, searchRange, row, vectorsX, vectorsY);
        }

        /// <summary>See <see cref="FrameVideoMotion.Rebuild"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void Rebuild(byte* a, byte* b, int width, int height, sbyte* vectorsX, sbyte* vectorsY, byte* warps, int blockSize,
            int tNumerator, int tDenominator, int firstRow, int rowCount, byte* destination)
        {
            FrameVideoMotion.Rebuild(a, b, width, height, vectorsX, vectorsY, warps, blockSize, tNumerator, tDenominator, firstRow, rowCount, destination);
        }

        /// <summary>
        /// Sets <paramref name="isBurst"/> to 1 when this call ran as Burst-compiled code, and to 0 when it ran as managed code,
        /// so a test can check that Burst takes the motion loops' calls.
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
