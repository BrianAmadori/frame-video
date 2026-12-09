using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Decodes one LZ4 block: the block format, with no frame header and no size prefix.
    /// </summary>
    /// <remarks>
    /// A block is a list of sequences. Each starts with a token byte: its high nibble is the literal count, its low nibble the match length minus 4.
    /// A nibble of 15 continues in extra bytes, where each 255 continues and any other byte ends. The literals follow, then a 2-byte little-endian
    /// offset back into the output, then the match's extra length bytes. The last sequence holds literals only.
    /// The decoder uses pointers and no managed objects, so Burst can compile it when a Burst-compiled method calls it.
    /// Given <see cref="Slack"/> spare bytes past the frame, it copies in whole 8- and 16-byte steps that may run past a sequence's end,
    /// into bytes a later sequence overwrites. That is about 3 to 4 times faster on BC1 frames than copying exactly, which branches on every length.
    /// </remarks>
    public static unsafe class FrameVideoLz4Decoder
    {
        /// <summary>The spare bytes past the frame a destination needs for the fast copies.</summary>
        public const int Slack = 32;

        const int MinMatch = 4;

        /// <summary>The longest literal run or match the decoder accepts, a billion bytes, so a damaged length can't overflow.</summary>
        const int MaxLength = 1 << 30;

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
        /// in whole steps, and the bytes from <paramref name="destinationLength"/> to <paramref name="destinationCapacity"/> are left undefined.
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

                // A nibble of 15 continues in extra bytes: each 255 continues, any other byte ends.
                // The helpers are written into the loop, because Mono's JIT doesn't inline them and the calls cost 10 to 20% there.
                int literalLength = token >> 4;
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

                // The 16-byte steps read up to 15 bytes past the literals and write up to 15 past them, into the slack at worst.
                if (hasSlack && inputEnd - input >= literalLength + 16)
                {
                    byte* from = input;
                    byte* to = output;
                    byte* end = output + literalLength;
                    do
                    {
                        ((ulong*)to)[0] = ((ulong*)from)[0];
                        ((ulong*)to)[1] = ((ulong*)from)[1];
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

                if (inputEnd - input < 2)
                    return -1;

                int offset = input[0] | (input[1] << 8);
                input += 2;
                if (offset == 0 || offset > output - destination)
                    return -1;

                int matchLength = token & 15;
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
                if (hasSlack && offset >= 8)
                {
                    // Each 8-byte read lies wholly before the write it feeds, so a match that overlaps itself stays correct.
                    // The last step writes up to 7 bytes past the match, into the slack at worst.
                    byte* to = output;
                    byte* end = output + matchLength;
                    do
                    {
                        *(ulong*)to = *(ulong*)match;
                        to += 8;
                        match += 8;
                    }
                    while (to < end);
                }
                else if (offset >= matchLength)
                {
                    Copy(match, output, matchLength);
                }
                else
                {
                    // A match that overlaps the bytes it writes, by less than 8 bytes, copies one byte at a time.
                    for (int i = 0; i < matchLength; i++)
                    {
                        output[i] = match[i];
                    }
                }

                output += matchLength;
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
