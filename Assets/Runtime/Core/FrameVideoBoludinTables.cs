using System;
using System.Collections.Generic;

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
        /// </summary>
        /// <param name="frames">Each distinct frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameSizes">Each frame's size in bytes.</param>
        /// <param name="blockCount">The frames' block count.</param>
        /// <param name="blockSize"><see cref="FrameVideoBoludin.Bc1BlockSize"/> or <see cref="FrameVideoBoludin.Bc7BlockSize"/>.</param>
        /// <param name="allowLookback">
        /// True to let a BC1 kind use lookback. Only the scalar decoder reads lookback, so tables built for the vector decoders leave it off.
        /// </param>
        public static FrameVideoBoludinTables Build(IReadOnlyList<byte[]> frames, IReadOnlyList<int> frameSizes, int blockCount, int blockSize, bool allowLookback = false)
        {
            if (!FrameVideoBoludin.PacksBlockSize(blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but got {blockSize}.", nameof(blockSize));

            int[] mapLengths = new int[frames.Count];
            for (int i = 0; i < frames.Count; i++)
            {
                mapLengths[i] = FrameVideoBlockMap.Read(frames[i], frameSizes[i], blockCount, null);
            }

            int kindCount = blockSize >> 2;
            bool triesLookback = allowLookback && blockSize == FrameVideoBoludin.Bc1BlockSize;
            int flags = 0;
            uint[][] words = new uint[kindCount][];

            for (int kind = 0; kind < kindCount; kind++)
            {
                List<uint> order = CountWords(frames, frameSizes, mapLengths, kind, blockSize, out Dictionary<uint, int> uses);

                uint[] plain = PlainTable(order, uses);
                words[kind] = plain;
                if (!triesLookback)
                    continue;

                uint[] lookback = LookbackTable(order, uses);
                long plainSize = 4L * plain.Length + CountDataBytes(frames, frameSizes, mapLengths, kind, blockSize, PositionsOf(plain, false), false);
                long lookbackSize = 4L * lookback.Length + CountDataBytes(frames, frameSizes, mapLengths, kind, blockSize, PositionsOf(lookback, true), true);

                bool isLookback = lookbackSize < plainSize;
                words[kind] = isLookback ? lookback : plain;
                if (isLookback)
                    flags |= 1 << kind;
            }

            return new FrameVideoBoludinTables(blockSize, flags, words);
        }

        /// <summary>Returns each table word's position in its kind's decoder table. The first position wins.</summary>
        internal Dictionary<uint, int> PositionsOf(int kind)
        {
            if (positions[kind] == null)
                positions[kind] = PositionsOf(words[kind], IsLookback(flags, kind));

            return positions[kind];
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

        /// <summary>The 256 most used words, padded to 256 when more words follow, then the next 65,536 that are used often enough.</summary>
        static uint[] PlainTable(List<uint> order, Dictionary<uint, int> uses)
        {
            List<uint> table = new List<uint>();
            int hot = Math.Min(order.Count, FrameVideoBoludin.HotWordCount);
            for (int i = 0; i < hot; i++)
            {
                table.Add(order[i]);
            }

            int warmEnd = Math.Min(order.Count, FrameVideoBoludin.TableLength);
            List<uint> warm = new List<uint>();
            for (int i = hot; i < warmEnd; i++)
            {
                if (uses[order[i]] >= MinimumUses)
                    warm.Add(order[i]);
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
        static uint[] LookbackTable(List<uint> order, Dictionary<uint, int> uses)
        {
            List<uint> table = new List<uint>();
            int longest = LongestStoredTable(true);

            for (int i = 0; i < order.Count && i < FrameVideoBoludin.TableLength && table.Count < longest; i++)
            {
                if (i < FrameVideoBoludin.HotWordCount || uses[order[i]] >= MinimumUses)
                    table.Add(order[i]);
            }

            return table.ToArray();
        }

        /// <summary>Counts each word's uses over all frames, and returns the words most used first, ties by smaller word.</summary>
        static List<uint> CountWords(IReadOnlyList<byte[]> frames, IReadOnlyList<int> frameSizes, int[] mapLengths, int kind, int blockSize, out Dictionary<uint, int> uses)
        {
            uses = new Dictionary<uint, int>();

            for (int f = 0; f < frames.Count; f++)
            {
                byte[] frame = frames[f];
                uint previous = 0;

                for (int offset = mapLengths[f] + 4 * kind; offset < frameSizes[f]; offset += blockSize)
                {
                    uint word = BitConverter.ToUInt32(frame, offset);
                    if (word != previous)
                    {
                        uses.TryGetValue(word, out int count);
                        uses[word] = count + 1;
                    }

                    previous = word;
                }
            }

            // One 64-bit key per word sorts most used first, then by smaller word, with no dictionary lookup per comparison:
            // the high half holds the count inverted, the low half the word.
            long[] keys = new long[uses.Count];
            int next = 0;
            foreach (KeyValuePair<uint, int> use in uses)
            {
                keys[next++] = ((long)(int.MaxValue - use.Value) << 32) | use.Key;
            }

            Array.Sort(keys);

            List<uint> order = new List<uint>(keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                order.Add((uint)keys[i]);
            }

            return order;
        }

        static long CountDataBytes(IReadOnlyList<byte[]> frames, IReadOnlyList<int> frameSizes, int[] mapLengths, int kind, int blockSize, Dictionary<uint, int> tablePositions, bool isLookback)
        {
            long total = 0;

            for (int f = 0; f < frames.Count; f++)
            {
                byte[] frame = frames[f];
                FrameVideoBoludin.BoludinEncoder coder = new FrameVideoBoludin.BoludinEncoder(tablePositions, isLookback);
                int cursor = 0;
                int block = 0;

                for (int offset = mapLengths[f] + 4 * kind; offset < frameSizes[f]; offset += blockSize)
                {
                    coder.Code(BitConverter.ToUInt32(frame, offset), block, null, ref cursor);
                    block++;
                }

                total += cursor;
            }

            return total;
        }
    }
}
