namespace Brian.FrameVideo
{
    /// <summary>
    /// Decodes BC7 blocks on the CPU, all eight modes, as the format's specification lays them out.
    /// A rate-distortion pass over BC7 blocks needs it to weigh each candidate block's error against the pixels the encoder was given.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A block's mode is the position of the lowest set bit of its first byte. A first byte of 0 is the reserved mode, which decodes to
    /// transparent black. Then come the partition, the rotation and the index selection, as the mode has them, the endpoints channel by channel
    /// (red for every endpoint, then green, blue and alpha), the P-bits, and the indices. Each subset's first pixel in the partition, its anchor,
    /// stores its index with one bit less.
    /// </para>
    /// <para>
    /// The code is plain pointer code over ints, with read-only tables and no managed objects, so Burst compiles it, and plain dotnet builds it.
    /// </para>
    /// </remarks>
    public static unsafe class FrameVideoBc7Decoder
    {
        /// <summary>The size of a BC7 block.</summary>
        public const int BlockBytes = 16;

        /// <summary>The size of one decoded block: 16 RGBA32 pixels, 4 rows of 4.</summary>
        public const int BlockPixelBytes = 64;

        // Per mode 0 to 7: subsets, partition bits, rotation bits, index selection bits, color bits, alpha bits,
        // a P-bit per endpoint, a P-bit per subset, index bits, second index bits.
        static readonly byte[] Subsets = { 3, 2, 3, 2, 1, 1, 1, 2 };
        static readonly byte[] PartitionBits = { 4, 6, 6, 6, 0, 0, 0, 6 };
        static readonly byte[] RotationBits = { 0, 0, 0, 0, 2, 2, 0, 0 };
        static readonly byte[] IndexSelectionBits = { 0, 0, 0, 0, 1, 0, 0, 0 };
        static readonly byte[] ColorBits = { 4, 6, 5, 7, 5, 7, 7, 5 };
        static readonly byte[] AlphaBits = { 0, 0, 0, 0, 6, 8, 7, 5 };
        static readonly byte[] EndpointPBits = { 1, 0, 0, 1, 0, 0, 1, 1 };
        static readonly byte[] SubsetPBits = { 0, 1, 0, 0, 0, 0, 0, 0 };
        static readonly byte[] IndexBits = { 3, 3, 2, 2, 2, 2, 4, 2 };
        static readonly byte[] SecondIndexBits = { 0, 0, 0, 0, 3, 2, 0, 0 };

        // The interpolation weights out of 64 for 2-, 3- and 4-bit indices, at offsets 0, 4 and 12.
        static readonly byte[] Weights =
        {
            0, 21, 43, 64,
            0, 9, 18, 27, 37, 46, 55, 64,
            0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64,
        };

        // The subset of each pixel in the 64 two-subset partitions, 16 pixels each, row by row.
        static readonly byte[] Partitions2 =
        {
            0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1,
            0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1,
            0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1,
            0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 1,
            0, 0, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1,
            0, 0, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1,
            0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1,
            0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 1, 1, 1, 1,
            0, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0,
            0, 1, 1, 1, 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0,
            0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0,
            0, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 0, 1,
            0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0,
            0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0,
            0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0,
            0, 0, 1, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 0, 0,
            0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 0,
            0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0,
            0, 1, 1, 1, 0, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 0,
            0, 0, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0, 0,
            0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1,
            0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1,
            0, 1, 0, 1, 1, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1, 0,
            0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0,
            0, 0, 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 0, 0,
            0, 1, 0, 1, 0, 1, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0,
            0, 1, 1, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1, 0, 0, 1,
            0, 1, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0, 0, 1, 0, 1,
            0, 1, 1, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0,
            0, 0, 0, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 0, 0, 0,
            0, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0,
            0, 0, 1, 1, 1, 0, 1, 1, 1, 1, 0, 1, 1, 1, 0, 0,
            0, 1, 1, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0, 1, 1, 0,
            0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1,
            0, 1, 1, 0, 0, 1, 1, 0, 1, 0, 0, 1, 1, 0, 0, 1,
            0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 0,
            0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            0, 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0,
            0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0,
            0, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1,
            0, 0, 1, 1, 0, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1,
            0, 1, 1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0,
            0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0, 0, 1, 1, 0,
            0, 1, 1, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 1,
            0, 1, 1, 0, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0, 0, 1,
            0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 0, 0, 0, 0, 1,
            0, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1,
            0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1,
            0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0,
            0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0,
            0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 1, 1, 1,
        };

        // The subset of each pixel in the 64 three-subset partitions.
        static readonly byte[] Partitions3 =
        {
            0, 0, 1, 1, 0, 0, 1, 1, 0, 2, 2, 1, 2, 2, 2, 2,
            0, 0, 0, 1, 0, 0, 1, 1, 2, 2, 1, 1, 2, 2, 2, 1,
            0, 0, 0, 0, 2, 0, 0, 1, 2, 2, 1, 1, 2, 2, 1, 1,
            0, 2, 2, 2, 0, 0, 2, 2, 0, 0, 1, 1, 0, 1, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 2, 2, 1, 1, 2, 2,
            0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 2, 2, 0, 0, 2, 2,
            0, 0, 2, 2, 0, 0, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1,
            0, 0, 1, 1, 0, 0, 1, 1, 2, 2, 1, 1, 2, 2, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
            0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2,
            0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2,
            0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2,
            0, 1, 1, 2, 0, 1, 1, 2, 0, 1, 1, 2, 0, 1, 1, 2,
            0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 2,
            0, 0, 1, 1, 0, 1, 1, 2, 1, 1, 2, 2, 1, 2, 2, 2,
            0, 0, 1, 1, 2, 0, 0, 1, 2, 2, 0, 0, 2, 2, 2, 0,
            0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 2, 1, 1, 2, 2,
            0, 1, 1, 1, 0, 0, 1, 1, 2, 0, 0, 1, 2, 2, 0, 0,
            0, 0, 0, 0, 1, 1, 2, 2, 1, 1, 2, 2, 1, 1, 2, 2,
            0, 0, 2, 2, 0, 0, 2, 2, 0, 0, 2, 2, 1, 1, 1, 1,
            0, 1, 1, 1, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2,
            0, 0, 0, 1, 0, 0, 0, 1, 2, 2, 2, 1, 2, 2, 2, 1,
            0, 0, 0, 0, 0, 0, 1, 1, 0, 1, 2, 2, 0, 1, 2, 2,
            0, 0, 0, 0, 1, 1, 0, 0, 2, 2, 1, 0, 2, 2, 1, 0,
            0, 1, 2, 2, 0, 1, 2, 2, 0, 0, 1, 1, 0, 0, 0, 0,
            0, 0, 1, 2, 0, 0, 1, 2, 1, 1, 2, 2, 2, 2, 2, 2,
            0, 1, 1, 0, 1, 2, 2, 1, 1, 2, 2, 1, 0, 1, 1, 0,
            0, 0, 0, 0, 0, 1, 1, 0, 1, 2, 2, 1, 1, 2, 2, 1,
            0, 0, 2, 2, 1, 1, 0, 2, 1, 1, 0, 2, 0, 0, 2, 2,
            0, 1, 1, 0, 0, 1, 1, 0, 2, 0, 0, 2, 2, 2, 2, 2,
            0, 0, 1, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 0, 1, 1,
            0, 0, 0, 0, 2, 0, 0, 0, 2, 2, 1, 1, 2, 2, 2, 1,
            0, 0, 0, 0, 0, 0, 0, 2, 1, 1, 2, 2, 1, 2, 2, 2,
            0, 2, 2, 2, 0, 0, 2, 2, 0, 0, 1, 2, 0, 0, 1, 1,
            0, 0, 1, 1, 0, 0, 1, 2, 0, 0, 2, 2, 0, 2, 2, 2,
            0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 0,
            0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 0, 0, 0, 0,
            0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0,
            0, 1, 2, 0, 2, 0, 1, 2, 1, 2, 0, 1, 0, 1, 2, 0,
            0, 0, 1, 1, 2, 2, 0, 0, 1, 1, 2, 2, 0, 0, 1, 1,
            0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 0, 0, 0, 0, 1, 1,
            0, 1, 0, 1, 0, 1, 0, 1, 2, 2, 2, 2, 2, 2, 2, 2,
            0, 0, 0, 0, 0, 0, 0, 0, 2, 1, 2, 1, 2, 1, 2, 1,
            0, 0, 2, 2, 1, 1, 2, 2, 0, 0, 2, 2, 1, 1, 2, 2,
            0, 0, 2, 2, 0, 0, 1, 1, 0, 0, 2, 2, 0, 0, 1, 1,
            0, 2, 2, 0, 1, 2, 2, 1, 0, 2, 2, 0, 1, 2, 2, 1,
            0, 1, 0, 1, 2, 2, 2, 2, 2, 2, 2, 2, 0, 1, 0, 1,
            0, 0, 0, 0, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1,
            0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 2, 2, 2, 2,
            0, 2, 2, 2, 0, 1, 1, 1, 0, 2, 2, 2, 0, 1, 1, 1,
            0, 0, 0, 2, 1, 1, 1, 2, 0, 0, 0, 2, 1, 1, 1, 2,
            0, 0, 0, 0, 2, 1, 1, 2, 2, 1, 1, 2, 2, 1, 1, 2,
            0, 2, 2, 2, 0, 1, 1, 1, 0, 1, 1, 1, 0, 2, 2, 2,
            0, 0, 0, 2, 1, 1, 1, 2, 1, 1, 1, 2, 0, 0, 0, 2,
            0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 2, 2, 2, 2,
            0, 0, 0, 0, 0, 0, 0, 0, 2, 1, 1, 2, 2, 1, 1, 2,
            0, 1, 1, 0, 0, 1, 1, 0, 2, 2, 2, 2, 2, 2, 2, 2,
            0, 0, 2, 2, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 2, 2,
            0, 0, 2, 2, 1, 1, 2, 2, 1, 1, 2, 2, 0, 0, 2, 2,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 1, 1, 2,
            0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 1,
            0, 2, 2, 2, 1, 2, 2, 2, 0, 2, 2, 2, 1, 2, 2, 2,
            0, 1, 0, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
            0, 1, 1, 1, 2, 0, 1, 1, 2, 2, 0, 1, 2, 2, 2, 0,
        };

        // The anchor pixel of subset 1 in each two-subset partition.
        static readonly byte[] Anchors2 =
        {
            15, 15, 15, 15, 15, 15, 15, 15,
            15, 15, 15, 15, 15, 15, 15, 15,
            15, 2, 8, 2, 2, 8, 8, 15,
            2, 8, 2, 2, 8, 8, 2, 2,
            15, 15, 6, 8, 2, 8, 15, 15,
            2, 8, 2, 2, 2, 15, 15, 6,
            6, 2, 6, 8, 15, 15, 2, 2,
            15, 15, 15, 15, 15, 2, 2, 15,
        };

        // The anchor pixel of subset 1 in each three-subset partition.
        static readonly byte[] Anchors3Second =
        {
            3, 3, 15, 15, 8, 3, 15, 15,
            8, 8, 6, 6, 6, 5, 3, 3,
            3, 3, 8, 15, 3, 3, 6, 10,
            5, 8, 8, 6, 8, 5, 15, 15,
            8, 15, 3, 5, 6, 10, 8, 15,
            15, 3, 15, 5, 15, 15, 15, 15,
            3, 15, 5, 5, 5, 8, 5, 10,
            5, 10, 8, 13, 15, 12, 3, 3,
        };

        // The anchor pixel of subset 2 in each three-subset partition.
        static readonly byte[] Anchors3Third =
        {
            15, 8, 8, 3, 15, 15, 3, 8,
            15, 15, 15, 15, 15, 15, 15, 8,
            15, 8, 15, 3, 15, 8, 15, 8,
            3, 15, 6, 10, 15, 15, 10, 8,
            15, 3, 15, 10, 10, 8, 9, 10,
            6, 15, 8, 15, 3, 6, 6, 8,
            15, 3, 15, 15, 15, 15, 15, 15,
            15, 15, 15, 15, 3, 15, 15, 8,
        };

        /// <summary>
        /// Decodes one BC7 block into 16 RGBA32 pixels, 4 rows of 4. Returns false for the reserved mode, a first byte of 0,
        /// whose pixels come out (0, 0, 0, 0). Every other block decodes and returns true.
        /// </summary>
        public static bool Decode(byte* block, byte* rgba)
        {
            int first = block[0];
            if (first == 0)
            {
                for (int i = 0; i < BlockPixelBytes; i += 8)
                {
                    *(ulong*)(rgba + i) = 0;
                }

                return false;
            }

            int mode = 0;
            while ((first >> mode & 1) == 0)
            {
                mode++;
            }

            ulong low = Read64(block);
            ulong high = Read64(block + 8);
            int position = mode + 1;

            int subsets = Subsets[mode];
            int partition = (int)Bits(low, high, ref position, PartitionBits[mode]);
            int rotation = (int)Bits(low, high, ref position, RotationBits[mode]);
            int indexSelection = (int)Bits(low, high, ref position, IndexSelectionBits[mode]);

            // Up to 3 subsets x 2 endpoints x RGBA, endpoint e of subset s at (2 * s + e) * 4.
            int* endpoints = stackalloc int[24];
            int endpointCount = 2 * subsets;
            int colorBits = ColorBits[mode];
            int alphaBits = AlphaBits[mode];
            for (int channel = 0; channel < 3; channel++)
            {
                for (int endpoint = 0; endpoint < endpointCount; endpoint++)
                {
                    endpoints[endpoint * 4 + channel] = (int)Bits(low, high, ref position, colorBits);
                }
            }

            for (int endpoint = 0; endpoint < endpointCount; endpoint++)
            {
                endpoints[endpoint * 4 + 3] = alphaBits > 0 ? (int)Bits(low, high, ref position, alphaBits) : 255;
            }

            int pBits = 0;
            if (EndpointPBits[mode] != 0)
            {
                pBits = 1;
                for (int endpoint = 0; endpoint < endpointCount; endpoint++)
                {
                    AddPBit(endpoints + endpoint * 4, (int)Bits(low, high, ref position, 1), alphaBits);
                }
            }
            else if (SubsetPBits[mode] != 0)
            {
                pBits = 1;
                for (int subset = 0; subset < subsets; subset++)
                {
                    int bit = (int)Bits(low, high, ref position, 1);
                    AddPBit(endpoints + subset * 8, bit, alphaBits);
                    AddPBit(endpoints + subset * 8 + 4, bit, alphaBits);
                }
            }

            for (int endpoint = 0; endpoint < endpointCount; endpoint++)
            {
                int* color = endpoints + endpoint * 4;
                color[0] = Widen(color[0], colorBits + pBits);
                color[1] = Widen(color[1], colorBits + pBits);
                color[2] = Widen(color[2], colorBits + pBits);
                if (alphaBits > 0)
                    color[3] = Widen(color[3], alphaBits + pBits);
            }

            int anchor1 = 0;
            int anchor2 = 0;
            if (subsets == 2)
            {
                anchor1 = Anchors2[partition];
            }
            else if (subsets == 3)
            {
                anchor1 = Anchors3Second[partition];
                anchor2 = Anchors3Third[partition];
            }

            byte* indices = stackalloc byte[16];
            byte* secondIndices = stackalloc byte[16];
            int indexBits = IndexBits[mode];
            for (int pixel = 0; pixel < 16; pixel++)
            {
                bool anchor = pixel == 0 || (subsets > 1 && pixel == anchor1) || (subsets > 2 && pixel == anchor2);
                indices[pixel] = (byte)Bits(low, high, ref position, anchor ? indexBits - 1 : indexBits);
            }

            int secondIndexBits = SecondIndexBits[mode];
            for (int pixel = 0; pixel < 16; pixel++)
            {
                secondIndices[pixel] = secondIndexBits > 0 ? (byte)Bits(low, high, ref position, pixel == 0 ? secondIndexBits - 1 : secondIndexBits) : (byte)0;
            }

            // Which index and how many bits colors and alpha use. Mode 4's index selection swaps the two.
            byte* colorIndices = indices;
            byte* alphaIndices = indices;
            int colorIndexBits = indexBits;
            int alphaIndexBits = indexBits;
            if (secondIndexBits > 0)
            {
                if (indexSelection == 0)
                {
                    alphaIndices = secondIndices;
                    alphaIndexBits = secondIndexBits;
                }
                else
                {
                    colorIndices = secondIndices;
                    colorIndexBits = secondIndexBits;
                }
            }

            int colorWeights = WeightOffset(colorIndexBits);
            int alphaWeights = WeightOffset(alphaIndexBits);

            for (int pixel = 0; pixel < 16; pixel++)
            {
                int subset = subsets == 1 ? 0 : subsets == 2 ? Partitions2[partition * 16 + pixel] : Partitions3[partition * 16 + pixel];
                int* endpoint0 = endpoints + subset * 8;
                int* endpoint1 = endpoint0 + 4;
                int colorWeight = Weights[colorWeights + colorIndices[pixel]];
                int alphaWeight = Weights[alphaWeights + alphaIndices[pixel]];

                int red = Interpolate(endpoint0[0], endpoint1[0], colorWeight);
                int green = Interpolate(endpoint0[1], endpoint1[1], colorWeight);
                int blue = Interpolate(endpoint0[2], endpoint1[2], colorWeight);
                int alpha = alphaBits > 0 ? Interpolate(endpoint0[3], endpoint1[3], alphaWeight) : 255;

                int swap;
                switch (rotation)
                {
                    case 1:
                        swap = red;
                        red = alpha;
                        alpha = swap;
                        break;
                    case 2:
                        swap = green;
                        green = alpha;
                        alpha = swap;
                        break;
                    case 3:
                        swap = blue;
                        blue = alpha;
                        alpha = swap;
                        break;
                }

                byte* output = rgba + 4 * pixel;
                output[0] = (byte)red;
                output[1] = (byte)green;
                output[2] = (byte)blue;
                output[3] = (byte)alpha;
            }

            return true;
        }

        static ulong Read64(byte* bytes)
        {
            ulong value = 0;
            for (int i = 7; i >= 0; i--)
            {
                value = value << 8 | bytes[i];
            }

            return value;
        }

        /// <summary>Reads <paramref name="count"/> bits, up to 8, from bit <paramref name="position"/> of the 128-bit block, and moves past them.</summary>
        static uint Bits(ulong low, ulong high, ref int position, int count)
        {
            if (count == 0)
                return 0;

            int start = position;
            position += count;
            ulong mask = (1UL << count) - 1;
            if (start >= 64)
                return (uint)(high >> (start - 64) & mask);

            ulong value = low >> start;
            if (start + count > 64)
                value |= high << (64 - start);

            return (uint)(value & mask);
        }

        /// <summary>Appends a P-bit below each channel's stored bits, and below alpha's when the mode stores alpha.</summary>
        static void AddPBit(int* color, int bit, int alphaBits)
        {
            color[0] = color[0] << 1 | bit;
            color[1] = color[1] << 1 | bit;
            color[2] = color[2] << 1 | bit;
            if (alphaBits > 0)
                color[3] = color[3] << 1 | bit;
        }

        /// <summary>Widens a value of <paramref name="bits"/> bits to 8 by repeating its top bits below it.</summary>
        static int Widen(int value, int bits)
        {
            value <<= 8 - bits;
            return value | value >> bits;
        }

        static int WeightOffset(int indexBits)
        {
            return indexBits == 2 ? 0 : indexBits == 3 ? 4 : 12;
        }

        static int Interpolate(int endpoint0, int endpoint1, int weight)
        {
            return ((64 - weight) * endpoint0 + weight * endpoint1 + 32) >> 6;
        }
    }
}
