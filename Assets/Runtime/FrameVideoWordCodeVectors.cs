using System.Runtime.InteropServices;
#if FRAME_VIDEO_BURST
using Unity.Burst.Intrinsics;
using static Unity.Burst.Intrinsics.X86;
using static Unity.Burst.Intrinsics.Arm.Neon;
#endif

namespace Brian.FrameVideo
{
    /// <summary>
    /// Unpacks a frame packed with <see cref="FrameVideoWordCodes"/> two blocks at a time with vector instructions: SSSE3 on x86, NEON on 64-bit ARM.
    /// Other CPUs and managed code take the scalar loop in <see cref="FrameVideoWordCodes"/>.
    /// </summary>
    /// <remarks>
    /// One code byte covers two blocks: four words and at most 16 data bytes. A table indexed by the code byte gives a byte shuffle that spreads
    /// those data bytes into four 32-bit lanes, the code of each lane, and the bytes the code byte consumes. So one 16-byte load and one shuffle
    /// replace the scalar loop's four serial reads. The four table reads are independent loads, and code 0 becomes two lane selects that carry the
    /// previous block's words. The vector loop reads no lookback, so a video whose tables use lookback takes the scalar loop.
    /// Burst compiles this code when a Burst-compiled method calls it, as <see cref="FrameVideoFrameUnpacker.DecodeWordsVector"/> does.
    /// </remarks>
    public static unsafe class FrameVideoWordCodeVectors
    {
        /// <summary>A <see cref="Path"/> value: the scalar loop.</summary>
        public const int ScalarPath = 0;

        /// <summary>A <see cref="Path"/> value: SSSE3.</summary>
        public const int Ssse3Path = 1;

        /// <summary>A <see cref="Path"/> value: NEON.</summary>
        public const int NeonPath = 2;

        const int EntrySize = 32;
        const int LengthsOffset = 256 * EntrySize;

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

                // Lanes in data order: block 0's endpoint word, block 0's selector word, block 1's endpoint word, block 1's selector word.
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
        /// Unpacks one packed frame, as <see cref="FrameVideoWordCodes.Decode(byte*, int, byte*, int, int, uint*, uint*, int)"/> does.
        /// Needs <see cref="FrameVideoWordCodes.Slack"/> readable bytes after the packed frame.
        /// </summary>
        /// <param name="lookup">The table from <see cref="Lookup"/>.</param>
        public static int Decode(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* endpointTable, uint* selectorTable, int flags, byte* lookup)
        {
#if FRAME_VIDEO_BURST
            bool hasVectors = Ssse3.IsSsse3Supported || IsNeonSupported;
            if (flags != 0 || !hasVectors)
                return FrameVideoWordCodes.Decode(source, sourceLength, destination, frameSize, blockCount, endpointTable, selectorTable, flags);

            int mapLength = FrameVideoWordCodes.PrepareFrame(source, sourceLength, destination, frameSize, blockCount, out int storedCount);
            if (mapLength < 0)
                return -1;

            byte* codes = source + mapLength;
            byte* data = codes + ((storedCount + 1) >> 1);
            byte* output = destination + mapLength;
            int pairCount = storedCount >> 1;
            byte* lengths = lookup + LengthsOffset;
            v128 carry = new v128(0u);

            if (Ssse3.IsSsse3Supported)
            {
                v128 zero = new v128(0u);
                v128 two = new v128(2u);
                v128 three = new v128(3u);
                v128 secondPart = new v128((uint)FrameVideoWordCodes.HotWordCount);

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
            }
            else if (IsNeonSupported)
            {
                // Burst accepts a NEON call only inside a test of IsNeonSupported in the same method, so this branch tests it again.
                v128 two = vdupq_n_u32(2u);
                v128 three = vdupq_n_u32(3u);
                v128 zero = vdupq_n_u32(0u);
                v128 secondPart = vdupq_n_u32((uint)FrameVideoWordCodes.HotWordCount);

                for (int pair = 0; pair < pairCount; pair++)
                {
                    int codeByte = codes[pair];
                    byte* entry = lookup + codeByte * EntrySize;
                    v128 values = vqtbl1q_u8(vld1q_u8(data), vld1q_u8(entry));
                    v128 laneCodes = vld1q_u8(entry + 16);
                    data += lengths[codeByte];

                    v128 isRaw = vceqq_u32(laneCodes, three);
                    v128 isPrevious = vceqq_u32(laneCodes, zero);
                    v128 positions = vaddq_u32(vbicq_u32(values, isRaw), vandq_u8(vceqq_u32(laneCodes, two), secondPart));
                    v128 tableWords = new v128(endpointTable[vgetq_lane_u32(positions, 0)], selectorTable[vgetq_lane_u32(positions, 1)],
                        endpointTable[vgetq_lane_u32(positions, 2)], selectorTable[vgetq_lane_u32(positions, 3)]);

                    v128 words = vbslq_u8(isRaw, values, tableWords);
                    v128 first = vbslq_u8(isPrevious, carry, words);
                    v64 firstLow = vget_low_u32(first);
                    v128 result = vbslq_u8(isPrevious, vcombine_u32(firstLow, firstLow), words);

                    vst1q_u8(output + pair * 16, result);
                    v64 resultHigh = vget_high_u32(result);
                    carry = vcombine_u32(resultHigh, resultHigh);
                }
            }

            // An odd count leaves one block, which the scalar loop finishes from the carried words.
            if ((storedCount & 1) != 0)
                FrameVideoWordCodes.DecodeBlocks(codes, data, (uint*)output, storedCount - 1, storedCount, endpointTable, selectorTable, carry.UInt0, carry.UInt1);

            return frameSize;
#else
            return FrameVideoWordCodes.Decode(source, sourceLength, destination, frameSize, blockCount, endpointTable, selectorTable, flags);
#endif
        }

        /// <summary>Returns the path <see cref="Decode"/> takes where it runs: <see cref="Ssse3Path"/>, <see cref="NeonPath"/> or <see cref="ScalarPath"/>.</summary>
        public static int Path()
        {
#if FRAME_VIDEO_BURST
            if (Ssse3.IsSsse3Supported)
                return Ssse3Path;

            if (IsNeonSupported)
                return NeonPath;
#endif
            return ScalarPath;
        }
    }
}
