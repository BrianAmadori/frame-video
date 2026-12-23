#if FRAME_VIDEO_BURST
using Unity.Burst.Intrinsics;
using static Unity.Burst.Intrinsics.Arm.Neon;
#endif

namespace Brian.FrameVideo
{
    /// <summary>Unpacks <see cref="FrameVideoBoludin"/> frames with NEON on 64-bit ARM, one code byte at a time.</summary>
    /// <remarks>
    /// <see cref="FrameVideoBoludinSsse3"/> does the same with SSSE3 on x86. Other CPUs and managed code use the scalar loop.
    /// Keep it in its own class, or a NEON error takes the SSSE3, LZ4 and scalar entries down with it.
    /// Burst compiles all the entries of a class as one group, and one error drops the whole group to managed code.
    /// That happened in an x86 editor, where Burst rejected NEON calls in a loop inside a test of <c>IsNeonSupported</c>.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    public static unsafe class FrameVideoBoludinNeon
    {
        /// <summary>Unpacks one packed frame like <see cref="FrameVideoBoludinSsse3.Unpack"/>, but with NEON where the CPU has it.</summary>
        /// <param name="lookup">The table from <see cref="FrameVideoBoludinSsse3.Lookup"/>.</param>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Unpack(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables, byte* lookup)
        {
#if FRAME_VIDEO_BURST
            if (blockSize == FrameVideoBoludin.Bc1BlockSize && IsNeonSupported)
                return DecodeBc1(source, sourceLength, destination, frameSize, blockCount, tables, lookup);

            if (blockSize == FrameVideoBoludin.Bc7BlockSize && IsNeonSupported)
                return DecodeBc7(source, sourceLength, destination, frameSize, blockCount, tables, lookup);
#endif
            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, blockSize, tables);
        }

        /// <summary>
        /// Sets <paramref name="path"/> to the path that <see cref="Unpack"/> takes, and <paramref name="isBurst"/> to 1 in Burst
        /// or 0 in managed code.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void ReadPath(ref int path, ref int isBurst)
        {
            path = FrameVideoBoludinSsse3.ScalarPath;
#if FRAME_VIDEO_BURST
            if (IsNeonSupported)
                path = FrameVideoBoludinSsse3.NeonPath;
#endif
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

#if FRAME_VIDEO_BURST
        /// <summary>Unpacks a BC1 frame with NEON, two blocks per code byte.</summary>
        /// <remarks>
        /// Keep the whole body inside the test of <c>IsNeonSupported</c>, because Burst only accepts a NEON intrinsic inside that test
        /// in the same method. The second test, in the loop, costs nothing because Burst folds it to a constant.
        /// </remarks>
        static int DecodeBc1(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* tables, byte* lookup)
        {
            if (IsNeonSupported)
            {
                int mapLength = FrameVideoBoludin.PrepareFrame(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc1BlockSize, out int storedCount);
                if (mapLength < 0)
                    return -1;

                byte* codes = source + mapLength;
                byte* data = codes + FrameVideoBoludin.CodeLength(storedCount, FrameVideoBoludin.Bc1BlockSize);
                uint* endpointTable = tables;
                uint* selectorTable = tables + FrameVideoBoludin.TableLength;
                byte* output = destination + mapLength;
                int pairCount = storedCount >> 1;
                byte* lengths = lookup + FrameVideoBoludinSsse3.LengthsOffset;
                v128 carry = new v128(0u);

                v128 two = vdupq_n_u32(2u);
                v128 three = vdupq_n_u32(3u);
                v128 zero = vdupq_n_u32(0u);
                v128 secondPart = vdupq_n_u32((uint)FrameVideoBoludin.HotWordCount);

                for (int pair = 0; pair < pairCount; pair++)
                {
                    // Test again here, because the editor's Burst rejected these NEON calls without it.
                    if (IsNeonSupported)
                    {
                        int codeByte = codes[pair];
                        byte* entry = lookup + codeByte * FrameVideoBoludinSsse3.EntrySize;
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

                // An odd count leaves one block for the scalar loop.
                if ((storedCount & 1) != 0)
                    FrameVideoBoludin.DecodeBc1Blocks(codes, data, (uint*)output, storedCount - 1, storedCount, tables, carry.UInt0, carry.UInt1);

                return frameSize;
            }

            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc1BlockSize, tables);
        }

        /// <summary>Unpacks a BC7 frame with NEON, one block per code byte.</summary>
        /// <remarks>Keep both tests, like in <see cref="DecodeBc1"/>.</remarks>
        static int DecodeBc7(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* tables, byte* lookup)
        {
            if (IsNeonSupported)
            {
                int mapLength = FrameVideoBoludin.PrepareFrame(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc7BlockSize, out int storedCount);
                if (mapLength < 0)
                    return -1;

                byte* codes = source + mapLength;
                byte* data = codes + FrameVideoBoludin.CodeLength(storedCount, FrameVideoBoludin.Bc7BlockSize);
                byte* output = destination + mapLength;
                byte* lengths = lookup + FrameVideoBoludinSsse3.LengthsOffset;
                uint* table0 = tables;
                uint* table1 = tables + FrameVideoBoludin.TableLength;
                uint* table2 = tables + 2 * FrameVideoBoludin.TableLength;
                uint* table3 = tables + 3 * FrameVideoBoludin.TableLength;
                v128 previous = new v128(0u);

                v128 two = vdupq_n_u32(2u);
                v128 three = vdupq_n_u32(3u);
                v128 zero = vdupq_n_u32(0u);
                v128 secondPart = vdupq_n_u32((uint)FrameVideoBoludin.HotWordCount);

                for (int block = 0; block < storedCount; block++)
                {
                    // Test again here, or the editor's Burst may reject the NEON calls.
                    if (IsNeonSupported)
                    {
                        int codeByte = codes[block];
                        byte* entry = lookup + codeByte * FrameVideoBoludinSsse3.EntrySize;
                        v128 values = vqtbl1q_u8(vld1q_u8(data), vld1q_u8(entry));
                        v128 laneCodes = vld1q_u8(entry + 16);
                        data += lengths[codeByte];

                        v128 isRaw = vceqq_u32(laneCodes, three);
                        v128 isPrevious = vceqq_u32(laneCodes, zero);
                        v128 positions = vaddq_u32(vbicq_u32(values, isRaw), vandq_u8(vceqq_u32(laneCodes, two), secondPart));
                        v128 tableWords = new v128(table0[vgetq_lane_u32(positions, 0)], table1[vgetq_lane_u32(positions, 1)],
                            table2[vgetq_lane_u32(positions, 2)], table3[vgetq_lane_u32(positions, 3)]);

                        v128 words = vbslq_u8(isRaw, values, tableWords);
                        // Code 0 repeats the same lane of the block before.
                        previous = vbslq_u8(isPrevious, previous, words);
                        vst1q_u8(output + block * 16, previous);
                    }
                }

                return frameSize;
            }

            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, FrameVideoBoludin.Bc7BlockSize, tables);
        }
#endif
    }
}
