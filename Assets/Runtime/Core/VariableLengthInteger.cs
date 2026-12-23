using System;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>Writes and reads non-negative integers in 7 bits per byte, low bits first.</summary>
    /// <remarks>Every byte but the last has its high bit set, so a value below 128 takes one byte.</remarks>
    public static class VariableLengthInteger
    {
        /// <summary>
        /// Writes <paramref name="value"/> to <paramref name="output"/>. Returns how many bytes it wrote.
        /// </summary>
        public static int Write(int value, Stream output)
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "A variable-length integer can't be negative.");

            uint remaining = (uint)value;
            int byteCount = 1;

            while (remaining >= 0x80)
            {
                output.WriteByte((byte)((remaining & 0x7F) | 0x80));
                remaining >>= 7;
                byteCount++;
            }

            output.WriteByte((byte)remaining);
            return byteCount;
        }

        /// <summary>Reads the integer at <paramref name="offset"/>, and moves the offset past it.</summary>
        /// <param name="data">The bytes to read from.</param>
        /// <param name="offset">Where the integer starts. On return, the first byte after it.</param>
        /// <param name="end">Where the data ends. The integer must end before it.</param>
        public static int Read(byte[] data, ref int offset, int end)
        {
            int value = 0;

            for (int shift = 0; shift <= 28; shift += 7)
            {
                if (offset >= end)
                    throw new InvalidDataException("The data ends inside a variable-length integer.");

                byte current = data[offset];
                offset++;

                // Reject a fifth byte above 7, or the value would pass int.MaxValue.
                bool overflows = shift == 28 && (current & 0x7F) > 0x07;
                if (overflows)
                    throw new InvalidDataException("A variable-length integer is larger than int.MaxValue.");

                value |= (current & 0x7F) << shift;

                bool isLastByte = (current & 0x80) == 0;
                if (isLastByte)
                    return value;
            }

            throw new InvalidDataException("A variable-length integer is longer than 5 bytes.");
        }
    }
}
