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
    /// </remarks>
    public static unsafe class FrameVideoLz4Decoder
    {
        const int MinMatch = 4;

        /// <summary>
        /// Decodes <paramref name="sourceLength"/> bytes of one LZ4 block into <paramref name="destination"/>.
        /// Returns the bytes written, or -1 when the block is malformed or doesn't fit <paramref name="destinationLength"/>.
        /// Never reads past the source or writes past the destination, whatever the bytes.
        /// </summary>
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength)
        {
            if (sourceLength <= 0 || destinationLength < 0)
                return -1;

            byte* input = source;
            byte* inputEnd = source + sourceLength;
            byte* output = destination;
            byte* outputEnd = destination + destinationLength;

            while (input < inputEnd)
            {
                int token = *input++;

                int literalLength = token >> 4;
                if (literalLength == 15 && !ReadLength(ref input, inputEnd, ref literalLength))
                    return -1;

                if (literalLength > inputEnd - input || literalLength > outputEnd - output)
                    return -1;

                Copy(input, output, literalLength);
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
                if (matchLength == 15 && !ReadLength(ref input, inputEnd, ref matchLength))
                    return -1;

                matchLength += MinMatch;
                if (matchLength > outputEnd - output)
                    return -1;

                // A match may overlap the bytes it writes, when its offset is shorter than its length, so it copies one byte at a time then.
                byte* match = output - offset;
                if (offset >= matchLength)
                {
                    Copy(match, output, matchLength);
                }
                else
                {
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
        /// <paramref name="destinationLength"/> bytes of <paramref name="destination"/>, as the pointer overload does.
        /// </summary>
        public static int Decode(byte[] source, int sourceLength, byte[] destination, int destinationLength)
        {
            bool fitsArrays = sourceLength >= 0 && sourceLength <= source.Length && destinationLength >= 0 && destinationLength <= destination.Length;
            if (!fitsArrays)
                throw new ArgumentException($"A source length of {sourceLength} or a destination length of {destinationLength} runs past its array.");

            if (sourceLength == 0)
                return -1;

            fixed (byte* from = source)
            {
                fixed (byte* to = destination)
                {
                    return Decode(from, sourceLength, to, destinationLength);
                }
            }
        }

        /// <summary>
        /// Adds the extra length bytes after a nibble of 15 to <paramref name="length"/>: each 255 continues, any other byte ends.
        /// Returns false when the input ends first or the length passes a billion bytes.
        /// </summary>
        static bool ReadLength(ref byte* input, byte* inputEnd, ref int length)
        {
            const int MaxLength = 1 << 30;

            while (true)
            {
                if (input >= inputEnd)
                    return false;

                int extra = *input++;
                length += extra;

                if (length > MaxLength)
                    return false;

                if (extra != 255)
                    return true;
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
