using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// A video's word tables for <see cref="FrameVideoBoludin"/>: one table per word kind, for the whole video. A BC1 video has two kinds,
    /// endpoint words and selector words. A BC7 video has four, one per 32-bit position of its blocks.
    /// </summary>
    /// <remarks>
    /// Without lookback, a kind's table holds the 256 most used words, at the positions code 1 reads, then up to 65,536 more words
    /// used at least <see cref="MinimumUses"/> times, at the positions code 2 reads. With lookback, a BC1 option, code 1 reads earlier words of the frame
    /// instead, so the table holds up to 65,536 words, all at the positions code 2 reads. A use is a word that differs from the
    /// word before it of the same kind in its frame, because code 0 covers a repeat.
    /// </remarks>
    public sealed class FrameVideoBoludinTables
    {
        /// <summary>The fewest uses that earn a word a 2-byte position: it saves 2 bytes per use, and costs 4 in the table.</summary>
        public const int MinimumUses = 3;

        /// <summary>The most words a kind's stored table holds.</summary>
        public const int MaxStoredWords = FrameVideoBoludin.TableLength;

        /// <summary>The block size the tables pack: <see cref="FrameVideoBoludin.Bc1BlockSize"/> or <see cref="FrameVideoBoludin.Bc7BlockSize"/>.</summary>
        public readonly int blockSize;

        /// <summary><see cref="FrameVideoBoludin.EndpointLookback"/> and <see cref="FrameVideoBoludin.SelectorLookback"/> for BC1. Always 0 for BC7.</summary>
        public readonly int flags;

        /// <summary>Each kind's table as the stream file stores it, kind 0 first.</summary>
        public readonly uint[][] words;

        /// <summary>
        /// Every kind's table as the decoders read it: <see cref="FrameVideoBoludin.TableLength"/> words per kind, kind 0 first.
        /// About 263 KB per kind: 526 KB for BC1 and 1.05 MB for BC7.
        /// </summary>
        public readonly uint[] table;

        readonly Dictionary<uint, int>[] positions;

        /// <summary>
        /// Makes the tables from the words a stream file stores. A lookback kind's words start at position 256, past the 1-byte positions.
        /// </summary>
        /// <param name="blockSize"><see cref="FrameVideoBoludin.Bc1BlockSize"/> or <see cref="FrameVideoBoludin.Bc7BlockSize"/>.</param>
        /// <param name="flags">The lookback flags, BC1 only.</param>
        /// <param name="words">Each kind's stored table, kind 0 first: one per 4 bytes of a block.</param>
        public FrameVideoBoludinTables(int blockSize, int flags, uint[][] words)
        {
            if (!FrameVideoBoludin.PacksBlockSize(blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but got {blockSize}.", nameof(blockSize));

            int knownFlags = blockSize == FrameVideoBoludin.Bc1BlockSize ? FrameVideoBoludin.EndpointLookback | FrameVideoBoludin.SelectorLookback : 0;
            if ((flags & ~knownFlags) != 0)
                throw new ArgumentException($"The word table flags {flags} hold a bit {blockSize}-byte blocks don't use.", nameof(flags));

            if (words == null || words.Length != blockSize >> 2)
                throw new ArgumentException($"{blockSize}-byte blocks need {blockSize >> 2} word tables.", nameof(words));

            this.blockSize = blockSize;
            this.flags = flags;
            this.words = words;
            positions = new Dictionary<uint, int>[words.Length];
            table = new uint[words.Length * FrameVideoBoludin.TableLength];

            for (int kind = 0; kind < words.Length; kind++)
            {
                uint[] kindWords = words[kind] ?? throw new ArgumentNullException(nameof(words));
                bool isLookback = IsLookback(flags, kind);
                if (kindWords.Length > LongestStoredTable(isLookback))
                    throw new ArgumentException($"A word table holds at most {LongestStoredTable(isLookback)} words, but got {kindWords.Length}.", nameof(words));

                Array.Copy(kindWords, 0, table, kind * FrameVideoBoludin.TableLength + (isLookback ? FrameVideoBoludin.HotWordCount : 0), kindWords.Length);
            }
        }

        /// <summary>Makes BC1 tables from the stored endpoint and selector words.</summary>
        public FrameVideoBoludinTables(int flags, uint[] endpointWords, uint[] selectorWords)
            : this(FrameVideoBoludin.Bc1BlockSize, flags, new[] { endpointWords, selectorWords })
        {
        }

        /// <summary>The word kinds of a block: 2 for BC1, 4 for BC7.</summary>
        public int kindCount => words.Length;

        /// <summary>The bytes the stream file spends on the tables: the flags, then per kind a count and the words.</summary>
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

        /// <summary>The longest stored table a kind can have with or without lookback.</summary>
        public static int LongestStoredTable(bool isLookback)
        {
            return isLookback ? FrameVideoBoludin.TableLength - FrameVideoBoludin.HotWordCount : FrameVideoBoludin.TableLength;
        }

        /// <summary>
        /// Counts the words of every frame and builds the tables that pack the frames smallest.
        /// With <paramref name="allowLookback"/> on BC1, for each word kind it packs the frames with and without lookback and keeps the smaller, tables included.
        /// The tables are the same whatever <paramref name="threadCount"/> is.
        /// </summary>
        /// <param name="frames">Each distinct frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameSizes">Each frame's size in bytes.</param>
        /// <param name="blockCount">The frames' block count.</param>
        /// <param name="blockSize"><see cref="FrameVideoBoludin.Bc1BlockSize"/> or <see cref="FrameVideoBoludin.Bc7BlockSize"/>.</param>
        /// <param name="allowLookback">
        /// True to let a BC1 kind use lookback. Only the scalar decoder reads lookback, so tables built for the vector decoders leave it off.
        /// </param>
        /// <param name="threadCount">The threads that count the words, or 0 for one per core.</param>
        public static FrameVideoBoludinTables Build(IReadOnlyList<byte[]> frames, IReadOnlyList<int> frameSizes, int blockCount, int blockSize, bool allowLookback = false, int threadCount = 0)
        {
            return Build(new FrameVideoBoludinFrames.InMemory(frames, frameSizes), blockCount, blockSize, allowLookback, threadCount);
        }

        /// <summary>Builds the tables as <see cref="Build(IReadOnlyList{byte[]}, IReadOnlyList{int}, int, int, bool, int)"/> does, from frames read in batches.</summary>
        internal static FrameVideoBoludinTables Build(FrameVideoBoludinFrames frames, int blockCount, int blockSize, bool allowLookback, int threadCount)
        {
            if (!FrameVideoBoludin.PacksBlockSize(blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but got {blockSize}.", nameof(blockSize));

            threadCount = FrameVideoBoludinFrames.ThreadsFor(threadCount);
            int[] mapLengths = new int[frames.Count];
            int kindCount = blockSize >> 2;
            bool triesLookback = allowLookback && blockSize == FrameVideoBoludin.Bc1BlockSize;
            int flags = 0;
            uint[][] words = new uint[kindCount][];

            // One kind at a time, so only one kind's counts sit in memory: on a long BC7 video, tens of millions of words.
            for (int kind = 0; kind < kindCount; kind++)
            {
                long[] order = CountWords(frames, mapLengths, kind == 0, blockCount, kind, blockSize, threadCount);

                uint[] plain = PlainTable(order);
                words[kind] = plain;
                if (!triesLookback)
                    continue;

                uint[] lookback = LookbackTable(order);
                long plainSize = 4L * plain.Length + CountDataBytes(frames, mapLengths, kind, blockSize, PositionsOf(plain, false), false, threadCount);
                long lookbackSize = 4L * lookback.Length + CountDataBytes(frames, mapLengths, kind, blockSize, PositionsOf(lookback, true), true, threadCount);

                bool isLookback = lookbackSize < plainSize;
                words[kind] = isLookback ? lookback : plain;
                if (isLookback)
                    flags |= 1 << kind;
            }

            return new FrameVideoBoludinTables(blockSize, flags, words);
        }

        /// <summary>
        /// Returns each table word's position in its kind's decoder table. The first position wins.
        /// Safe from several threads at once: a thread that finds none makes the same positions, and the first one made stays.
        /// </summary>
        internal Dictionary<uint, int> PositionsOf(int kind)
        {
            Dictionary<uint, int> made = Volatile.Read(ref positions[kind]);
            if (made != null)
                return made;

            made = PositionsOf(words[kind], IsLookback(flags, kind));
            return Interlocked.CompareExchange(ref positions[kind], made, null) ?? made;
        }

        static bool IsLookback(int flags, int kind)
        {
            return (flags & (1 << kind)) != 0;
        }

        static Dictionary<uint, int> PositionsOf(uint[] words, bool isLookback)
        {
            int start = isLookback ? FrameVideoBoludin.HotWordCount : 0;
            Dictionary<uint, int> result = new Dictionary<uint, int>(words.Length);

            for (int i = 0; i < words.Length; i++)
            {
                if (!result.ContainsKey(words[i]))
                    result.Add(words[i], start + i);
            }

            return result;
        }

        /// <summary>
        /// The 256 most used words, padded to 256 when more words follow, then the next 65,536 that are used often enough.
        /// <paramref name="order"/> holds the most used words, as <see cref="CountWords"/> returns them.
        /// </summary>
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
                // Padding repeats the first word, so a padded position never wins a word's first position.
                while (table.Count < FrameVideoBoludin.HotWordCount)
                {
                    table.Add(table[0]);
                }

                table.AddRange(warm);
            }

            return table.ToArray();
        }

        /// <summary>The words the plain table holds, without padding, up to 65,536.</summary>
        static uint[] LookbackTable(long[] order)
        {
            List<uint> table = new List<uint>();
            int longest = LongestStoredTable(true);

            for (int i = 0; i < order.Length && i < FrameVideoBoludin.TableLength && table.Count < longest; i++)
            {
                if (i < FrameVideoBoludin.HotWordCount || UsesOf(order[i]) >= MinimumUses)
                    table.Add(WordOf(order[i]));
            }

            return table.ToArray();
        }

        /// <summary>
        /// One 64-bit key per word, which sorts most used first, then by smaller word, with no dictionary lookup per comparison:
        /// the high half holds the use count inverted, the low half the word. Keys never tie, so the sorted order is the same however the words were counted.
        /// </summary>
        static long KeyOf(uint word, int uses)
        {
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
        /// Which of <paramref name="partCount"/> threads counts <paramref name="word"/>. A multiplicative hash spreads the words evenly,
        /// and every word belongs to exactly one thread, so the threads' counts never overlap.
        /// </summary>
        static int PartOf(uint word, int partCount)
        {
            return (int)(((ulong)(word * 2654435761u) * (ulong)partCount) >> 32);
        }

        /// <summary>
        /// Counts each word's uses of kind <paramref name="kind"/> over all frames, and returns the keys of the
        /// <see cref="FrameVideoBoludin.TableLength"/> most used words, most used first, ties by smaller word. The tables read no further.
        /// </summary>
        /// <remarks>
        /// Each thread counts its own share of the words, picked by <see cref="PartOf"/>, over every frame, and keeps its most used ones.
        /// The most used of all are among those, so the result is the same for any thread count.
        /// </remarks>
        /// <param name="readsMapLengths">True to fill <paramref name="mapLengths"/> with each frame's block map length first.</param>
        static long[] CountWords(FrameVideoBoludinFrames frames, int[] mapLengths, bool readsMapLengths, int blockCount, int kind, int blockSize, int threadCount)
        {
            Dictionary<uint, int>[] uses = new Dictionary<uint, int>[threadCount];
            for (int part = 0; part < threadCount; part++)
            {
                uses[part] = new Dictionary<uint, int>();
            }

            ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = threadCount };
            frames.ForEachBatch(threadCount, (first, batch) =>
            {
                if (readsMapLengths)
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        mapLengths[first + i] = FrameVideoBlockMap.Read(batch[i], frames.FrameSize(first + i), blockCount, null);
                    }
                }

                Parallel.For(0, threadCount, options, part =>
                {
                    Dictionary<uint, int> partUses = uses[part];

                    for (int i = 0; i < batch.Count; i++)
                    {
                        byte[] frame = batch[i];
                        int frameSize = frames.FrameSize(first + i);
                        uint previous = 0;

                        for (int offset = mapLengths[first + i] + 4 * kind; offset < frameSize; offset += blockSize)
                        {
                            uint word = BitConverter.ToUInt32(frame, offset);

                            // A use is a word that differs from the word before it, because code 0 covers a repeat.
                            if (word != previous && PartOf(word, threadCount) == part)
                            {
                                partUses.TryGetValue(word, out int count);
                                partUses[word] = count + 1;
                            }

                            previous = word;
                        }
                    }
                });
            });

            long[][] partOrders = new long[threadCount][];
            Parallel.For(0, threadCount, options, part =>
            {
                long[] keys = new long[uses[part].Count];
                int next = 0;
                foreach (KeyValuePair<uint, int> use in uses[part])
                {
                    keys[next++] = KeyOf(use.Key, use.Value);
                }

                uses[part] = null;
                Array.Sort(keys);
                partOrders[part] = keys;
            });

            // Each thread's keys are sorted, so the most used of all come from merging their fronts.
            int wordCount = 0;
            foreach (long[] keys in partOrders)
            {
                wordCount += keys.Length;
            }

            long[] best = new long[Math.Min(wordCount, FrameVideoBoludin.TableLength)];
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

        static long CountDataBytes(FrameVideoBoludinFrames frames, int[] mapLengths, int kind, int blockSize, Dictionary<uint, int> tablePositions, bool isLookback, int threadCount)
        {
            long total = 0;

            frames.ForEachBatch(threadCount, (first, batch) =>
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    byte[] frame = batch[i];
                    int frameSize = frames.FrameSize(first + i);
                    FrameVideoBoludin.BoludinEncoder coder = new FrameVideoBoludin.BoludinEncoder(tablePositions, isLookback);
                    int cursor = 0;
                    int block = 0;

                    for (int offset = mapLengths[first + i] + 4 * kind; offset < frameSize; offset += blockSize)
                    {
                        coder.Code(BitConverter.ToUInt32(frame, offset), block, null, ref cursor);
                        block++;
                    }

                    total += cursor;
                }
            });

            return total;
        }
    }
}
