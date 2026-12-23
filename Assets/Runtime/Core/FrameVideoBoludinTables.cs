using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>Holds a video's word tables for <see cref="FrameVideoBoludin"/>, one per word kind.</summary>
    /// <remarks>
    /// A kind's table starts with the 256 most used words, for code 1. Up to 65,536 more words follow, for code 2,
    /// each with at least <see cref="MinimumUses"/> uses.
    /// A use is a word that differs from the word before it of the same kind in its frame, because code 0 covers a repeat.
    /// </remarks>
    public sealed class FrameVideoBoludinTables
    {
        /// <summary>The fewest uses that a word needs to get a 2-byte position.</summary>
        /// <remarks>Each use saves 2 bytes, and the word costs 4 in the table.</remarks>
        public const int MinimumUses = 3;

        /// <summary>The most words that a kind's stored table can hold.</summary>
        public const int MaxStoredWords = FrameVideoBoludin.TableLength;

        /// <summary>The bytes of a block, which are 8 for BC1 and 16 for BC7.</summary>
        public readonly int blockSize;

        /// <summary>Each kind's table as the stream file stores it, kind 0 first.</summary>
        public readonly uint[][] words;

        /// <summary>
        /// Every kind's table as the decoders read it: <see cref="FrameVideoBoludin.TableLength"/> words per kind, kind 0 first.
        /// </summary>
        /// <remarks>Takes about 263 KB per kind: 526 KB for BC1 and 1.05 MB for BC7.</remarks>
        public readonly uint[] table;

        /// <summary>Creates the tables from the words that a stream file stores.</summary>
        /// <param name="blockSize"><see cref="FrameVideoBoludin.Bc1BlockSize"/> or <see cref="FrameVideoBoludin.Bc7BlockSize"/>.</param>
        /// <param name="words">Each kind's stored table, kind 0 first. There must be one table per 4 bytes of a block.</param>
        public FrameVideoBoludinTables(int blockSize, uint[][] words)
        {
            if (!FrameVideoBoludin.PacksBlockSize(blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but got {blockSize}.", nameof(blockSize));

            if (words == null || words.Length != blockSize >> 2)
                throw new ArgumentException($"{blockSize}-byte blocks need {blockSize >> 2} word tables.", nameof(words));

            this.blockSize = blockSize;
            this.words = words;
            table = new uint[words.Length * FrameVideoBoludin.TableLength];

            for (int kind = 0; kind < words.Length; kind++)
            {
                uint[] kindWords = words[kind] ?? throw new ArgumentNullException(nameof(words));
                if (kindWords.Length > MaxStoredWords)
                    throw new ArgumentException($"A word table holds at most {MaxStoredWords} words, but got {kindWords.Length}.", nameof(words));

                Array.Copy(kindWords, 0, table, kind * FrameVideoBoludin.TableLength, kindWords.Length);
            }
        }

        /// <summary>Creates BC1 tables from the stored endpoint and selector words.</summary>
        public FrameVideoBoludinTables(uint[] endpointWords, uint[] selectorWords)
            : this(FrameVideoBoludin.Bc1BlockSize, new[] { endpointWords, selectorWords })
        {
        }

        /// <summary>How many word kinds a block has: 2 for BC1, 4 for BC7.</summary>
        public int kindCount => words.Length;

        /// <summary>The bytes of the tables in the stream file, with their flags field and word counts.</summary>
        public int storedSize
        {
            get
            {
                int size = sizeof(int);
                for (int kind = 0; kind < words.Length; kind++)
                {
                    size += sizeof(int) + 4 * words[kind].Length;
                }

                return size;
            }
        }

        /// <summary>Builds the tables from the most used words of all the frames.</summary>
        /// <param name="frames">Each distinct frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameSizes">Each frame's size in bytes.</param>
        /// <param name="blockCount">The frames' block count.</param>
        /// <param name="blockSize"><see cref="FrameVideoBoludin.Bc1BlockSize"/> or <see cref="FrameVideoBoludin.Bc7BlockSize"/>.</param>
        /// <param name="threadCount">How many threads count the words, or 0 for one per core. The tables don't depend on it.</param>
        /// <param name="kernels">The loops to run, or null for the managed ones. The tables don't depend on them.</param>
        public static FrameVideoBoludinTables Build(IReadOnlyList<byte[]> frames, IReadOnlyList<int> frameSizes, int blockCount, int blockSize,
            int threadCount = 0, FrameVideoBoludinKernels kernels = null)
        {
            return Build(new FrameVideoBoludinFrames.InMemory(frames, frameSizes), blockCount, blockSize, threadCount, kernels);
        }

        /// <summary>Builds the tables from frames that are read in batches.</summary>
        internal static FrameVideoBoludinTables Build(FrameVideoBoludinFrames frames, int blockCount, int blockSize, int threadCount,
            FrameVideoBoludinKernels kernels)
        {
            kernels = kernels ?? FrameVideoBoludinKernels.Managed;
            if (!FrameVideoBoludin.PacksBlockSize(blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but got {blockSize}.", nameof(blockSize));

            threadCount = FrameVideoBoludinFrames.ThreadsFor(threadCount);
            int[] mapLengths = new int[frames.Count];
            int kindCount = blockSize >> 2;
            uint[][] words = new uint[kindCount][];

            // One kind at a time, because a long BC7 video has tens of millions of words.
            for (int kind = 0; kind < kindCount; kind++)
            {
                long[] order = CountWords(frames, mapLengths, kind == 0, blockCount, kind, blockSize, threadCount, kernels);
                words[kind] = PlainTable(order);
            }

            return new FrameVideoBoludinTables(blockSize, words);
        }

        /// <summary>The position of each word in its kind's table, as the open-addressed tables that the packing loop reads.</summary>
        /// <remarks>
        /// Created on first use. Several threads can read it at once, and they all get the same instance.
        /// Holds each slot's word, its position plus 1 (0 for an empty slot), and the slot mask. Each kind takes mask + 1 slots, kind 0 first.
        /// A word that the table holds twice keeps its first position.
        /// </remarks>
        internal KernelPositions kernelPositions
        {
            get
            {
                KernelPositions made = Volatile.Read(ref kernelPositionsValue);
                if (made != null)
                    return made;

                made = new KernelPositions(this);
                return Interlocked.CompareExchange(ref kernelPositionsValue, made, null) ?? made;
            }
        }

        KernelPositions kernelPositionsValue;

        /// <summary>See <see cref="kernelPositions"/>.</summary>
        internal sealed class KernelPositions
        {
            public readonly uint[] words;
            public readonly int[] values;
            public readonly int mask;

            public KernelPositions(FrameVideoBoludinTables tables)
            {
                int longest = 0;
                for (int kind = 0; kind < tables.kindCount; kind++)
                {
                    longest = Math.Max(longest, tables.words[kind].Length);
                }

                int slots = FrameVideoBoludinKernels.PowerOfTwoAtLeast(longest * 2);
                mask = slots - 1;
                words = new uint[slots * tables.kindCount];
                values = new int[slots * tables.kindCount];

                for (int kind = 0; kind < tables.kindCount; kind++)
                {
                    uint[] kindWords = tables.words[kind];
                    for (int i = 0; i < kindWords.Length; i++)
                    {
                        uint word = kindWords[i];
                        int slot = (int)(FrameVideoBoludinKernels.Mix(word) & (uint)mask);
                        bool isKnown = false;
                        while (values[kind * slots + slot] != 0)
                        {
                            if (words[kind * slots + slot] == word)
                            {
                                isKnown = true;
                                break;
                            }

                            slot = (slot + 1) & mask;
                        }

                        if (isKnown)
                            continue;

                        words[kind * slots + slot] = word;
                        values[kind * slots + slot] = i + 1;
                    }
                }
            }
        }

        /// <summary>Returns a kind's table, made from the keys that <see cref="CountWords"/> returns.</summary>
        static uint[] PlainTable(long[] order)
        {
            List<uint> table = new List<uint>();
            int hot = Math.Min(order.Length, FrameVideoBoludin.HotWordCount);
            for (int i = 0; i < hot; i++)
            {
                table.Add(WordOf(order[i]));
            }

            int warmEnd = Math.Min(order.Length, FrameVideoBoludin.TableLength);
            List<uint> warm = new List<uint>();
            for (int i = hot; i < warmEnd; i++)
            {
                if (UsesOf(order[i]) >= MinimumUses)
                    warm.Add(WordOf(order[i]));
            }

            if (warm.Count > 0)
            {
                // Never runs, because more words only follow a full 256.
                while (table.Count < FrameVideoBoludin.HotWordCount)
                {
                    table.Add(table[0]);
                }

                table.AddRange(warm);
            }

            return table.ToArray();
        }

        /// <summary>Returns a sort key that puts the most used words first, and the smaller word first in a tie.</summary>
        /// <remarks>Two words never get the same key, so the order doesn't depend on how they were counted.</remarks>
        static long KeyOf(uint word, int uses)
        {
            // Put the inverted use count in the high half, so a plain sort of the keys is enough.
            return ((long)(int.MaxValue - uses) << 32) | word;
        }

        static uint WordOf(long key)
        {
            return (uint)key;
        }

        static int UsesOf(long key)
        {
            return int.MaxValue - (int)(key >> 32);
        }

        /// <summary>
        /// Returns the sorted keys of a kind's most used words over all frames, up to <see cref="FrameVideoBoludin.TableLength"/> of them.
        /// </summary>
        /// <remarks>
        /// Each batch goes in two steps. First each thread reads the words of some frames, and groups every use by the thread that counts
        /// that word, from <see cref="FrameVideoBoludinKernels.PartOf"/>. Then each thread counts its own part of every frame.
        /// Exactly one thread counts each word, so the counts never have to be merged.
        /// At the end, each thread sorts its own words, and merging those lists gives the most used of all.
        /// The result is the same for any thread count.
        /// </remarks>
        /// <param name="readsMapLengths">True to first fill <paramref name="mapLengths"/> with the length of each frame's block map.</param>
        static unsafe long[] CountWords(FrameVideoBoludinFrames frames, int[] mapLengths, bool readsMapLengths, int blockCount, int kind, int blockSize, int threadCount,
            FrameVideoBoludinKernels kernels)
        {
            WordCounts[] uses = new WordCounts[threadCount];
            for (int part = 0; part < threadCount; part++)
            {
                uses[part] = new WordCounts(kernels);
            }

            // Each frame's uses grouped by part, and where each part starts.
            uint[][] frameUses = new uint[0][];
            int[][] partStarts = new int[0][];
            ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = threadCount };

            frames.ForEachBatch(threadCount, (first, batch) =>
            {
                if (frameUses.Length < batch.Count)
                {
                    int grown = frameUses.Length;
                    Array.Resize(ref frameUses, batch.Count);
                    Array.Resize(ref partStarts, batch.Count);
                    for (int i = grown; i < batch.Count; i++)
                    {
                        frameUses[i] = new uint[0];
                        partStarts[i] = new int[threadCount + 1];
                    }
                }

                Parallel.For(0, batch.Count, options, () => new int[threadCount], (i, _, cursors) =>
                {
                    int frameSize = frames.FrameSize(first + i);
                    if (readsMapLengths)
                        mapLengths[first + i] = FrameVideoBlockMap.Read(batch[i], frameSize, blockCount, null);

                    int start = mapLengths[first + i] + 4 * kind;
                    int wordCount = Math.Max(0, (frameSize - start + blockSize - 1) / blockSize);
                    if (frameUses[i].Length < wordCount)
                        frameUses[i] = new uint[wordCount];

                    fixed (byte* frame = batch[i])
                    fixed (uint* frameUse = frameUses[i])
                    fixed (int* starts = partStarts[i])
                    fixed (int* scratch = cursors)
                    {
                        kernels.splitUses(frame, start, frameSize, blockSize, threadCount, frameUse, starts, scratch);
                    }

                    return cursors;
                }, _ => { });

                Parallel.For(0, threadCount, options, part =>
                {
                    WordCounts counts = uses[part];
                    for (int i = 0; i < batch.Count; i++)
                    {
                        int partStart = partStarts[i][part];
                        counts.Add(frameUses[i], partStart, partStarts[i][part + 1] - partStart);
                    }
                });
            });

            long[][] partOrders = new long[threadCount][];
            Parallel.For(0, threadCount, options, part =>
            {
                long[] keys = uses[part].Keys();
                uses[part] = null;
                Array.Sort(keys);
                partOrders[part] = keys;
            });

            // Take the smallest front key, because each thread's keys are sorted.
            int wordTotal = 0;
            foreach (long[] keys in partOrders)
            {
                wordTotal += keys.Length;
            }

            long[] best = new long[Math.Min(wordTotal, FrameVideoBoludin.TableLength)];
            int[] fronts = new int[threadCount];
            for (int i = 0; i < best.Length; i++)
            {
                int bestPart = -1;
                for (int part = 0; part < threadCount; part++)
                {
                    bool hasMore = fronts[part] < partOrders[part].Length;
                    if (hasMore && (bestPart < 0 || partOrders[part][fronts[part]] < partOrders[bestPart][fronts[bestPart]]))
                        bestPart = part;
                }

                best[i] = partOrders[bestPart][fronts[bestPart]];
                fronts[bestPart]++;
            }

            return best;
        }

        /// <summary>Counts the uses of each word in an open-addressed table.</summary>
        /// <remarks>It has arrays instead of entry objects, so the kernels can run its loops. A count of 0 marks an empty slot.</remarks>
        sealed unsafe class WordCounts
        {
            readonly FrameVideoBoludinKernels kernels;
            uint[] words = new uint[1 << 12];
            int[] counts = new int[1 << 12];
            int used;

            public WordCounts(FrameVideoBoludinKernels kernels)
            {
                this.kernels = kernels;
            }

            /// <summary>Adds one use for each word in the range, and grows the table as it fills.</summary>
            public void Add(uint[] source, int offset, int count)
            {
                while (count > 0)
                {
                    int added;
                    int filled = used;
                    fixed (uint* from = source)
                    fixed (uint* tableWords = words)
                    fixed (int* tableCounts = counts)
                    {
                        added = kernels.addWords(from + offset, count, tableWords, tableCounts, words.Length, &filled);
                    }

                    used = filled;
                    offset += added;
                    count -= added;
                    if (count > 0)
                        Grow();
                }
            }

            /// <summary>Returns the sort key of every word, unsorted.</summary>
            public long[] Keys()
            {
                long[] keys = new long[used];
                int next = 0;
                for (int slot = 0; slot < words.Length; slot++)
                {
                    if (counts[slot] > 0)
                        keys[next++] = KeyOf(words[slot], counts[slot]);
                }

                return keys;
            }

            void Grow()
            {
                uint[] newWords = new uint[words.Length * 2];
                int[] newCounts = new int[words.Length * 2];
                fixed (uint* oldWordsPtr = words)
                fixed (int* oldCountsPtr = counts)
                fixed (uint* newWordsPtr = newWords)
                fixed (int* newCountsPtr = newCounts)
                {
                    kernels.rehash(oldWordsPtr, oldCountsPtr, words.Length, newWordsPtr, newCountsPtr, newWords.Length);
                }

                words = newWords;
                counts = newCounts;
            }
        }
    }
}
