using System;

namespace Brian.FrameVideo
{
    /// <summary>Holds the inner loops of Boludin's table build and packing, one delegate per loop.</summary>
    /// <remarks>
    /// The static methods are the managed loops. They use pointers and don't touch managed objects, so Burst can compile them.
    /// An instance can hold Burst entry points instead, so this Unity-free assembly doesn't need a Burst reference.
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

        /// <summary>The managed loops, which run wherever a call gets null kernels.</summary>
        public static readonly FrameVideoBoludinKernels Managed = new FrameVideoBoludinKernels(SplitUses, AddWords, Rehash, EncodeWords);

        public readonly SplitUsesKernel splitUses;
        public readonly AddWordsKernel addWords;
        public readonly RehashKernel rehash;
        public readonly EncodeWordsKernel encodeWords;

        /// <summary>Creates kernels from other versions of the same loops, such as their Burst entry points.</summary>
        public FrameVideoBoludinKernels(SplitUsesKernel splitUses, AddWordsKernel addWords, RehashKernel rehash, EncodeWordsKernel encodeWords)
        {
            this.splitUses = splitUses;
            this.addWords = addWords;
            this.rehash = rehash;
            this.encodeWords = encodeWords;
        }

        /// <summary>Returns which of <paramref name="partCount"/> threads counts <paramref name="word"/>, always the same one.</summary>
        public static int PartOf(uint word, int partCount)
        {
            // A multiplicative hash spreads the words evenly over the threads.
            return (int)(((ulong)(word * 2654435761u) * (ulong)partCount) >> 32);
        }

        /// <summary>Hashes a word with MurmurHash3's finalizer, to pick a slot in the open-addressed tables.</summary>
        /// <remarks>
        /// Use its low bits. <see cref="PartOf"/> uses the high bits of a different hash, so the words of one part still spread over all the slots.
        /// </remarks>
        public static uint Mix(uint word)
        {
            word ^= word >> 16;
            word *= 0x85EBCA6B;
            word ^= word >> 13;
            word *= 0xC2B2AE35;
            word ^= word >> 16;
            return word;
        }

        /// <summary>Groups a frame's uses of one word kind by the part that counts them. Returns how many there are.</summary>
        /// <remarks>
        /// Reads one word every <paramref name="blockSize"/> bytes, from <paramref name="start"/> up to <paramref name="frameSize"/>.
        /// A use is a word that differs from the word before it, because code 0 covers a repeat. The uses of a part stay in frame order.
        /// </remarks>
        /// <param name="uses">Receives the uses. Must hold one word per stored block of the frame.</param>
        /// <param name="partStarts">
        /// Receives <paramref name="partCount"/> + 1 offsets. The uses of part p go from partStarts[p] up to partStarts[p + 1].
        /// </param>
        /// <param name="cursors">Scratch memory for <paramref name="partCount"/> ints.</param>
        public static int SplitUses(byte* frame, int start, int frameSize, int blockSize, int partCount, uint* uses, int* partStarts, int* cursors)
        {
            for (int part = 0; part <= partCount; part++)
            {
                partStarts[part] = 0;
            }

            // Count each part's uses first, so they all fit in one buffer.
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

            // Then write each use in its part.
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

        /// <summary>Adds one use for each word to a table of use counts. Returns how many words it added.</summary>
        /// <remarks>
        /// Stops before the table gets more than half full. The caller has to grow it with <see cref="Rehash"/> and add the rest.
        /// The table is open-addressed, and a count of 0 marks an empty slot.
        /// </remarks>
        /// <param name="capacity">How many slots the table has, a power of two.</param>
        /// <param name="used">How many slots are filled. The call updates it.</param>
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

        /// <summary>Moves a table of use counts into a larger, empty one. <paramref name="newCapacity"/> must be a power of two.</summary>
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

        /// <summary>Writes the codes and data bytes of a frame's stored blocks. Returns the cursor after the last data byte.</summary>
        /// <param name="words">The frame's stored blocks as words, <paramref name="storedCount"/> times <paramref name="kindCount"/> of them.</param>
        /// <param name="codes">Receives the codes. Its bytes must be 0 before the call.</param>
        /// <param name="destination">Receives the data bytes from <paramref name="cursor"/> on. Must have room for 4 bytes per word.</param>
        /// <param name="positionWords">
        /// The word of each slot in the open-addressed tables of word positions, <paramref name="positionMask"/> + 1 slots per kind, kind 0 first.
        /// </param>
        /// <param name="positionValues">Each slot's position plus 1, or 0 for an empty slot.</param>
        public static int EncodeWords(uint* words, int storedCount, int kindCount, byte* codes, byte* destination, int cursor,
            uint* positionWords, int* positionValues, int positionMask)
        {
            // The previous word of each kind, which code 0 repeats.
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

        /// <summary>Returns the smallest power of two that is at least <paramref name="value"/> and 16.</summary>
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
