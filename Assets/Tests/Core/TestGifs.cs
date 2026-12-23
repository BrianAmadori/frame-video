using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Writes small GIF files byte by byte, with the exact delays, loop count and transparency that a test needs.</summary>
    /// <remarks>Every GIF has a palette of 4 colors. A frame covers the whole canvas unless it has its own size.</remarks>
    public static class TestGifs
    {
        /// <summary>One frame of a test GIF.</summary>
        public struct Frame
        {
            /// <summary>The palette index of each pixel, row by row from the top.</summary>
            public byte[] pixels;

            /// <summary>The delay in hundredths of a second, as the file stores it.</summary>
            public int delay;

            /// <summary>The palette index that shows as transparent, or -1 for none.</summary>
            public int transparentIndex;

            /// <summary>The disposal method: 0 or 1 leaves the frame in place, 2 clears it to the background.</summary>
            public int disposal;

            /// <summary>The frame's width from the canvas's top-left corner, or 0 for the canvas's width.</summary>
            public int width;

            /// <summary>The frame's height from the canvas's top-left corner, or 0 for the canvas's height.</summary>
            public int height;
        }

        /// <summary>
        /// Returns a GIF with <paramref name="frames"/> and the 4 RGB colors (12 bytes) of <paramref name="palette"/>.
        /// A null <paramref name="loopCount"/> leaves out the NETSCAPE2.0 block.
        /// </summary>
        public static byte[] Write(int width, int height, byte[] palette, IReadOnlyList<Frame> frames, int? loopCount)
        {
            MemoryStream stream = new MemoryStream();
            BinaryWriter writer = new BinaryWriter(stream);

            writer.Write(Encoding.ASCII.GetBytes("GIF89a"));
            writer.Write((ushort)width);
            writer.Write((ushort)height);
            writer.Write((byte)0x81); // A global color table of 2^(1+1) = 4 entries.
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write(palette, 0, 12);

            if (loopCount.HasValue)
            {
                writer.Write((byte)0x21);
                writer.Write((byte)0xFF);
                writer.Write((byte)11);
                writer.Write(Encoding.ASCII.GetBytes("NETSCAPE2.0"));
                writer.Write((byte)3);
                writer.Write((byte)1);
                writer.Write((ushort)loopCount.Value);
                writer.Write((byte)0);
            }

            for (int i = 0; i < frames.Count; i++)
            {
                Frame frame = frames[i];
                bool isTransparent = frame.transparentIndex >= 0;

                writer.Write((byte)0x21);
                writer.Write((byte)0xF9);
                writer.Write((byte)4);
                writer.Write((byte)(frame.disposal << 2 | (isTransparent ? 1 : 0)));
                writer.Write((ushort)frame.delay);
                writer.Write((byte)(isTransparent ? frame.transparentIndex : 0));
                writer.Write((byte)0);

                writer.Write((byte)0x2C);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)(frame.width > 0 ? frame.width : width));
                writer.Write((ushort)(frame.height > 0 ? frame.height : height));
                writer.Write((byte)0);

                writer.Write((byte)2); // The LZW minimum code size.
                byte[] data = Lzw(frame.pixels);
                for (int offset = 0; offset < data.Length; offset += 255)
                {
                    int length = System.Math.Min(255, data.Length - offset);
                    writer.Write((byte)length);
                    writer.Write(data, offset, length);
                }

                writer.Write((byte)0);
            }

            writer.Write((byte)0x3B);
            writer.Flush();
            return stream.ToArray();
        }

        /// <summary>Returns <paramref name="count"/> pixels with palette index <paramref name="index"/>.</summary>
        public static byte[] Fill(int count, byte index)
        {
            byte[] pixels = new byte[count];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = index;
            }

            return pixels;
        }

        /// <summary>Returns palette indices as uncompressed GIF LZW data with 3-bit codes.</summary>
        static byte[] Lzw(byte[] pixels)
        {
            const int Clear = 4;
            const int End = 5;
            List<byte> bytes = new List<byte>();
            int bits = 0;
            int bitCount = 0;

            void Put(int code)
            {
                bits |= code << bitCount;
                bitCount += 3;
                while (bitCount >= 8)
                {
                    bytes.Add((byte)bits);
                    bits >>= 8;
                    bitCount -= 8;
                }
            }

            for (int i = 0; i < pixels.Length; i++)
            {
                // A clear code every two pixels keeps the codes at 3 bits.
                if (i % 2 == 0)
                    Put(Clear);

                Put(pixels[i]);
            }

            Put(End);
            if (bitCount > 0)
                bytes.Add((byte)bits);

            return bytes.ToArray();
        }
    }
}
