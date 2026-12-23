using System;

namespace Brian.FrameVideo
{
    /// <summary>Packs and unpacks frames with Boludin, the package's lossless compressor for BC1 and BC7 blocks.</summary>
    /// <remarks>
    /// A block splits into 4-byte words. A BC1 block has two, an endpoint word then a selector word. A BC7 block has four, one per 32-bit position.
    /// The place of a word in its block is its word kind. Each kind has one table for the whole video, in <see cref="FrameVideoBoludinTables"/>.
    /// Every word of a frame's stored blocks gets a 2-bit code:
    /// <list type="bullet">
    /// <item>0: the word of the same kind in the stored block before, with no data bytes. For the frame's first stored block, that word is 0.</item>
    /// <item>1: one data byte, a position in the table's 256 most used words.</item>
    /// <item>2: two data bytes, a position in the rest of the table, counted from the first word after those 256.</item>
    /// <item>3: four data bytes, the word itself.</item>
    /// </list>
    /// A packed frame holds the frame's block map as it is, then the codes, then the data bytes.
    /// The codes run in word order, four to a byte, from the byte's low bits up. One code byte covers two BC1 blocks or one BC7 block.
    /// Unused codes in the last byte are 0. The data bytes run in word order too, and the low byte of each value goes first.
    /// The decoders use pointers and don't touch managed objects, so Burst compiles them when a Burst-compiled method calls them.
    /// Their loops don't branch on a code, so mixed codes cost the same as uniform ones.
    /// </remarks>
    public static unsafe class FrameVideoBoludin
    {
        /// <summary>The spare bytes that a decoder needs after a packed frame.</summary>
        /// <remarks>
        /// The scalar decoder reads 4 bytes for every word, whatever its code. The vector decoders read 16 bytes for every code byte.
        /// </remarks>
        public const int Slack = 16;

        /// <summary>The words in a kind's decoder table, enough for every 1-byte and 2-byte position.</summary>
        public const int TableLength = HotWordCount + 65536;

        /// <summary>How many words a 1-byte position can reach.</summary>
        public const int HotWordCount = 256;

        /// <summary>The bytes of a BC1 block, which has two words.</summary>
        public const int Bc1BlockSize = 8;

        /// <summary>The bytes of a BC7 block, which has four words.</summary>
        public const int Bc7BlockSize = 16;

        /// <summary>Returns true for a block size that Boludin packs.</summary>
        public static bool PacksBlockSize(int blockSize)
        {
            return blockSize == Bc1BlockSize || blockSize == Bc7BlockSize;
        }

        /// <summary>Returns how many code bytes a frame's stored blocks take, at four codes to a byte.</summary>
        public static int CodeLength(int storedCount, int blockSize)
        {
            return (int)(((long)storedCount * (blockSize >> 2) + 3) >> 2);
        }

        /// <summary>
        /// Unpacks one packed frame. Returns <paramref name="frameSize"/>, or -1 when the packed frame is damaged or doesn't fit.
        /// </summary>
        /// <remarks>
        /// Never reads past <paramref name="sourceLength"/> plus <see cref="Slack"/> bytes or outside the tables, and never writes past
        /// <paramref name="frameSize"/>, even when the packed frame is damaged.
        /// </remarks>
        /// <param name="source">The packed frame. The <see cref="Slack"/> bytes after it must be readable.</param>
        /// <param name="sourceLength">The packed frame's size in bytes, without the slack.</param>
        /// <param name="destination">Receives the frame. Must hold <paramref name="frameSize"/> bytes.</param>
        /// <param name="frameSize">The frame's unpacked size: its block map plus its stored blocks.</param>
        /// <param name="blockCount">The frame's block count. The block map's runs must add up to it.</param>
        /// <param name="blockSize"><see cref="Bc1BlockSize"/> or <see cref="Bc7BlockSize"/>.</param>
        /// <param name="tables">The decoder tables, laid out like <see cref="FrameVideoBoludinTables.table"/>.</param>
        public static int Decode(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables)
        {
            int mapLength = PrepareFrame(source, sourceLength, destination, frameSize, blockCount, blockSize, out int storedCount);
            if (mapLength < 0)
                return -1;

            byte* codes = source + mapLength;
            byte* data = codes + CodeLength(storedCount, blockSize);
            uint* words = (uint*)(destination + mapLength);

            if (blockSize == Bc7BlockSize)
                DecodeBc7Blocks(codes, data, words, 0, storedCount, tables, 0, 0, 0, 0);
            else
                DecodeBc1Blocks(codes, data, words, 0, storedCount, tables, 0, 0);

            return frameSize;
        }

        /// <summary>
        /// Checks a packed frame and copies its block map. Returns the map's length, or -1 when the frame is damaged or doesn't fit.
        /// </summary>
        /// <remarks>
        /// Call it before a decode loop, because the loops don't check any bounds.
        /// The codes of a frame that passes take exactly the data bytes that follow them.
        /// </remarks>
        /// <param name="source">The packed frame.</param>
        /// <param name="sourceLength">The packed frame's size in bytes, without the slack.</param>
        /// <param name="destination">Receives the block map.</param>
        /// <param name="frameSize">The frame's unpacked size.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="blockSize"><see cref="Bc1BlockSize"/> or <see cref="Bc7BlockSize"/>.</param>
        /// <param name="storedCount">Receives how many stored blocks the frame has.</param>
        public static int PrepareFrame(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, out int storedCount)
        {
            storedCount = 0;
            if (sourceLength <= 0 || frameSize <= 0 || blockCount <= 0 || !PacksBlockSize(blockSize))
                return -1;

            int mapLength = ReadMapLength(source, sourceLength, blockCount, out storedCount);
            bool fitsFrame = mapLength > 0 && mapLength + (long)storedCount * blockSize == frameSize;
            if (!fitsFrame)
                return -1;

            int codeLength = CodeLength(storedCount, blockSize);
            long dataLength = (long)sourceLength - mapLength - codeLength;
            if (dataLength < 0)
                return -1;

            byte* codes = source + mapLength;

            // Check the data length once here, because the decode loops don't check any bounds.
            if (CountDataBytes(codes, codeLength) != dataLength)
                return -1;

            // The codes that the last byte doesn't use must be 0.
            int usedCodes = (int)(((long)storedCount * (blockSize >> 2)) & 3);
            bool hasCleanLastByte = usedCodes == 0 || (codes[codeLength - 1] >> (2 * usedCodes)) == 0;
            if (!hasCleanLastByte)
                return -1;

            for (int i = 0; i < mapLength; i++)
            {
                destination[i] = source[i];
            }

            return mapLength;
        }

        /// <summary>Unpacks a range of BC1 blocks, without checking any bounds.</summary>
        /// <param name="codes">The frame's first code byte.</param>
        /// <param name="data">The first data byte of <paramref name="firstBlock"/>.</param>
        /// <param name="words">The start of the frame's stored blocks as 32-bit words. Receives the unpacked blocks.</param>
        /// <param name="firstBlock">The first stored block to unpack.</param>
        /// <param name="endBlock">The stored block after the last one to unpack.</param>
        /// <param name="tables">The two decoder tables, endpoints first, <see cref="TableLength"/> words each.</param>
        /// <param name="endpoints">The endpoint word of the block before, or 0 for the frame's first block.</param>
        /// <param name="selectors">The selector word of the block before, or 0 for the frame's first block.</param>
        /// <remarks>
        /// The frame must pass <see cref="PrepareFrame"/> first.
        /// The steps are written out for each word, because Mono's JIT doesn't inline helpers.
        /// </remarks>
        public static void DecodeBc1Blocks(byte* codes, byte* data, uint* words, int firstBlock, int endBlock, uint* tables, uint endpoints, uint selectors)
        {
            uint* endpointTable = tables;
            uint* selectorTable = tables + TableLength;

            for (int block = firstBlock; block < endBlock; block++)
            {
                uint blockCodes = (uint)codes[block >> 1] >> ((block & 1) << 2);

                uint code = blockCodes & 3;
                uint raw = *(uint*)data;
                // Codes 0 to 3 take 0, 1, 2 and 4 data bytes.
                uint length = code + (code & (code >> 1));
                // Keep 2 bytes at most to stay in the table. Code 3 keeps none, because C# ignores a shift by 32.
                uint position = (raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7);
                // Codes 2 and 3 skip the first 256 words. The raw word replaces code 3's below.
                uint word = endpointTable[position];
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
                isRaw = 0u - ((code + 1) >> 2);
                isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                selectors = (word & ~isPrevious) | (selectors & isPrevious);
                data += length;

                *(ulong*)(words + (block << 1)) = endpoints | ((ulong)selectors << 32);
            }
        }

        /// <summary>Unpacks a range of BC7 blocks, without checking any bounds.</summary>
        /// <remarks>The frame must pass <see cref="PrepareFrame"/> first.</remarks>
        /// <param name="codes">The frame's first code byte.</param>
        /// <param name="data">The first data byte of <paramref name="firstBlock"/>.</param>
        /// <param name="words">The start of the frame's stored blocks as 32-bit words. Receives the unpacked blocks.</param>
        /// <param name="firstBlock">The first stored block to unpack.</param>
        /// <param name="endBlock">The stored block after the last one to unpack.</param>
        /// <param name="tables">The four decoder tables, kind 0 first, <see cref="TableLength"/> words each.</param>
        /// <param name="word0">The first word of the block before, or 0 for the frame's first block. The others are its next three words.</param>
        public static void DecodeBc7Blocks(byte* codes, byte* data, uint* words, int firstBlock, int endBlock, uint* tables, uint word0, uint word1, uint word2, uint word3)
        {
            uint* table1 = tables + TableLength;
            uint* table2 = tables + 2 * TableLength;
            uint* table3 = tables + 3 * TableLength;

            for (int block = firstBlock; block < endBlock; block++)
            {
                uint blockCodes = codes[block];

                // The same steps as in DecodeBc1Blocks, written out for each word.
                uint code = blockCodes & 3;
                uint raw = *(uint*)data;
                uint length = code + (code & (code >> 1));
                uint word = tables[(raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7)];
                uint isRaw = 0u - ((code + 1) >> 2);
                uint isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                word0 = (word & ~isPrevious) | (word0 & isPrevious);
                data += length;

                code = (blockCodes >> 2) & 3;
                raw = *(uint*)data;
                length = code + (code & (code >> 1));
                word = table1[(raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7)];
                isRaw = 0u - ((code + 1) >> 2);
                isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                word1 = (word & ~isPrevious) | (word1 & isPrevious);
                data += length;

                code = (blockCodes >> 4) & 3;
                raw = *(uint*)data;
                length = code + (code & (code >> 1));
                word = table2[(raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7)];
                isRaw = 0u - ((code + 1) >> 2);
                isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                word2 = (word & ~isPrevious) | (word2 & isPrevious);
                data += length;

                code = blockCodes >> 6;
                raw = *(uint*)data;
                length = code + (code & (code >> 1));
                word = table3[(raw & ((1u << (int)(length << 3)) - 1)) + ((code & 2) << 7)];
                isRaw = 0u - ((code + 1) >> 2);
                isPrevious = 0u - ((code - 1) >> 31);
                word = (word & ~isRaw) | (raw & isRaw);
                word3 = (word & ~isPrevious) | (word3 & isPrevious);
                data += length;

                uint* block4 = words + (block << 2);
                *(ulong*)block4 = word0 | ((ulong)word1 << 32);
                *(ulong*)(block4 + 2) = word2 | ((ulong)word3 << 32);
            }
        }

        /// <summary>Returns how many data bytes the codes take.</summary>
        static long CountDataBytes(byte* codes, int codeLength)
        {
            long total = 0;
            int i = 0;

            // Add the values of 16 codes at a time, plus one for each code 3.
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

        /// <summary>Returns the length of a frame's block map, or -1 when it is damaged. Also counts the stored blocks.</summary>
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

        /// <summary>Unpacks one packed frame like the pointer overload, but from managed arrays.</summary>
        /// <param name="source">The packed frame, with at least <see cref="Slack"/> spare bytes after it.</param>
        /// <param name="sourceLength">The packed frame's size in bytes, without the slack.</param>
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
            fixed (uint* table = tables.table)
            {
                return Decode(from, sourceLength, to, frameSize, blockCount, tables.blockSize, table);
            }
        }

        /// <summary>Packs one frame with <paramref name="tables"/>. Returns the packed size in bytes.</summary>
        /// <param name="frame">The frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameSize">The frame's size in bytes.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="tables">The video's tables, from <see cref="FrameVideoBoludinTables.Build"/>. Their block size must be the frame's.</param>
        /// <param name="destination">Receives the packed frame. A larger array replaces it when the largest possible result doesn't fit.</param>
        public static int Encode(byte[] frame, int frameSize, int blockCount, FrameVideoBoludinTables tables, ref byte[] destination)
        {
            return Encode(frame, frameSize, blockCount, tables, ref destination, null);
        }

        /// <summary>Packs one frame with the loop of <paramref name="kernels"/>. The packed bytes don't depend on it.</summary>
        /// <param name="kernels">The loops to run, or null for the managed ones.</param>
        public static int Encode(byte[] frame, int frameSize, int blockCount, FrameVideoBoludinTables tables, ref byte[] destination, FrameVideoBoludinKernels kernels)
        {
            int blockSize = tables.blockSize;
            int kindCount = tables.kindCount;
            int mapLength = FrameVideoBlockMap.Read(frame, frameSize, blockCount, null);
            int storedCount = (frameSize - mapLength) / blockSize;
            if (mapLength + storedCount * blockSize != frameSize)
                throw new ArgumentException($"The frame's {frameSize - mapLength} bytes after its block map aren't whole {blockSize}-byte blocks.", nameof(frame));

            int codeLength = CodeLength(storedCount, blockSize);
            int largest = mapLength + codeLength + storedCount * blockSize;
            if (destination == null || destination.Length < largest)
                destination = new byte[largest];

            Buffer.BlockCopy(frame, 0, destination, 0, mapLength);
            Array.Clear(destination, mapLength, codeLength);

            FrameVideoBoludinTables.KernelPositions positions = tables.kernelPositions;
            kernels = kernels ?? FrameVideoBoludinKernels.Managed;
            fixed (byte* source = frame)
            fixed (byte* packed = destination)
            fixed (uint* positionWords = positions.words)
            fixed (int* positionValues = positions.values)
            {
                return kernels.encodeWords((uint*)(source + mapLength), storedCount, kindCount, packed + mapLength, packed, mapLength + codeLength,
                    positionWords, positionValues, positions.mask);
            }
        }
    }
}
