namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs the loops of the motion search as Burst code when com.unity.burst is installed, and as managed code otherwise.
    /// </summary>
    /// <remarks>
    /// Both give the same bytes, because the loops only use integer math.
    /// Keep only the motion loops in this class. Burst compiles all the entry points of a class as one group,
    /// so an error in one of them drops the whole group to managed code.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoMotionBurst
    {
        /// <summary>The kernels that make <see cref="FrameVideoMotionField.Build"/> run these loops.</summary>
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

        /// <summary>Sets <paramref name="isBurst"/> to 1 when it runs as Burst code, or to 0 otherwise.</summary>
        /// <remarks>The motion loops run the same way, because Burst compiles them in the same group.</remarks>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void IsBurst(ref int isBurst)
        {
            isBurst = 1;
            MarkManaged(ref isBurst);
        }

        /// <summary>Clears the flag. Only managed code runs it, because Burst removes the calls to a <c>[BurstDiscard]</c> method.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstDiscard]
#endif
        static void MarkManaged(ref int isBurst)
        {
            isBurst = 0;
        }
    }
}
