using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Boludin, the package's lossless compressor for BC1 frames: per-video word tables with a 2-bit code per word. Packs a frame and unpacks it.
    /// </summary>
    /// <remarks>
    /// A BC1 block is two 4-byte words: an endpoint word, then a selector word. Each word kind has its own table for the whole video,
    /// held in <see cref="FrameVideoBoludinTables"/>. Every word in a frame gets a 2-bit code:
    /// <list type="bullet">
    /// <item>0: the previous block's word of the same kind, with no data bytes. Before the frame's first block, that word is 0.</item>
    /// <item>1: one data byte. It is a position in the 256 most used words, or, when the kind uses lookback, it reads the word 2 to 257 blocks back in the same frame.</item>
    /// <item>2: two data bytes, a position in the table's 2-byte part.</item>
    /// <item>3: four data bytes, the word itself.</item>
    /// </list>
    /// A packed frame holds the frame's block map as is, then one code byte per two stored blocks, then the data bytes.
    /// A code byte's low 4 bits belong to the first block of the pair, its high 4 bits to the second. In each 4 bits, the low 2 bits code the endpoint word
    /// and the high 2 bits the selector word. The data bytes run in block order: a block's endpoint data, then its selector data.
    /// The decoder uses pointers and no managed objects, so Burst compiles it when a Burst-compiled method calls it, as
    /// <c>FrameVideoFrameUnpacker</c> does. Its loop has no branch that depends on a code, so mixed codes cost the same as uniform ones.
    /// </remarks>
    public static unsafe class FrameVideoBoludin
    {
        /// <summary>
        /// The spare bytes past a packed frame a decoder needs. The scalar decoder reads 4 bytes for every word, whatever its code,
        /// and the vector decoder reads 16 bytes for every two blocks.
        /// </summary>
        public const int Slack = 16;

        /// <summary>The words in a decoder's table: 256 1-byte positions, then 65,536 2-byte positions, so no position leaves it.</summary>
        public const int TableLength = HotWordCount + 65536;

        /// <summary>The words a 1-byte position reaches.</summary>
        public const int HotWordCount = 256;

        /// <summary>A <see cref="FrameVideoBoludinTables.flags"/> bit: code 1 reads an earlier endpoint word of the frame, instead of the table.</summary>
        public const int EndpointLookback = 1;

        /// <summary>A <see cref="FrameVideoBoludinTables.flags"/> bit: code 1 reads an earlier selector word of the frame, instead of the table.</summary>
        public const int SelectorLookback = 2;

        /// <summary>The block size of BC1, the only format Boludin packs.</summary>
        public const int BlockSize = 8;

        /// <summary>
        /// Unpacks one packed frame into <paramref name="destination"/>: the block map as is, then the 8-byte stored blocks.
        /// Returns the bytes written, which is <paramref name="frameSize"/>, or -1 when the packed frame is damaged or doesn't fit.
        /// Never reads past <paramref name="sourceLength"/> plus <see cref="Slack"/> bytes, writes past <paramref name="frameSize"/>,
        /// or reads outside the tables, whatever the bytes.
        /// </summary>
        /// <param name="source">The packed frame. The <see cref="Slack"/> bytes after it must be readable.</param>
        /// <param name="sourceLength">The packed frame's size, without the slack.</param>
        /// <param name="destination">Receives the frame. Must hold <paramref name="frameSize"/> bytes.</param>
        /// <param name="frameSize">The frame's unpacked size: its block map plus its stored blocks.</param>
        /// <param name="blockCount">The frame's block count, which the block map's runs add up to.</param>
        /// <param name="endpointTable">The endpoint table, <see cref="TableLength"/> words.</param>
        /// <param name="selectorTable">The selector table, <see cref="TableLength"/> words.</param>
        /// <param name="flags"><see cref="EndpointLookback"/> and <see cref="SelectorLookback"/>, as the video's tables set them.</param>
        public static int Decode(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* endpointTable, uint* selectorTable, int flags)
        {
            int mapLength = PrepareFrame(source, sourceLength, destination, frameSize, blockCount, out int storedCount);
            if (mapLength < 0)
                return -1;

            byte* codes = source + mapLength;
            byte* data = codes + ((storedCount + 1) >> 1);
            uint* words = (uint*)(destination + mapLength);

            // Four copies of one loop, so Burst drops the lookback flags from each, and no word pays for a branch on them.
            switch (flags & (EndpointLookback | SelectorLookback))
            {
                case 0:
                    DecodeBlocks(codes, data, words, 0, storedCount, endpointTable, selectorTable, 0, 0, false, false);
                    break;
                case EndpointLookback:
                    DecodeBlocks(codes, data, words, 0, storedCount, endpointTable, selectorTable, 0, 0, true, false);
                    break;
                case SelectorLookback:
                    DecodeBlocks(codes, data, words, 0, storedCount, endpointTable, selectorTable, 0, 0, false, true);
                    break;
                default:
                    DecodeBlocks(codes, data, words, 0, storedCount, endpointTable, selectorTable, 0, 0, true, true);
                    break;
            }

            return frameSize;
        }

        /// <summary>
        /// Checks a packed frame before any decoder reads its codes, copies its block map to <paramref name="destination"/>,
        /// and returns the block map's length, or -1 when the packed frame is damaged or doesn't fit.
        /// A frame that passes can be decoded with no further bounds checks: the data its codes ask for is exactly what follows them.
        /// </summary>
        /// <param name="source">The packed frame.</param>
        /// <param name="sourceLength">The packed frame's size, without the slack.</param>
        /// <param name="destination">Receives the block map.</param>
        /// <param name="frameSize">The frame's unpacked size.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="storedCount">Returns the frame's stored block count.</param>
        public static int PrepareFrame(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, out int storedCount)
        {
            storedCount = 0;
            if (sourceLength <= 0 || frameSize <= 0 || blockCount <= 0)
                return -1;

            int mapLength = ReadMapLength(source, sourceLength, blockCount, out storedCount);
            bool fitsFrame = mapLength > 0 && mapLength + (long)storedCount * BlockSize == frameSize;
            if (!fitsFrame)
                return -1;

            int codeLength = (storedCount + 1) >> 1;
            long dataLength = (long)sourceLength - mapLength - codeLength;
            if (dataLength < 0)
                return -1;

            byte* codes = source + mapLength;

            // The codes decide every word's data length, so checking their total once keeps every read of the loop inside the source.
            if (CountDataBytes(codes, codeLength) != dataLength)
                return -1;

            // An odd count's last code byte has no second block, so its high 4 bits must ask for no data.
            bool hasCleanLastByte = (storedCount & 1) == 0 || (codes[codeLength - 1] >> 4) == 0;
            if (!hasCleanLastByte)
                return -1;

            for (int i = 0; i < mapLength; i++)
            {
                destination[i] = source[i];
            }

            return mapLength;
        }

        /// <summary>
        /// Decodes blocks <paramref name="firstBlock"/> to <paramref name="endBlock"/> of a frame with no lookback, starting from the previous block's words.
        /// A vector decoder calls it for the blocks it leaves.
        /// </summary>
        /// <param name="codes">The frame's first code byte.</param>
        /// <param name="data">The data bytes of <paramref name="firstBlock"/>.</param>
        /// <param name="words">The frame's first stored block, as 32-bit words.</param>
        /// <param name="firstBlock">The first block to decode.</param>
        /// <param name="endBlock">The block after the last one to decode.</param>
        /// <param name="endpointTable">The endpoint table, <see cref="TableLength"/> words.</param>
        /// <param name="selectorTable">The selector table, <see cref="TableLength"/> words.</param>
        /// <param name="endpoints">The endpoint word of the block before <paramref name="firstBlock"/>, or 0.</param>
        /// <param name="selectors">The selector word of the block before <paramref name="firstBlock"/>, or 0.</param>
        public static void DecodeBlocks(byte* codes, byte* data, uint* words, int firstBlock, int endBlock, uint* endpointTable, uint* selectorTable, uint endpoints, uint selectors)
        {
            DecodeBlocks(codes, data, words, firstBlock, endBlock, endpointTable, selectorTable, endpoints, selectors, false, false);
        }

        /// <summary>
        /// Decodes blocks <paramref name="firstBlock"/> to <paramref name="endBlock"/>. The per-word code is written out twice, not in a helper, because Mono's JIT doesn't inline helpers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void DecodeBlocks(byte* codes, byte* data, uint* words, int firstBlock, int endBlock, uint* endpointTable, uint* selectorTable, uint endpoints, uint selectors,
            bool endpointLookback, bool selectorLookback)
        {
            for (int block = firstBlock; block < endBlock; block++)
            {
                uint blockCodes = (uint)codes[block >> 1] >> ((block & 1) << 2);

                // Data length 0, 1, 2 or 4 for codes 0 to 3. A position masks 0, 1 or 2 bytes of the 4 read, so it never leaves the table.
                // C# masks a shift count to 5 bits, so code 3's 32-bit shift gives a mask of 0.
                // Code 2 adds 256 to skip the 1-byte part, and code 3 adds 256 to a position of 0, which the select below replaces.
                uint code = blockCodes & 3;
                uint raw = *(uint*)data;
                uint length = code + (code & (code >> 1));
                uint position = (raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7);
                uint word = endpointTable[position];

                if (endpointLookback)
                {
                    // The encoder only reaches back to blocks it already wrote. A damaged byte at an early block clamps to block 0.
                    int back = block - 2 - (int)(raw & 0xFF);
                    back &= ~(back >> 31);
                    uint isLookback = 0u - (((code ^ 1) - 1) >> 31);
                    word = (word & ~isLookback) | (words[back << 1] & isLookback);
                }

                uint isRaw = 0u - ((code + 1) >> 2);
                uint isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                endpoints = (word & ~isPrevious) | (endpoints & isPrevious);
                data += length;

                code = (blockCodes >> 2) & 3;
                raw = *(uint*)data;
                length = code + (code & (code >> 1));
                position = (raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7);
                word = selectorTable[position];

                if (selectorLookback)
                {
                    int back = block - 2 - (int)(raw & 0xFF);
                    back &= ~(back >> 31);
                    uint isLookback = 0u - (((code ^ 1) - 1) >> 31);
                    word = (word & ~isLookback) | (words[(back << 1) + 1] & isLookback);
                }

                isRaw = 0u - ((code + 1) >> 2);
                isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                selectors = (word & ~isPrevious) | (selectors & isPrevious);
                data += length;

                *(ulong*)(words + (block << 1)) = endpoints | ((ulong)selectors << 32);
            }
        }

        /// <summary>
        /// Returns the data bytes <paramref name="codeLength"/> code bytes ask for. Each 2-bit code c asks for c bytes, plus 1 when c is 3.
        /// </summary>
        static long CountDataBytes(byte* codes, int codeLength)
        {
            long total = 0;
            int i = 0;

            // 16 codes at a time: the sum of the 2-bit values, plus one for every code whose two bits are both set.
            for (; i + 4 <= codeLength; i += 4)
            {
                uint value = *(uint*)(codes + i);
                total += CountBits(value & 0x55555555u) + 2 * CountBits(value & 0xAAAAAAAAu) + CountBits(value & (value >> 1) & 0x55555555u);
            }

            for (; i < codeLength; i++)
            {
                uint value = codes[i];
                total += CountBits(value & 0x55u) + 2 * CountBits(value & 0xAAu) + CountBits(value & (value >> 1) & 0x55u);
            }

            return total;
        }

        static int CountBits(uint value)
        {
            value -= (value >> 1) & 0x55555555u;
            value = (value & 0x33333333u) + ((value >> 2) & 0x33333333u);
            value = (value + (value >> 4)) & 0x0F0F0F0Fu;
            return (int)((value * 0x01010101u) >> 24);
        }

        /// <summary>
        /// Reads the block map at the start of a frame and returns its length, or -1 when it is damaged. Also returns the stored block count.
        /// </summary>
        static int ReadMapLength(byte* source, int sourceLength, int blockCount, out int storedCount)
        {
            storedCount = 0;
            int cursor = 0;
            int block = 0;
            bool runIsStored = false;

            while (block < blockCount)
            {
                int run = 0;
                int shift = 0;
                while (true)
                {
                    if (cursor >= sourceLength || shift > 28)
                        return -1;

                    int current = source[cursor++];
                    run |= (current & 0x7F) << shift;
                    if ((current & 0x80) == 0)
                        break;

                    shift += 7;
                }

                if (run < 0 || run > blockCount - block)
                    return -1;

                if (runIsStored)
                    storedCount += run;

                block += run;
                runIsStored = !runIsStored;
            }

            return cursor;
        }

        /// <summary>
        /// Unpacks one packed frame, as the pointer overload does, from managed arrays.
        /// Returns the bytes written, or -1 when the packed frame is damaged or doesn't fit.
        /// </summary>
        /// <param name="source">The packed frame, followed by at least <see cref="Slack"/> spare bytes.</param>
        /// <param name="sourceLength">The packed frame's size.</param>
        /// <param name="destination">Receives the frame. Must hold <paramref name="frameSize"/> bytes.</param>
        /// <param name="frameSize">The frame's unpacked size.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="tables">The video's tables.</param>
        public static int Decode(byte[] source, int sourceLength, byte[] destination, int frameSize, int blockCount, FrameVideoBoludinTables tables)
        {
            bool fits = sourceLength > 0 && (long)sourceLength + Slack <= source.Length && frameSize > 0 && frameSize <= destination.Length;
            if (!fits)
                return -1;

            fixed (byte* from = source)
            fixed (byte* to = destination)
            fixed (uint* endpointTable = tables.endpointTable)
            fixed (uint* selectorTable = tables.selectorTable)
            {
                return Decode(from, sourceLength, to, frameSize, blockCount, endpointTable, selectorTable, tables.flags);
            }
        }

        /// <summary>
        /// Packs one frame, its block map then its stored BC1 blocks, with <paramref name="tables"/>, and returns the packed size.
        /// </summary>
        /// <param name="frame">The frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameSize">The frame's size in bytes.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="tables">The video's tables, from <see cref="FrameVideoBoludinTables.Build"/>.</param>
        /// <param name="destination">Receives the packed frame. Grows when it is too small.</param>
        public static int Encode(byte[] frame, int frameSize, int blockCount, FrameVideoBoludinTables tables, ref byte[] destination)
        {
            int mapLength = FrameVideoBlockMap.Read(frame, frameSize, blockCount, null);
            int storedCount = (frameSize - mapLength) / BlockSize;
            if (mapLength + storedCount * BlockSize != frameSize)
                throw new ArgumentException($"The frame's {frameSize - mapLength} bytes after its block map aren't whole {BlockSize}-byte blocks.", nameof(frame));

            int codeLength = (storedCount + 1) >> 1;
            int largest = mapLength + codeLength + storedCount * BlockSize;
            if (destination == null || destination.Length < largest)
                destination = new byte[largest];

            Buffer.BlockCopy(frame, 0, destination, 0, mapLength);
            Array.Clear(destination, mapLength, codeLength);

            BoludinEncoder endpoints = new BoludinEncoder(tables.PositionsOf(0), (tables.flags & EndpointLookback) != 0);
            BoludinEncoder selectors = new BoludinEncoder(tables.PositionsOf(1), (tables.flags & SelectorLookback) != 0);
            int cursor = mapLength + codeLength;

            for (int block = 0; block < storedCount; block++)
            {
                int offset = mapLength + block * BlockSize;
                uint endpointWord = BitConverter.ToUInt32(frame, offset);
                uint selectorWord = BitConverter.ToUInt32(frame, offset + 4);

                uint codes = endpoints.Code(endpointWord, block, destination, ref cursor);
                codes |= selectors.Code(selectorWord, block, destination, ref cursor) << 2;
                destination[mapLength + (block >> 1)] |= (byte)(codes << ((block & 1) << 2));
            }

            return cursor;
        }

        /// <summary>Picks each word's code and writes its data bytes, for one word kind of one frame.</summary>
        internal struct BoludinEncoder
        {
            readonly Dictionary<uint, int> positions;
            readonly bool isLookback;
            readonly Dictionary<uint, int> lastBlock;
            uint previous;

            /// <param name="positions">Each table word's position in the decoder's table.</param>
            /// <param name="isLookback">True when code 1 reads an earlier word of the frame instead of the table.</param>
            public BoludinEncoder(Dictionary<uint, int> positions, bool isLookback)
            {
                this.positions = positions;
                this.isLookback = isLookback;
                lastBlock = isLookback ? new Dictionary<uint, int>() : null;
                previous = 0;
            }

            public uint Code(uint word, int block, byte[] destination, ref int cursor)
            {
                uint code;
                int distance = int.MaxValue;
                if (isLookback && lastBlock.TryGetValue(word, out int last))
                    distance = block - last;

                bool hasPosition = positions.TryGetValue(word, out int position);

                uint data;
                if (word == previous)
                {
                    code = 0;
                    data = 0;
                }
                else if (isLookback && distance <= HotWordCount + 1)
                {
                    code = 1;
                    data = (uint)(distance - 2);
                }
                else if (hasPosition && position < HotWordCount)
                {
                    code = 1;
                    data = (uint)position;
                }
                else if (hasPosition)
                {
                    code = 2;
                    data = (uint)(position - HotWordCount);
                }
                else
                {
                    code = 3;
                    data = word;
                }

                // A null destination only counts the bytes, as the table builder does when it compares the lookback choices.
                int length = (int)(code + (code & (code >> 1)));
                for (int i = 0; i < length; i++)
                {
                    if (destination != null)
                        destination[cursor] = (byte)(data >> (8 * i));

                    cursor++;
                }

                if (isLookback)
                    lastBlock[word] = block;

                previous = word;
                return code;
            }
        }
    }
}
