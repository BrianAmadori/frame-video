namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs the loops of <see cref="FrameVideoBoludinKernels"/> as Burst-compiled code when com.unity.burst is installed,
    /// and as managed code otherwise.
    /// </summary>
    /// <remarks>
    /// Burst replaces calls to a <c>[BurstCompile]</c> method with native code (a Burst direct call), from any thread and through delegates too.
    /// Keep only these entries here, apart from the LZ4 encoder's, and create the kernels object that wraps them in another class.
    /// Burst compiles all the entries of a class as one group, and one error drops the whole group to managed code.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    static unsafe class FrameVideoBoludinBurst
    {
        /// <summary>See <see cref="FrameVideoBoludinKernels.SplitUses"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int SplitUses(byte* frame, int start, int frameSize, int blockSize, int partCount, uint* uses, int* partStarts, int* cursors)
        {
            return FrameVideoBoludinKernels.SplitUses(frame, start, frameSize, blockSize, partCount, uses, partStarts, cursors);
        }

        /// <summary>See <see cref="FrameVideoBoludinKernels.AddWords"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int AddWords(uint* words, int count, uint* tableWords, int* tableCounts, int capacity, int* used)
        {
            return FrameVideoBoludinKernels.AddWords(words, count, tableWords, tableCounts, capacity, used);
        }

        /// <summary>See <see cref="FrameVideoBoludinKernels.Rehash"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void Rehash(uint* oldWords, int* oldCounts, int oldCapacity, uint* newWords, int* newCounts, int newCapacity)
        {
            FrameVideoBoludinKernels.Rehash(oldWords, oldCounts, oldCapacity, newWords, newCounts, newCapacity);
        }

        /// <summary>See <see cref="FrameVideoBoludinKernels.EncodeWords"/>.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int EncodeWords(uint* words, int storedCount, int kindCount, byte* codes, byte* destination, int cursor,
            uint* positionWords, int* positionValues, int positionMask)
        {
            return FrameVideoBoludinKernels.EncodeWords(words, storedCount, kindCount, codes, destination, cursor, positionWords, positionValues, positionMask);
        }

        /// <summary>Sets <paramref name="isBurst"/> to 1 in Burst-compiled code, and to 0 in managed code.</summary>
        /// <remarks>It is there to test that Burst takes Boludin's calls.</remarks>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void IsBurst(ref int isBurst)
        {
            isBurst = 1;
            MarkManaged(ref isBurst);
        }

        /// <summary>Clears the flag in managed code only, because Burst removes calls to a <c>[BurstDiscard]</c> method.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstDiscard]
#endif
        static void MarkManaged(ref int isBurst)
        {
            isBurst = 0;
        }
    }
}
