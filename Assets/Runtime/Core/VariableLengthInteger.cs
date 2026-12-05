using System;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Writes and reads non-negative integers in 7 bits per byte, low bits first.
    /// Every byte but the last has its high bit set, so values below 128 take one byte.
    /// </summary>
    public static class VariableLengthInteger
    {
        /// <summary>
        /// Writes <paramref name="value"/> to <paramref name="output"/> and returns the number of bytes written.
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

        /// <summary>
        /// Reads one integer from <paramref name="data"/> at <paramref name="offset"/> and moves the offset past it.
        /// </summary>
        /// <param name="data">The bytes to read from.</param>
        /// <param name="offset">Where the integer starts. On return, the first byte after it.</param>
        /// <param name="end">The offset the integer must end before.</param>
        public static int Read(byte[] data, ref int offset, int end)
        {
            int value = 0;

            for (int shift = 0; shift <= 28; shift += 7)
            {
                if (offset >= end)
                    throw new InvalidDataException("The data ends inside a variable-length integer.");

                byte current = data[offset];
                offset++;

                // The fifth byte holds bits 28 to 30 only, so the value stays within int.MaxValue.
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
