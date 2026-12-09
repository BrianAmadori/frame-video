using System;
using System.Runtime.InteropServices;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Decodes one LZ4 block: the block format, with no frame header and no size prefix.
    /// </summary>
    /// <remarks>
    /// A block is a list of sequences. Each starts with a token byte: its high nibble is the literal count, its low nibble the match length minus 4.
    /// A nibble of 15 continues in extra bytes, where each 255 continues and any other byte ends. The literals follow, then a 2-byte little-endian
    /// offset back into the output, then the match's extra length bytes. The last sequence holds literals only.
    /// The decoder uses pointers and no managed objects, so Burst compiles it when a Burst-compiled method calls it, as
    /// <c>FrameVideoFrameUnpacker</c> does.
    /// Given <see cref="Slack"/> spare bytes past the frame, it copies in whole 8-, 16- and 32-byte moves that may run past a sequence's end,
    /// into bytes a later sequence overwrites. That avoids a branch on every byte of every length, and makes it about 4 times faster on BC1 frames.
    /// The copies are written into the loop, not into helper methods, because Mono's JIT doesn't inline the helpers.
    /// </remarks>
    public static unsafe class FrameVideoLz4Decoder
    {
        /// <summary>The spare bytes past the frame a destination needs for the fast copies.</summary>
        public const int Slack = 32;

        const int MinMatch = 4;

        /// <summary>The longest literal run or match the decoder accepts, a billion bytes, so a damaged length can't overflow.</summary>
        const int MaxLength = 1 << 30;

        /// <summary>16 bytes, copied as one move.</summary>
        [StructLayout(LayoutKind.Sequential, Size = 16)]
        struct Bytes16
        {
            public ulong low;
            public ulong high;
        }

        /// <summary>32 bytes, copied as one move where the CPU target has 32-byte registers, else as two 16-byte moves.</summary>
        [StructLayout(LayoutKind.Sequential, Size = 32)]
        struct Bytes32
        {
            public Bytes16 low;
            public Bytes16 high;
        }

        /// <summary>
        /// Decodes <paramref name="sourceLength"/> bytes of one LZ4 block into <paramref name="destination"/>, copying exactly.
        /// Returns the bytes written, or -1 when the block is malformed or doesn't fit <paramref name="destinationLength"/>.
        /// Never reads past the source or writes past <paramref name="destinationLength"/>, whatever the bytes.
        /// </summary>
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength)
        {
            return Decode(source, sourceLength, destination, destinationLength, destinationLength);
        }

        /// <summary>
        /// Decodes <paramref name="sourceLength"/> bytes of one LZ4 block into <paramref name="destination"/>.
        /// Returns the bytes written, or -1 when the block is malformed or doesn't fit <paramref name="destinationLength"/>.
        /// When <paramref name="destinationCapacity"/> is at least <see cref="Slack"/> bytes past <paramref name="destinationLength"/>, it copies
        /// in whole moves, and the bytes from <paramref name="destinationLength"/> to <paramref name="destinationCapacity"/> are left undefined.
        /// Never reads past the source or writes past <paramref name="destinationCapacity"/>, whatever the bytes.
        /// </summary>
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity)
        {
            if (sourceLength <= 0 || destinationLength < 0 || destinationCapacity < destinationLength)
                return -1;

            bool hasSlack = destinationCapacity - destinationLength >= Slack;

            byte* input = source;
            byte* inputEnd = source + sourceLength;
            byte* output = destination;
            byte* outputEnd = destination + destinationLength;

            while (input < inputEnd)
            {
                int token = *input++;
                int literalLength = token >> 4;
                int matchNibble = token & 15;

                // The common short sequence: under 15 literals and a match of under 19 bytes, with room to copy 16 literal bytes
                // and read the 2 offset bytes after them. 16 literal bytes go in one move, and the literals can't be the block's
                // last sequence, which ends exactly at the source's end.
                bool isShort = hasSlack && literalLength < 15 && matchNibble < 15 && inputEnd - input >= 16 + 2 && literalLength <= outputEnd - output;
                if (isShort)
                {
                    *(Bytes16*)output = *(Bytes16*)input;
                    input += literalLength;
                    output += literalLength;

                    // A match at offset 8 or more copies its up to 18 bytes in 24 bytes of moves, as liblz4's shortcut does. Each move
                    // reads bytes at least 8 back, which the moves before it already wrote, so a match that overlaps itself stays correct.
                    int shortOffset = input[0] | (input[1] << 8);
                    int shortLength = matchNibble + MinMatch;
                    bool isShortMatch = shortOffset >= 8 && shortOffset <= output - destination && shortLength <= outputEnd - output;
                    if (isShortMatch)
                    {
                        input += 2;
                        byte* from = output - shortOffset;
                        if (shortOffset >= 16)
                        {
                            *(Bytes16*)output = *(Bytes16*)from;
                        }
                        else
                        {
                            *(ulong*)output = *(ulong*)from;
                            *(ulong*)(output + 8) = *(ulong*)(from + 8);
                        }

                        *(ulong*)(output + 16) = *(ulong*)(from + 16);
                        output += shortLength;
                        continue;
                    }
                }
                else
                {
                    if (literalLength == 15)
                    {
                        int extra;
                        do
                        {
                            if (input >= inputEnd)
                                return -1;

                            extra = *input++;
                            literalLength += extra;
                            if (literalLength > MaxLength)
                                return -1;
                        }
                        while (extra == 255);
                    }

                    if (literalLength > inputEnd - input || literalLength > outputEnd - output)
                        return -1;

                    // Whole moves read up to 31 bytes past the literals, which the source must still hold, and write up to 31 past
                    // them, into the slack at worst.
                    if (hasSlack && inputEnd - input >= literalLength + 32)
                    {
                        byte* from = input;
                        byte* to = output;
                        byte* end = output + literalLength;
                        do
                        {
                            *(Bytes32*)to = *(Bytes32*)from;
                            to += 32;
                            from += 32;
                        }
                        while (to < end);
                    }
                    else if (hasSlack && inputEnd - input >= literalLength + 16)
                    {
                        byte* from = input;
                        byte* to = output;
                        byte* end = output + literalLength;
                        do
                        {
                            *(Bytes16*)to = *(Bytes16*)from;
                            to += 16;
                            from += 16;
                        }
                        while (to < end);
                    }
                    else
                    {
                        Copy(input, output, literalLength);
                    }

                    input += literalLength;
                    output += literalLength;

                    // The last sequence holds literals only, so the block ends here.
                    if (input == inputEnd)
                        return (int)(output - destination);
                }

                if (inputEnd - input < 2)
                    return -1;

                int offset = input[0] | (input[1] << 8);
                input += 2;
                if (offset == 0 || offset > output - destination)
                    return -1;

                int matchLength = matchNibble;
                if (matchLength == 15)
                {
                    int extra;
                    do
                    {
                        if (input >= inputEnd)
                            return -1;

                        extra = *input++;
                        matchLength += extra;
                        if (matchLength > MaxLength)
                            return -1;
                    }
                    while (extra == 255);
                }

                matchLength += MinMatch;
                if (matchLength > outputEnd - output)
                    return -1;

                byte* match = output - offset;
                byte* matchEnd = output + matchLength;

                if (!hasSlack)
                {
                    if (offset >= matchLength)
                    {
                        Copy(match, output, matchLength);
                    }
                    else
                    {
                        // A match that overlaps the bytes it writes copies one byte at a time.
                        for (int i = 0; i < matchLength; i++)
                        {
                            output[i] = match[i];
                        }
                    }
                }
                else if (offset >= 16)
                {
                    // Each 16-byte read lies wholly before the write it feeds, so a match that overlaps itself stays correct.
                    // The last move writes up to 15 bytes past the match, into the slack at worst.
                    byte* to = output;
                    do
                    {
                        *(Bytes16*)to = *(Bytes16*)match;
                        to += 16;
                        match += 16;
                    }
                    while (to < matchEnd);
                }
                else if (offset >= 8)
                {
                    byte* to = output;
                    do
                    {
                        *(ulong*)to = *(ulong*)match;
                        to += 8;
                        match += 8;
                    }
                    while (to < matchEnd);
                }
                else
                {
                    // An offset of 1 to 7 repeats a pattern of that many bytes. The first 8 bytes go one at a time. From there the
                    // bytes a whole number of patterns back, at least 8, are the same bytes, so 8-byte moves can copy from them.
                    for (int i = 0; i < 8; i++)
                    {
                        output[i] = match[i];
                    }

                    int period = offset * ((8 + offset - 1) / offset);
                    byte* to = output + 8;
                    byte* from = to - period;
                    while (to < matchEnd)
                    {
                        *(ulong*)to = *(ulong*)from;
                        to += 8;
                        from += 8;
                    }
                }

                output = matchEnd;
            }

            // A block whose last sequence ends with a match is malformed.
            return -1;
        }

        /// <summary>
        /// Decodes <paramref name="sourceLength"/> bytes of one LZ4 block from <paramref name="source"/> into the first
        /// <paramref name="destinationLength"/> bytes of <paramref name="destination"/>, copying exactly, as the pointer overload does.
        /// </summary>
        public static int Decode(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            return Decode(source, sourceLength, destination, destinationLength, destinationLength);
        }

        /// <summary>
        /// Decodes <paramref name="sourceLength"/> bytes of one LZ4 block from <paramref name="source"/> into <paramref name="destination"/>,
        /// using up to <paramref name="destinationCapacity"/> bytes of it, as the pointer overload does.
        /// </summary>
        public static int Decode(byte[] source, int sourceLength, byte[] destination, int destinationLength, int destinationCapacity)
        {
            bool fitsArrays = sourceLength >= 0 && sourceLength <= source.Length && destinationLength >= 0 && destinationCapacity >= destinationLength
                              && destinationCapacity <= destination.Length;
            if (!fitsArrays)
                throw new ArgumentException($"A source length of {sourceLength}, a destination length of {destinationLength} or a capacity of {destinationCapacity} doesn't fit its array.");

            if (sourceLength == 0)
                return -1;

            fixed (byte* from = source)
            {
                fixed (byte* to = destination)
                {
                    return Decode(from, sourceLength, to, destinationLength, destinationCapacity);
                }
            }
        }

        /// <summary>
        /// Copies <paramref name="count"/> bytes forward, 8 at a time while at least 8 remain, then one at a time.
        /// Never touches a byte past <paramref name="count"/>. The two ranges must not overlap.
        /// </summary>
        static void Copy(byte* from, byte* to, int count)
        {
            int i = 0;

            for (; i + 8 <= count; i += 8)
            {
                *(ulong*)(to + i) = *(ulong*)(from + i);
            }

            for (; i < count; i++)
            {
                to[i] = from[i];
            }
        }
    }
}
