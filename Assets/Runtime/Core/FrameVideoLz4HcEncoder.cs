// Ported from LZ4 1.9.4, lib/lz4hc.c and lib/lz4.c: https://github.com/lz4/lz4/tree/v1.9.4
//
// LZ4 Library
// Copyright (c) 2011-2020, Yann Collet
// All rights reserved.
//
// Redistribution and use in source and binary forms, with or without modification,
// are permitted provided that the following conditions are met:
//
// * Redistributions of source code must retain the above copyright notice, this
//   list of conditions and the following disclaimer.
//
// * Redistributions in binary form must reproduce the above copyright notice, this
//   list of conditions and the following disclaimer in the documentation and/or
//   other materials provided with the distribution.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
// ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
// WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
// DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
// ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
// (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
// LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
// ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
// (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
// SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs one LZ4 block with LZ4's high-compression levels 3 to 9, the hash-chain search of LZ4 1.9.4's <c>lz4hc.c</c>, ported line for line.
    /// It writes the same bytes as liblz4 1.9.4's <c>LZ4_compress_HC_extStateHC</c> and K4os.Compression.LZ4 1.3.8 at the same level.
    /// The bake packs frames at level 9 with it, as Burst-compiled code when com.unity.burst is installed.
    /// </summary>
    /// <remarks>
    /// Plain pointer code with no managed objects, so Burst compiles it, and it allocates nothing: the caller passes <see cref="StateSize"/> bytes of state,
    /// one per thread, which every call clears. Each call packs one block from a fresh state, with no dictionary, so <c>lz4hc.c</c>'s dictionary
    /// and external-dictionary branches can't run and are left out: every match index is at or past the block's first index.
    /// Levels 10 to 12 use LZ4's optimal parser, which this doesn't port.
    /// </remarks>
    public static unsafe class FrameVideoLz4HcEncoder
    {
        /// <summary>The lowest level this packs.</summary>
        public const int MinLevel = 3;

        /// <summary>The highest level this packs.</summary>
        public const int MaxLevel = 9;

        const int MinMatch = 4;
        const int MfLimit = 12;
        const int LastLiterals = 5;
        const int MinLength = MfLimit + 1;
        const int MlBits = 4;
        const int MlMask = (1 << MlBits) - 1;
        const int RunMask = (1 << (8 - MlBits)) - 1;
        const int OptimalMl = MlMask - 1 + MinMatch;
        const int DistanceMax = 65535;
        const int HashLog = 15;
        const int HashTableSize = 1 << HashLog;
        const int ChainTableSize = 1 << 16;
        const int MaxInputSize = 0x7E000000;

        /// <summary>The bytes of state each call needs: the hash table, then the chain table.</summary>
        public const int StateSize = HashTableSize * sizeof(uint) + ChainTableSize * sizeof(ushort);

        /// <summary>The largest packed size of <paramref name="sourceLength"/> bytes, LZ4's <c>LZ4_compressBound</c>, or 0 for a size LZ4 can't pack.</summary>
        public static int CompressBound(int sourceLength)
        {
            if ((uint)sourceLength > MaxInputSize)
                return 0;

            return sourceLength + sourceLength / 255 + 16;
        }

        /// <summary>
        /// Packs <paramref name="sourceLength"/> bytes at <paramref name="source"/> as one LZ4 block into <paramref name="destination"/>,
        /// and returns the packed size, or 0 when it doesn't fit in <paramref name="destinationCapacity"/> bytes or the level is out of range.
        /// </summary>
        /// <param name="level"><see cref="MinLevel"/> to <see cref="MaxLevel"/>. The bake uses 9.</param>
        /// <param name="state"><see cref="StateSize"/> bytes, which this overwrites. Not shared with a call running at the same time.</param>
        public static int Encode(byte* source, int sourceLength, byte* destination, int destinationCapacity, int level, byte* state)
        {
            if (level < MinLevel || level > MaxLevel)
                return 0;

            // liblz4 packs an empty input into one token byte. K4os, which packed the bake's frames before, returns 0, and so does this.
            if (sourceLength == 0 || (uint)sourceLength > MaxInputSize)
                return 0;

            // LZ4_initStreamHC zeroes the whole state, chain table included, before each block.
            ulong* clear = (ulong*)state;
            for (int i = 0; i < StateSize / sizeof(ulong); i++)
            {
                clear[i] = 0;
            }

            // LZ4HC_init_internal on a fresh state: indexes start at 64 KB, past any index the zeroed hash table holds.
            Context context = new Context
            {
                hashTable = (uint*)state,
                chainTable = (ushort*)(state + HashTableSize * sizeof(uint)),
                prefixPtr = source,
                prefixIdx = 64 * 1024,
                nextToUpdate = 64 * 1024,
                lowLimit = 64 * 1024,
            };

            // Levels 3 to 9 search 4 to 256 chain entries: clTable in LZ4HC_compress_generic_internal.
            int maxNbAttempts = 1 << (level - 1);
            bool isLimited = destinationCapacity < CompressBound(sourceLength);
            return CompressHashChain(ref context, source, destination, sourceLength, destinationCapacity, maxNbAttempts, isLimited);
        }

        /// <summary>
        /// Packs the first <paramref name="sourceLength"/> bytes of <paramref name="source"/> as one LZ4 block into <paramref name="destination"/>,
        /// as <see cref="Encode(byte*, int, byte*, int, int, byte*)"/> does, as managed code.
        /// </summary>
        /// <param name="state"><see cref="StateSize"/> bytes, which this overwrites.</param>
        public static int Encode(byte[] source, int sourceLength, byte[] destination, int destinationCapacity, int level, byte[] state)
        {
            bool fits = sourceLength >= 0 && sourceLength <= source.Length && destinationCapacity >= 0 && destinationCapacity <= destination.Length
                        && state.Length >= StateSize;
            if (!fits)
                throw new System.ArgumentException("A buffer is smaller than its length, or the state is smaller than StateSize.");

            if (sourceLength == 0 || destinationCapacity == 0)
                return 0;

            fixed (byte* from = source)
            fixed (byte* to = destination)
            fixed (byte* tables = state)
            {
                return Encode(from, sourceLength, to, destinationCapacity, level, tables);
            }
        }

        struct Context
        {
            public uint* hashTable;
            public ushort* chainTable;
            public byte* prefixPtr;
            public uint prefixIdx;
            public uint nextToUpdate;
            public uint lowLimit;
        }

        const int RepeatUntested = 0;
        const int RepeatNot = 1;
        const int RepeatConfirmed = 2;

        static uint Read32(byte* p)
        {
            return *(uint*)p;
        }

        static ushort Read16(byte* p)
        {
            return *(ushort*)p;
        }

        static ulong Read64(byte* p)
        {
            return *(ulong*)p;
        }

        static uint HashPtr(byte* p)
        {
            return (Read32(p) * 2654435761U) >> (MinMatch * 8 - HashLog);
        }

        /// <summary>LZ4_NbCommonBytes on a little-endian CPU: the zero bytes below the lowest set bit of a nonzero difference.</summary>
        static int NbCommonBytes(ulong diff)
        {
            int count = 0;
            if ((uint)diff == 0)
            {
                diff >>= 32;
                count = 4;
            }

            if ((ushort)diff == 0)
            {
                diff >>= 16;
                count += 2;
            }

            if ((byte)diff == 0)
                count += 1;

            return count;
        }

        /// <summary>LZ4_count: the bytes <paramref name="pIn"/> and <paramref name="pMatch"/> share, up to <paramref name="pInLimit"/>.</summary>
        static int Count(byte* pIn, byte* pMatch, byte* pInLimit)
        {
            byte* pStart = pIn;

            if (pIn < pInLimit - 7)
            {
                ulong diff = Read64(pMatch) ^ Read64(pIn);
                if (diff == 0)
                {
                    pIn += 8;
                    pMatch += 8;
                }
                else
                {
                    return NbCommonBytes(diff);
                }
            }

            while (pIn < pInLimit - 7)
            {
                ulong diff = Read64(pMatch) ^ Read64(pIn);
                if (diff == 0)
                {
                    pIn += 8;
                    pMatch += 8;
                    continue;
                }

                pIn += NbCommonBytes(diff);
                return (int)(pIn - pStart);
            }

            if (pIn < pInLimit - 3 && Read32(pMatch) == Read32(pIn))
            {
                pIn += 4;
                pMatch += 4;
            }

            if (pIn < pInLimit - 1 && Read16(pMatch) == Read16(pIn))
            {
                pIn += 2;
                pMatch += 2;
            }

            if (pIn < pInLimit && *pMatch == *pIn)
                pIn++;

            return (int)(pIn - pStart);
        }

        /// <summary>LZ4HC_Insert: updates the chains up to <paramref name="ip"/>, excluded.</summary>
        static void Insert(ref Context context, byte* ip)
        {
            uint* hashTable = context.hashTable;
            ushort* chainTable = context.chainTable;
            byte* prefixPtr = context.prefixPtr;
            uint prefixIdx = context.prefixIdx;
            uint target = (uint)(ip - prefixPtr) + prefixIdx;
            uint idx = context.nextToUpdate;

            while (idx < target)
            {
                uint h = HashPtr(prefixPtr + (idx - prefixIdx));
                uint delta = idx - hashTable[h];
                if (delta > DistanceMax)
                    delta = DistanceMax;

                chainTable[(ushort)idx] = (ushort)delta;
                hashTable[h] = idx;
                idx++;
            }

            context.nextToUpdate = target;
        }

        /// <summary>LZ4HC_countBack: minus the bytes before <paramref name="ip"/> and <paramref name="match"/> that match.</summary>
        static int CountBack(byte* ip, byte* match, byte* iMin, byte* mMin)
        {
            int back = 0;
            long inputMin = iMin - ip;
            long matchMin = mMin - match;
            int min = (int)(inputMin > matchMin ? inputMin : matchMin);

            while (back > min && ip[back - 1] == match[back - 1])
            {
                back--;
            }

            return back;
        }

        /// <summary>LZ4HC_countPattern: the bytes from <paramref name="ip"/> that repeat <paramref name="pattern32"/>, a pattern of period 1, 2 or 4.</summary>
        static long CountPattern(byte* ip, byte* iEnd, uint pattern32)
        {
            byte* iStart = ip;
            ulong pattern = pattern32 + ((ulong)pattern32 << 32);

            while (ip < iEnd - 7)
            {
                ulong diff = Read64(ip) ^ pattern;
                if (diff == 0)
                {
                    ip += 8;
                    continue;
                }

                ip += NbCommonBytes(diff);
                return ip - iStart;
            }

            ulong patternByte = pattern;
            while (ip < iEnd && *ip == (byte)patternByte)
            {
                ip++;
                patternByte >>= 8;
            }

            return ip - iStart;
        }

        /// <summary>LZ4HC_reverseCountPattern: the bytes before <paramref name="ip"/>, down to <paramref name="iLow"/>, that repeat <paramref name="pattern"/>.</summary>
        static long ReverseCountPattern(byte* ip, byte* iLow, uint pattern)
        {
            byte* iStart = ip;

            while (ip >= iLow + 4)
            {
                if (Read32(ip - 4) != pattern)
                    break;

                ip -= 4;
            }

            uint copy = pattern;
            byte* bytePtr = (byte*)&copy + 3;
            while (ip > iLow)
            {
                if (ip[-1] != *bytePtr)
                    break;

                ip--;
                bytePtr--;
            }

            return iStart - ip;
        }

        /// <summary>LZ4HC_protectDictEnd: false when a 4-byte read at <paramref name="matchIndex"/> would cross the dictionary's end.</summary>
        static bool ProtectDictEnd(uint dictLimit, uint matchIndex)
        {
            return (uint)((dictLimit - 1) - matchIndex) >= 3;
        }

        /// <summary>
        /// LZ4HC_InsertAndGetWiderMatch with no dictionary, no chain swap and the compression-ratio preference, as the hash-chain levels call it.
        /// Returns the longest match, and updates <paramref name="matchpos"/> and <paramref name="startpos"/> only when it beats <paramref name="longest"/>.
        /// </summary>
        static int InsertAndGetWiderMatch(ref Context context, byte* ip, byte* iLowLimit, byte* iHighLimit, int longest, ref byte* matchpos, ref byte* startpos,
            int maxNbAttempts, bool patternAnalysis)
        {
            ushort* chainTable = context.chainTable;
            uint* hashTable = context.hashTable;
            byte* prefixPtr = context.prefixPtr;
            uint prefixIdx = context.prefixIdx;
            uint ipIndex = (uint)(ip - prefixPtr) + prefixIdx;
            bool withinStartDistance = context.lowLimit + (DistanceMax + 1) > ipIndex;
            uint lowestMatchIndex = withinStartDistance ? context.lowLimit : ipIndex - DistanceMax;
            int lookBackLength = (int)(ip - iLowLimit);
            int nbAttempts = maxNbAttempts;
            uint pattern = Read32(ip);
            int repeat = RepeatUntested;
            long srcPatternLength = 0;

            // First match.
            Insert(ref context, ip);
            uint matchIndex = hashTable[HashPtr(ip)];

            while (matchIndex >= lowestMatchIndex && nbAttempts > 0)
            {
                nbAttempts--;

                // Within the current prefix: with no dictionary, every index from lowestMatchIndex up is.
                byte* matchPtr = prefixPtr + (matchIndex - prefixIdx);
                if (Read16(iLowLimit + longest - 1) == Read16(matchPtr - lookBackLength + longest - 1))
                {
                    if (Read32(matchPtr) == pattern)
                    {
                        int back = lookBackLength != 0 ? CountBack(ip, matchPtr, iLowLimit, prefixPtr) : 0;
                        int matchLength = MinMatch + Count(ip + MinMatch, matchPtr + MinMatch, iHighLimit);
                        matchLength -= back;
                        if (matchLength > longest)
                        {
                            longest = matchLength;
                            matchpos = matchPtr + back;
                            startpos = ip + back;
                        }
                    }
                }

                // Pattern analysis, on for levels 9 and up. Chain swap is off, so the match chain position is always 0.
                uint distNextMatch = chainTable[(ushort)matchIndex];
                if (patternAnalysis && distNextMatch == 1)
                {
                    uint matchCandidateIdx = matchIndex - 1;

                    // May be a repeated pattern.
                    if (repeat == RepeatUntested)
                    {
                        if (((pattern & 0xFFFF) == (pattern >> 16)) & ((pattern & 0xFF) == (pattern >> 24)))
                        {
                            repeat = RepeatConfirmed;
                            srcPatternLength = CountPattern(ip + sizeof(uint), iHighLimit, pattern) + sizeof(uint);
                        }
                        else
                        {
                            repeat = RepeatNot;
                        }
                    }

                    if (repeat == RepeatConfirmed && matchCandidateIdx >= lowestMatchIndex && ProtectDictEnd(prefixIdx, matchCandidateIdx))
                    {
                        byte* candidatePtr = prefixPtr + (matchCandidateIdx - prefixIdx);
                        if (Read32(candidatePtr) == pattern)
                        {
                            long forwardPatternLength = CountPattern(candidatePtr + sizeof(uint), iHighLimit, pattern) + sizeof(uint);
                            long backLength = ReverseCountPattern(candidatePtr, prefixPtr, pattern);

                            // Limit backLength not to go further than lowestMatchIndex.
                            uint backStart = matchCandidateIdx - (uint)backLength;
                            backLength = matchCandidateIdx - (backStart > lowestMatchIndex ? backStart : lowestMatchIndex);
                            long currentSegmentLength = backLength + forwardPatternLength;

                            // Adjust to the end of the pattern if the source pattern fits, otherwise to its beginning.
                            if (currentSegmentLength >= srcPatternLength && forwardPatternLength <= srcPatternLength)
                            {
                                uint newMatchIndex = matchCandidateIdx + (uint)forwardPatternLength - (uint)srcPatternLength;
                                if (ProtectDictEnd(prefixIdx, newMatchIndex))
                                    matchIndex = newMatchIndex;
                                else
                                    matchIndex = prefixIdx;
                            }
                            else
                            {
                                uint newMatchIndex = matchCandidateIdx - (uint)backLength;
                                if (!ProtectDictEnd(prefixIdx, newMatchIndex))
                                {
                                    matchIndex = prefixIdx;
                                }
                                else
                                {
                                    matchIndex = newMatchIndex;
                                    if (lookBackLength == 0)
                                    {
                                        long maxMl = currentSegmentLength < srcPatternLength ? currentSegmentLength : srcPatternLength;
                                        if (longest < maxMl)
                                        {
                                            if ((ip - prefixPtr) + prefixIdx - matchIndex > DistanceMax)
                                                break;

                                            longest = (int)maxMl;
                                            matchpos = prefixPtr + ((long)matchIndex - prefixIdx);
                                            startpos = ip;
                                        }

                                        uint distToNextPattern = chainTable[(ushort)matchIndex];
                                        if (distToNextPattern > matchIndex)
                                            break;

                                        matchIndex -= distToNextPattern;
                                    }
                                }
                            }

                            continue;
                        }
                    }
                }

                // Follow the current chain.
                matchIndex -= chainTable[(ushort)matchIndex];
            }

            return longest;
        }

        /// <summary>LZ4HC_InsertAndFindBestMatch: a match from <paramref name="ip"/> forward only.</summary>
        static int InsertAndFindBestMatch(ref Context context, byte* ip, byte* iLimit, ref byte* matchpos, int maxNbAttempts, bool patternAnalysis)
        {
            byte* uselessPtr = ip;
            return InsertAndGetWiderMatch(ref context, ip, ip, iLimit, MinMatch - 1, ref matchpos, ref uselessPtr, maxNbAttempts, patternAnalysis);
        }

        /// <summary>LZ4HC_encodeSequence: writes the literals since <paramref name="anchor"/> and one match. Returns true when the output is full.</summary>
        static bool EncodeSequence(ref byte* ip, ref byte* op, ref byte* anchor, int matchLength, byte* match, bool isLimited, byte* oend)
        {
            byte* token = op++;

            // Literal length.
            long length = ip - anchor;
            if (isLimited && op + length / 255 + length + (2 + 1 + LastLiterals) > oend)
                return true;

            if (length >= RunMask)
            {
                long len = length - RunMask;
                *token = RunMask << MlBits;
                for (; len >= 255; len -= 255)
                {
                    *op++ = 255;
                }

                *op++ = (byte)len;
            }
            else
            {
                *token = (byte)(length << MlBits);
            }

            // Literals.
            for (long i = 0; i < length; i++)
            {
                op[i] = anchor[i];
            }

            op += length;

            // Offset, little-endian.
            ushort offset = (ushort)(ip - match);
            op[0] = (byte)offset;
            op[1] = (byte)(offset >> 8);
            op += 2;

            // Match length.
            length = matchLength - MinMatch;
            if (isLimited && op + length / 255 + (1 + LastLiterals) > oend)
                return true;

            if (length >= MlMask)
            {
                *token += MlMask;
                length -= MlMask;
                for (; length >= 510; length -= 510)
                {
                    *op++ = 255;
                    *op++ = 255;
                }

                if (length >= 255)
                {
                    length -= 255;
                    *op++ = 255;
                }

                *op++ = (byte)length;
            }
            else
            {
                *token += (byte)length;
            }

            // Prepare the next loop.
            ip += matchLength;
            anchor = ip;
            return false;
        }

        /// <summary>LZ4HC_compress_hashChain with limitedOutput or notLimited, and no dictionary.</summary>
        static int CompressHashChain(ref Context context, byte* source, byte* dest, int inputSize, int maxOutputSize, int maxNbAttempts, bool isLimited)
        {
            bool patternAnalysis = maxNbAttempts > 128;

            byte* ip = source;
            byte* anchor = ip;
            byte* iend = ip + inputSize;
            byte* mflimit = iend - MfLimit;
            byte* matchlimit = iend - LastLiterals;

            byte* op = dest;
            byte* oend = op + maxOutputSize;

            int ml0, ml, ml2, ml3;
            byte* start0;
            byte* ref0;
            byte* matchRef = null;
            byte* start2 = null;
            byte* ref2 = null;
            byte* start3 = null;
            byte* ref3 = null;

            // Input too small: no compression, all literals.
            if (inputSize < MinLength)
                goto LastLiteralsLabel;

            // Main loop.
            while (ip <= mflimit)
            {
                ml = InsertAndFindBestMatch(ref context, ip, matchlimit, ref matchRef, maxNbAttempts, patternAnalysis);
                if (ml < MinMatch)
                {
                    ip++;
                    continue;
                }

                // Saved, in case we would skip too much.
                start0 = ip;
                ref0 = matchRef;
                ml0 = ml;

                Search2:
                if (ip + ml <= mflimit)
                    ml2 = InsertAndGetWiderMatch(ref context, ip + ml - 2, ip + 0, matchlimit, ml, ref ref2, ref start2, maxNbAttempts, patternAnalysis);
                else
                    ml2 = ml;

                // No better match: encode ML1.
                if (ml2 == ml)
                {
                    if (EncodeSequence(ref ip, ref op, ref anchor, ml, matchRef, isLimited, oend))
                        return 0;

                    continue;
                }

                // The first match was skipped at least once: squeeze ML1 between ML0 (the original ML1) and ML2.
                if (start0 < ip && start2 < ip + ml0)
                {
                    ip = start0;
                    matchRef = ref0;
                    ml = ml0;
                }

                // Here, start0 == ip. A first match too small is removed.
                if (start2 - ip < 3)
                {
                    ml = ml2;
                    ip = start2;
                    matchRef = ref2;
                    goto Search2;
                }

                Search3:
                // ml2 > ml1, and ip1 + 3 <= ip2, usually < ip1 + ml1.
                if (start2 - ip < OptimalMl)
                {
                    int newMl = ml;
                    if (newMl > OptimalMl)
                        newMl = OptimalMl;

                    if (ip + newMl > start2 + ml2 - MinMatch)
                        newMl = (int)(start2 - ip) + ml2 - MinMatch;

                    int correction = newMl - (int)(start2 - ip);
                    if (correction > 0)
                    {
                        start2 += correction;
                        ref2 += correction;
                        ml2 -= correction;
                    }
                }

                // Now start2 = ip + newMl, with newMl = min(ml, OptimalMl = 18).
                if (start2 + ml2 <= mflimit)
                    ml3 = InsertAndGetWiderMatch(ref context, start2 + ml2 - 3, start2, matchlimit, ml2, ref ref3, ref start3, maxNbAttempts, patternAnalysis);
                else
                    ml3 = ml2;

                // No better match: encode ML1 and ML2.
                if (ml3 == ml2)
                {
                    if (start2 < ip + ml)
                        ml = (int)(start2 - ip);

                    if (EncodeSequence(ref ip, ref op, ref anchor, ml, matchRef, isLimited, oend))
                        return 0;

                    ip = start2;
                    if (EncodeSequence(ref ip, ref op, ref anchor, ml2, ref2, isLimited, oend))
                        return 0;

                    continue;
                }

                // Not enough space for match 2: remove it.
                if (start3 < ip + ml + 3)
                {
                    // Seq1 can be written now: Seq2 is removed, so Seq3 becomes Seq1.
                    if (start3 >= ip + ml)
                    {
                        if (start2 < ip + ml)
                        {
                            int correction = (int)(ip + ml - start2);
                            start2 += correction;
                            ref2 += correction;
                            ml2 -= correction;
                            if (ml2 < MinMatch)
                            {
                                start2 = start3;
                                ref2 = ref3;
                                ml2 = ml3;
                            }
                        }

                        if (EncodeSequence(ref ip, ref op, ref anchor, ml, matchRef, isLimited, oend))
                            return 0;

                        ip = start3;
                        matchRef = ref3;
                        ml = ml3;

                        start0 = start2;
                        ref0 = ref2;
                        ml0 = ml2;
                        goto Search2;
                    }

                    start2 = start3;
                    ref2 = ref3;
                    ml2 = ml3;
                    goto Search3;
                }

                // Three ascending matches: write the first, ML1, once its length is decided.
                if (start2 < ip + ml)
                {
                    if (start2 - ip < OptimalMl)
                    {
                        if (ml > OptimalMl)
                            ml = OptimalMl;

                        if (ip + ml > start2 + ml2 - MinMatch)
                            ml = (int)(start2 - ip) + ml2 - MinMatch;

                        int correction = ml - (int)(start2 - ip);
                        if (correction > 0)
                        {
                            start2 += correction;
                            ref2 += correction;
                            ml2 -= correction;
                        }
                    }
                    else
                    {
                        ml = (int)(start2 - ip);
                    }
                }

                if (EncodeSequence(ref ip, ref op, ref anchor, ml, matchRef, isLimited, oend))
                    return 0;

                // ML2 becomes ML1.
                ip = start2;
                matchRef = ref2;
                ml = ml2;

                // ML3 becomes ML2.
                start2 = start3;
                ref2 = ref3;
                ml2 = ml3;

                // Find a new ML3.
                goto Search3;
            }

            LastLiteralsLabel:
            {
                long lastRunSize = iend - anchor;
                long llAdd = (lastRunSize + 255 - RunMask) / 255;
                long totalSize = 1 + llAdd + lastRunSize;
                if (isLimited && op + totalSize > oend)
                    return 0;

                if (lastRunSize >= RunMask)
                {
                    long accumulator = lastRunSize - RunMask;
                    *op++ = RunMask << MlBits;
                    for (; accumulator >= 255; accumulator -= 255)
                    {
                        *op++ = 255;
                    }

                    *op++ = (byte)accumulator;
                }
                else
                {
                    *op++ = (byte)(lastRunSize << MlBits);
                }

                for (long i = 0; i < lastRunSize; i++)
                {
                    op[i] = anchor[i];
                }

                op += lastRunSize;
            }

            return (int)(op - dest);
        }
    }
}
