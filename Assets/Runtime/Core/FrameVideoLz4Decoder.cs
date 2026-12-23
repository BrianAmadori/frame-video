using System;
using System.Runtime.InteropServices;

namespace Brian.FrameVideo
{
    /// <summary>Unpacks one raw LZ4 block, without an LZ4 frame header or a size prefix.</summary>
    /// <remarks>
    /// An LZ4 block is a list of sequences. Each one starts with a token byte. Its high nibble is the literal count,
    /// and its low nibble is the match length minus 4. A nibble of 15 continues in extra bytes, up to the first one that isn't 255.
    /// After the token come the literal count's extra bytes, the literals, a 2-byte little-endian offset back into the output,
    /// and the match length's extra bytes. The last sequence has only literals.
    /// Burst can compile the code, because it has no managed objects.
    /// With <see cref="Slack"/> spare bytes past the frame, it copies in whole 8-, 16- and 32-byte moves, about 4 times faster on BC1 frames.
    /// A move may pass the end of a sequence, because a later sequence overwrites those bytes.
    /// The copies are written into the loop, because Mono's JIT doesn't inline helper methods.
    /// </remarks>
    public static unsafe class FrameVideoLz4Decoder
    {
        /// <summary>The spare bytes past the frame that the fast copies need.</summary>
        public const int Slack = 32;

        const int MinMatch = 4;

        /// <summary>The highest literal count or match length that the decoder accepts, so a damaged one can't overflow.</summary>
        const int MaxLength = 1 << 30;

        /// <summary>16 bytes, copied as one move.</summary>
        [StructLayout(LayoutKind.Sequential, Size = 16)]
        struct Bytes16
        {
            public ulong low;
            public ulong high;
        }

        /// <summary>32 bytes, copied as one move or as two 16-byte moves, depending on the CPU target.</summary>
        [StructLayout(LayoutKind.Sequential, Size = 32)]
        struct Bytes32
        {
            public Bytes16 low;
            public Bytes16 high;
        }

        /// <summary>
        /// Unpacks one LZ4 block into <paramref name="destination"/>. Returns the bytes written, or -1 when the block is damaged or doesn't fit.
        /// </summary>
        /// <remarks>Never reads past the source or writes past <paramref name="destinationLength"/>, even when the block is damaged.</remarks>
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength)
        {
            return Decode(source, sourceLength, destination, destinationLength, destinationLength);
        }

        /// <summary>
        /// Unpacks one LZ4 block into <paramref name="destination"/>. Returns the bytes written, or -1 when the block is damaged or doesn't fit.
        /// </summary>
        /// <remarks>
        /// Copies in whole moves when <paramref name="destinationCapacity"/> is <see cref="Slack"/> bytes or more past <paramref name="destinationLength"/>.
        /// The bytes between the two are then undefined.
        /// Never reads past the source or writes past <paramref name="destinationCapacity"/>, even when the block is damaged.
        /// </remarks>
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

                // Take the fast path for short sequences, because most are short.
                bool isShort = hasSlack && literalLength < 15 && matchNibble < 15 && inputEnd - input >= 16 + 2 && literalLength <= outputEnd - output;
                if (isShort)
                {
                    // At least 18 source bytes are left, so this isn't the last sequence.
                    *(Bytes16*)output = *(Bytes16*)input;
                    input += literalLength;
                    output += literalLength;

                    // Copy up to 18 bytes in 24 bytes of moves, like liblz4's shortcut.
                    int shortOffset = input[0] | (input[1] << 8);
                    int shortLength = matchNibble + MinMatch;
                    bool isShortMatch = shortOffset >= 8 && shortOffset <= output - destination && shortLength <= outputEnd - output;
                    if (isShortMatch)
                    {
                        input += 2;
                        byte* from = output - shortOffset;
                        // Each move reads at least its own size back, so the match can overlap itself.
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

                    // Check for 32 spare source bytes, because the last move can read past the literals.
                    if (hasSlack && inputEnd - input >= literalLength + 32)
                    {
                        byte* from = input;
                        byte* to = output;
                        byte* end = output + literalLength;
                        do
                        {
                            // This may write up to 32 bytes past the literals, into the slack.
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

                    // Stop here, because only the last sequence ends with its literals.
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
                        // Copy byte by byte, because the match overlaps itself.
                        for (int i = 0; i < matchLength; i++)
                        {
                            output[i] = match[i];
                        }
                    }
                }
                else if (offset >= 16)
                {
                    // Each move reads at least 16 bytes back, so the match can overlap itself.
                    byte* to = output;
                    do
                    {
                        // This may write up to 15 bytes past the match, into the slack.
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
                    // Copy 8 single bytes first, because 8-byte moves would read unwritten bytes.
                    for (int i = 0; i < 8; i++)
                    {
                        output[i] = match[i];
                    }

                    // Copy from a multiple of the offset back, at least 8 bytes, because the match repeats.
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
        /// Unpacks one LZ4 block into the first <paramref name="destinationLength"/> bytes of <paramref name="destination"/>, like the pointer overload.
        /// </summary>
        public static int Decode(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            return Decode(source, sourceLength, destination, destinationLength, destinationLength);
        }

        /// <summary>
        /// Unpacks one LZ4 block into <paramref name="destination"/> like the pointer overload,
        /// using up to <paramref name="destinationCapacity"/> bytes of it.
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

        /// <summary>Copies <paramref name="count"/> bytes, and never touches a byte past them. The two ranges must not overlap.</summary>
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
