using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The inner loops of Boludin's table build and packer, as plain pointer code with no managed objects, so Burst compiles them.
    /// <see cref="FrameVideoBoludinTables.Build(FrameVideoBoludinFrames, int, int, bool, int, FrameVideoBoludinKernels)"/> and
    /// <see cref="FrameVideoBoludinPacker.Pack"/> call them through an instance, whose delegates default to these managed methods.
    /// The editor's bake passes an instance whose delegates are Burst entry points, so this Unity-free assembly needs no Burst reference.
    /// </summary>
    /// <remarks>
    /// Every loop gives the same result managed or Burst-compiled, so the tables and the packed bytes don't depend on Burst.
    /// </remarks>
    public sealed unsafe class FrameVideoBoludinKernels
    {
        /// <summary>See <see cref="SplitUses"/>.</summary>
        public delegate int SplitUsesKernel(byte* frame, int start, int frameSize, int blockSize, int partCount, uint* uses, int* partStarts, int* cursors);

        /// <summary>See <see cref="AddWords"/>.</summary>
        public delegate int AddWordsKernel(uint* words, int count, uint* tableWords, int* tableCounts, int capacity, int* used);

        /// <summary>See <see cref="Rehash"/>.</summary>
        public delegate void RehashKernel(uint* oldWords, int* oldCounts, int oldCapacity, uint* newWords, int* newCounts, int newCapacity);

        /// <summary>See <see cref="EncodeWords"/>.</summary>
        public delegate int EncodeWordsKernel(uint* words, int storedCount, int kindCount, byte* codes, byte* destination, int cursor,
            uint* positionWords, int* positionValues, int positionMask);

        /// <summary>The managed kernels, which every call without other kernels uses.</summary>
        public static readonly FrameVideoBoludinKernels Managed = new FrameVideoBoludinKernels(SplitUses, AddWords, Rehash, EncodeWords);

        public readonly SplitUsesKernel splitUses;
        public readonly AddWordsKernel addWords;
        public readonly RehashKernel rehash;
        public readonly EncodeWordsKernel encodeWords;

        /// <summary>Kernels from other implementations of the same loops, such as their Burst entry points.</summary>
        public FrameVideoBoludinKernels(SplitUsesKernel splitUses, AddWordsKernel addWords, RehashKernel rehash, EncodeWordsKernel encodeWords)
        {
            this.splitUses = splitUses;
            this.addWords = addWords;
            this.rehash = rehash;
            this.encodeWords = encodeWords;
        }

        /// <summary>
        /// Which of <paramref name="partCount"/> threads counts <paramref name="word"/>. A multiplicative hash spreads the words evenly,
        /// and every word belongs to exactly one thread, so the threads' counts never overlap.
        /// </summary>
        public static int PartOf(uint word, int partCount)
        {
            return (int)(((ulong)(word * 2654435761u) * (ulong)partCount) >> 32);
        }

        /// <summary>
        /// MurmurHash3's finalizer. Its low bits pick a slot in the open-addressed tables. <see cref="PartOf"/> uses a different hash's high bits,
        /// so the words of one part still spread over a table's slots.
        /// </summary>
        public static uint Mix(uint word)
        {
            word ^= word >> 16;
            word *= 0x85EBCA6B;
            word ^= word >> 13;
            word *= 0xC2B2AE35;
            word ^= word >> 16;
            return word;
        }

        /// <summary>
        /// Reads one frame's words of one kind, from <paramref name="start"/> every <paramref name="blockSize"/> bytes up to <paramref name="frameSize"/>,
        /// and writes each use into <paramref name="uses"/>, grouped by the part that counts it, in frame order within a part.
        /// A use is a word that differs from the word before it, because code 0 covers a repeat. Returns the number of uses.
        /// </summary>
        /// <param name="uses">Room for one word per block of the frame.</param>
        /// <param name="partStarts">Receives <paramref name="partCount"/> + 1 offsets: part p's uses are from partStarts[p] to partStarts[p + 1].</param>
        /// <param name="cursors"><paramref name="partCount"/> ints of scratch.</param>
        public static int SplitUses(byte* frame, int start, int frameSize, int blockSize, int partCount, uint* uses, int* partStarts, int* cursors)
        {
            for (int part = 0; part <= partCount; part++)
            {
                partStarts[part] = 0;
            }

            // First count each part's uses, then place them, so every part's uses sit together with no buffer per part.
            uint previous = 0;
            for (int offset = start; offset < frameSize; offset += blockSize)
            {
                uint word = *(uint*)(frame + offset);
                if (word != previous)
                    partStarts[partCount == 1 ? 1 : PartOf(word, partCount) + 1]++;

                previous = word;
            }

            for (int part = 0; part < partCount; part++)
            {
                partStarts[part + 1] += partStarts[part];
                cursors[part] = partStarts[part];
            }

            previous = 0;
            for (int offset = start; offset < frameSize; offset += blockSize)
            {
                uint word = *(uint*)(frame + offset);
                if (word != previous)
                {
                    int part = partCount == 1 ? 0 : PartOf(word, partCount);
                    uses[cursors[part]++] = word;
                }

                previous = word;
            }

            return partStarts[partCount];
        }

        /// <summary>
        /// Adds one use of each of <paramref name="count"/> words to an open-addressed table of use counts, where a count of 0 marks an empty slot.
        /// Stops before the table would be more than half full, and returns the words it added: the caller grows the table with
        /// <see cref="Rehash"/> and adds the rest.
        /// </summary>
        /// <param name="capacity">The table's slots, a power of two.</param>
        /// <param name="used">The table's filled slots, which this updates.</param>
        public static int AddWords(uint* words, int count, uint* tableWords, int* tableCounts, int capacity, int* used)
        {
            int mask = capacity - 1;
            int filled = *used;

            for (int i = 0; i < count; i++)
            {
                uint word = words[i];
                int slot = (int)(Mix(word) & (uint)mask);
                while (true)
                {
                    int slotCount = tableCounts[slot];
                    if (slotCount == 0)
                    {
                        if ((filled + 1) * 2 > capacity)
                        {
                            *used = filled;
                            return i;
                        }

                        tableWords[slot] = word;
                        tableCounts[slot] = 1;
                        filled++;
                        break;
                    }

                    if (tableWords[slot] == word)
                    {
                        tableCounts[slot] = slotCount + 1;
                        break;
                    }

                    slot = (slot + 1) & mask;
                }
            }

            *used = filled;
            return count;
        }

        /// <summary>Moves every filled slot of a table of use counts into an empty table of <paramref name="newCapacity"/> slots, a power of two.</summary>
        public static void Rehash(uint* oldWords, int* oldCounts, int oldCapacity, uint* newWords, int* newCounts, int newCapacity)
        {
            int mask = newCapacity - 1;
            for (int i = 0; i < oldCapacity; i++)
            {
                if (oldCounts[i] == 0)
                    continue;

                int slot = (int)(Mix(oldWords[i]) & (uint)mask);
                while (newCounts[slot] != 0)
                {
                    slot = (slot + 1) & mask;
                }

                newWords[slot] = oldWords[i];
                newCounts[slot] = oldCounts[i];
            }
        }

        /// <summary>
        /// Packs a frame's stored words with tables that use no lookback, as <see cref="FrameVideoBoludin.Encode"/> does: per word a 2-bit code,
        /// four to a code byte, and its data bytes. Code 0 repeats the word before of its kind, code 1 is a 1-byte table position,
        /// code 2 a 2-byte position past the first 256, and code 3 the word itself. Returns the cursor after the last data byte.
        /// </summary>
        /// <param name="words">The frame's stored blocks, as words: <paramref name="storedCount"/> times <paramref name="kindCount"/>.</param>
        /// <param name="codes">The code bytes, cleared, which this fills.</param>
        /// <param name="destination">Receives the data bytes from <paramref name="cursor"/>.</param>
        /// <param name="positionWords">Each kind's open-addressed table of word positions, <paramref name="positionMask"/> + 1 slots per kind, kind 0 first.</param>
        /// <param name="positionValues">Each slot's position plus 1, or 0 for an empty slot.</param>
        public static int EncodeWords(uint* words, int storedCount, int kindCount, byte* codes, byte* destination, int cursor,
            uint* positionWords, int* positionValues, int positionMask)
        {
            // Up to 4 kinds: the word before of each kind, for code 0.
            uint previous0 = 0, previous1 = 0, previous2 = 0, previous3 = 0;
            int slots = positionMask + 1;
            int wordCount = storedCount * kindCount;

            for (int wordIndex = 0; wordIndex < wordCount; wordIndex++)
            {
                int kind = kindCount == 2 ? wordIndex & 1 : wordIndex & 3;
                uint word = words[wordIndex];
                uint previous = kind == 0 ? previous0 : kind == 1 ? previous1 : kind == 2 ? previous2 : previous3;

                uint code;
                if (word == previous)
                {
                    code = 0;
                }
                else
                {
                    int position = -1;
                    int slot = (int)(Mix(word) & (uint)positionMask);
                    uint* kindWords = positionWords + kind * slots;
                    int* kindValues = positionValues + kind * slots;
                    while (kindValues[slot] != 0)
                    {
                        if (kindWords[slot] == word)
                        {
                            position = kindValues[slot] - 1;
                            break;
                        }

                        slot = (slot + 1) & positionMask;
                    }

                    if (position >= 0 && position < FrameVideoBoludin.HotWordCount)
                    {
                        code = 1;
                        destination[cursor++] = (byte)position;
                    }
                    else if (position >= 0)
                    {
                        code = 2;
                        int data = position - FrameVideoBoludin.HotWordCount;
                        destination[cursor++] = (byte)data;
                        destination[cursor++] = (byte)(data >> 8);
                    }
                    else
                    {
                        code = 3;
                        destination[cursor++] = (byte)word;
                        destination[cursor++] = (byte)(word >> 8);
                        destination[cursor++] = (byte)(word >> 16);
                        destination[cursor++] = (byte)(word >> 24);
                    }
                }

                if (kind == 0)
                    previous0 = word;
                else if (kind == 1)
                    previous1 = word;
                else if (kind == 2)
                    previous2 = word;
                else
                    previous3 = word;

                codes[wordIndex >> 2] |= (byte)(code << ((wordIndex & 3) << 1));
            }

            return cursor;
        }

        /// <summary>The smallest power of two at least <paramref name="value"/>, and at least 16.</summary>
        public static int PowerOfTwoAtLeast(int value)
        {
            int result = 16;
            while (result < value)
            {
                result <<= 1;
            }

            return result;
        }
    }
}
