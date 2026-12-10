using System.Runtime.InteropServices;
#if FRAME_VIDEO_BURST
using Unity.Burst.Intrinsics;
using static Unity.Burst.Intrinsics.X86;
#endif

namespace Brian.FrameVideo
{
    /// <summary>
    /// Unpacks a frame packed with <see cref="FrameVideoBoludin"/> one code byte at a time with SSSE3 vector instructions on x86: two BC1 blocks, or one BC7 block.
    /// <see cref="FrameVideoBoludinNeon"/> does the same with NEON on 64-bit ARM. Other CPUs and managed code take the scalar loop in <see cref="FrameVideoBoludin"/>.
    /// </summary>
    /// <remarks>
    /// One code byte covers four words and at most 16 data bytes. A table indexed by the code byte gives a byte shuffle that spreads
    /// those data bytes into four 32-bit lanes, the code of each lane, and the bytes the code byte consumes. So one 16-byte load and one shuffle
    /// replace the scalar loop's four serial reads, and the four table reads are independent loads. The table is the same for BC1 and BC7.
    /// In BC1, the lanes are two blocks' endpoint and selector words, so code 0 takes two lane selects: block 0 from the carried words, then block 1
    /// from block 0. In BC7, the lanes are one block's four positions, so code 0 takes one select from the previous block's lanes.
    /// The vector loops read no lookback, so a video whose tables use lookback takes the scalar loop.
    /// Burst compiles every Burst entry of a class as one group, and one error drops the whole group to managed code.
    /// So <see cref="Unpack"/> and <see cref="ReadPath"/> sit apart from <see cref="FrameVideoFrameUnpacker"/>, and the NEON loop sits in its own class.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    public static unsafe class FrameVideoBoludinSsse3
    {
        /// <summary>A <see cref="Path"/> value: the scalar loop.</summary>
        public const int ScalarPath = 0;

        /// <summary>A <see cref="Path"/> value: SSSE3, from this class.</summary>
        public const int Ssse3Path = 1;

        /// <summary>A path value: NEON, from <see cref="FrameVideoBoludinNeon"/>.</summary>
        public const int NeonPath = 2;

        /// <summary>The bytes of one code byte's entry in <see cref="Lookup"/>.</summary>
        internal const int EntrySize = 32;

        /// <summary>Where the data lengths start in <see cref="Lookup"/>.</summary>
        internal const int LengthsOffset = 256 * EntrySize;

        /// <summary>
        /// The table the vector loop reads, in unmanaged memory so Burst code can read it through a pointer. Per code byte, 32 bytes: the 16-byte shuffle,
        /// then the 4 lanes' codes as 32-bit integers. Then 256 bytes: the data bytes each code byte consumes. Built once, and kept for the process's life.
        /// </summary>
        public static byte* Lookup
        {
            get
            {
                if (LookupStore.lookup == null)
                {
                    lock (LookupStore.padlock)
                    {
                        if (LookupStore.lookup == null)
                            LookupStore.lookup = BuildLookup();
                    }
                }

                return LookupStore.lookup;
            }
        }

        /// <summary>Holds the table outside the class Burst compiles, so that class has no static fields or static constructor for Burst to look at.</summary>
        static class LookupStore
        {
            public static byte* lookup;
            public static readonly object padlock = new object();
        }

        static byte* BuildLookup()
        {
            byte* table = (byte*)Marshal.AllocHGlobal(LengthsOffset + 256);

            for (int codeByte = 0; codeByte < 256; codeByte++)
            {
                byte* shuffle = table + codeByte * EntrySize;
                uint* laneCodes = (uint*)(shuffle + 16);
                int offset = 0;

                // Lanes in data order: four consecutive words of the frame, whatever block or position each is.
                for (int lane = 0; lane < 4; lane++)
                {
                    int code = (codeByte >> (2 * lane)) & 3;
                    int length = code == 3 ? 4 : code;
                    laneCodes[lane] = (uint)code;

                    // An index with its high bit set gives 0 in SSSE3's shuffle, and any index of 16 or more gives 0 in NEON's.
                    for (int i = 0; i < 4; i++)
                    {
                        shuffle[4 * lane + i] = i < length ? (byte)(offset + i) : (byte)0x80;
                    }

                    offset += length;
                }

                table[LengthsOffset + codeByte] = (byte)offset;
            }

            return table;
        }

        /// <summary>
        /// Unpacks one packed frame, as <see cref="FrameVideoBoludin.Decode(byte*, int, byte*, int, int, int, uint*, int)"/> does.
        /// Needs <see cref="FrameVideoBoludin.Slack"/> readable bytes after the packed frame.
        /// </summary>
        /// <param name="lookup">The table from <see cref="Lookup"/>.</param>
        public static int Decode(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables, int flags, byte* lookup)
        {
#if FRAME_VIDEO_BURST
            if (flags == 0 && blockSize == FrameVideoBoludin.Bc1BlockSize && Ssse3.IsSsse3Supported)
                return DecodeBc1(source, sourceLength, destination, frameSize, blockCount, tables, lookup);

            if (flags == 0 && blockSize == FrameVideoBoludin.Bc7BlockSize && Ssse3.IsSsse3Supported)
                return DecodeBc7(source, sourceLength, destination, frameSize, blockCount, tables, lookup);
#endif
            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, blockSize, tables, flags);
        }

#if FRAME_VIDEO_BURST
        /// <summary>
        /// The SSSE3 loop for BC1. Burst accepts a SSSE3 intrinsic only inside a test of Ssse3.IsSsse3Supported in the same method, so the whole body sits in that test.
        /// </summary>
        static int DecodeBc1(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* tables, byte* lookup)
        {
            if (Ssse3.IsSsse3Supported)
            {
                int mapLength = FrameVideoBoludin.PrepareFrame(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc1BlockSize, out int storedCount);
                if (mapLength < 0)
                    return -1;

                byte* codes = source + mapLength;
                byte* data = codes + FrameVideoBoludin.CodeLength(storedCount, FrameVideoBoludin.Bc1BlockSize);
                byte* output = destination + mapLength;
                int pairCount = storedCount >> 1;
                byte* lengths = lookup + LengthsOffset;
                uint* endpointTable = tables;
                uint* selectorTable = tables + FrameVideoBoludin.TableLength;
                v128 carry = new v128(0u);

                v128 zero = new v128(0u);
                v128 two = new v128(2u);
                v128 three = new v128(3u);
                v128 secondPart = new v128((uint)FrameVideoBoludin.HotWordCount);

                for (int pair = 0; pair < pairCount; pair++)
                {
                    int codeByte = codes[pair];
                    byte* entry = lookup + codeByte * EntrySize;
                    v128 values = Ssse3.shuffle_epi8(Sse2.loadu_si128(data), Sse2.loadu_si128(entry));
                    v128 laneCodes = Sse2.loadu_si128(entry + 16);
                    data += lengths[codeByte];

                    v128 isRaw = Sse2.cmpeq_epi32(laneCodes, three);
                    v128 isPrevious = Sse2.cmpeq_epi32(laneCodes, zero);

                    // A position for codes 1 and 2, past the 256 1-byte positions for code 2, and 0 for codes 0 and 3, so no lane reads outside the tables.
                    v128 positions = Sse2.add_epi32(Sse2.andnot_si128(isRaw, values), Sse2.and_si128(Sse2.cmpeq_epi32(laneCodes, two), secondPart));
                    ulong low = (ulong)Sse2.cvtsi128_si64(positions);
                    ulong high = (ulong)Sse2.cvtsi128_si64(Sse2.unpackhi_epi64(positions, positions));
                    v128 tableWords = new v128(endpointTable[(uint)low], selectorTable[(uint)(low >> 32)], endpointTable[(uint)high], selectorTable[(uint)(high >> 32)]);

                    v128 words = Sse2.or_si128(Sse2.and_si128(isRaw, values), Sse2.andnot_si128(isRaw, tableWords));

                    // Code 0 takes the previous block's word: block 0 from the carry, then block 1 from block 0's result.
                    v128 first = Sse2.or_si128(Sse2.and_si128(isPrevious, carry), Sse2.andnot_si128(isPrevious, words));
                    v128 firstTwice = Sse2.shuffle_epi32(first, 0x44);
                    v128 result = Sse2.or_si128(Sse2.and_si128(isPrevious, firstTwice), Sse2.andnot_si128(isPrevious, words));

                    Sse2.storeu_si128(output + pair * 16, result);
                    carry = Sse2.shuffle_epi32(result, 0xEE);
                }

                // An odd count leaves one block, which the scalar loop finishes from the carried words.
                if ((storedCount & 1) != 0)
                    FrameVideoBoludin.DecodeBc1Blocks(codes, data, (uint*)output, storedCount - 1, storedCount, tables, carry.UInt0, carry.UInt1);

                return frameSize;
            }

            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc1BlockSize, tables, 0);
        }

        /// <summary>
        /// The SSSE3 loop for BC7: one code byte, one block, its four positions in four lanes. The whole body sits in the feature test, as in <see cref="DecodeBc1"/>.
        /// </summary>
        static int DecodeBc7(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* tables, byte* lookup)
        {
            if (Ssse3.IsSsse3Supported)
            {
                int mapLength = FrameVideoBoludin.PrepareFrame(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc7BlockSize, out int storedCount);
                if (mapLength < 0)
                    return -1;

                byte* codes = source + mapLength;
                byte* data = codes + FrameVideoBoludin.CodeLength(storedCount, FrameVideoBoludin.Bc7BlockSize);
                byte* output = destination + mapLength;
                byte* lengths = lookup + LengthsOffset;
                uint* table0 = tables;
                uint* table1 = tables + FrameVideoBoludin.TableLength;
                uint* table2 = tables + 2 * FrameVideoBoludin.TableLength;
                uint* table3 = tables + 3 * FrameVideoBoludin.TableLength;
                v128 previous = new v128(0u);

                v128 zero = new v128(0u);
                v128 two = new v128(2u);
                v128 three = new v128(3u);
                v128 secondPart = new v128((uint)FrameVideoBoludin.HotWordCount);

                for (int block = 0; block < storedCount; block++)
                {
                    int codeByte = codes[block];
                    byte* entry = lookup + codeByte * EntrySize;
                    v128 values = Ssse3.shuffle_epi8(Sse2.loadu_si128(data), Sse2.loadu_si128(entry));
                    v128 laneCodes = Sse2.loadu_si128(entry + 16);
                    data += lengths[codeByte];

                    v128 isRaw = Sse2.cmpeq_epi32(laneCodes, three);
                    v128 isPrevious = Sse2.cmpeq_epi32(laneCodes, zero);
                    v128 positions = Sse2.add_epi32(Sse2.andnot_si128(isRaw, values), Sse2.and_si128(Sse2.cmpeq_epi32(laneCodes, two), secondPart));
                    ulong low = (ulong)Sse2.cvtsi128_si64(positions);
                    ulong high = (ulong)Sse2.cvtsi128_si64(Sse2.unpackhi_epi64(positions, positions));
                    v128 tableWords = new v128(table0[(uint)low], table1[(uint)(low >> 32)], table2[(uint)high], table3[(uint)(high >> 32)]);

                    v128 words = Sse2.or_si128(Sse2.and_si128(isRaw, values), Sse2.andnot_si128(isRaw, tableWords));

                    // Code 0 takes the previous block's word at the same position: the same lane of the previous result.
                    previous = Sse2.or_si128(Sse2.and_si128(isPrevious, previous), Sse2.andnot_si128(isPrevious, words));
                    Sse2.storeu_si128(output + block * 16, previous);
                }

                return frameSize;
            }

            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc7BlockSize, tables, 0);
        }
#endif

        /// <summary>
        /// Unpacks one packed frame through Burst, as <see cref="Decode"/> does: the Burst-compiled entry point.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Unpack(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables, int flags, byte* lookup)
        {
            return Decode(source, sourceLength, destination, frameSize, blockCount, blockSize, tables, flags, lookup);
        }

        /// <summary>
        /// Sets <paramref name="path"/> to the path <see cref="Unpack"/> takes: <see cref="Ssse3Path"/> or <see cref="ScalarPath"/>.
        /// Managed code always reports the scalar path.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void ReadPath(ref int path)
        {
            path = Path();
        }

        /// <summary>Returns the path <see cref="Decode"/> takes where it runs: <see cref="Ssse3Path"/> or <see cref="ScalarPath"/>.</summary>
        public static int Path()
        {
#if FRAME_VIDEO_BURST
            if (Ssse3.IsSsse3Supported)
                return Ssse3Path;
#endif
            return ScalarPath;
        }
    }
}
