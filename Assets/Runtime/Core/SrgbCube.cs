using System;
using System.Globalization;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>The 1D table, in the .cube format of ffmpeg's lut1d filter, that turns linear light from 0 to 1 into sRGB.</summary>
    /// <remarks>We write it to the folder that ffmpeg runs in, so the sRGB step doesn't need a filter that some ffmpeg builds lack.</remarks>
    public static class SrgbCube
    {
        /// <summary>How many entries the table has. With linear interpolation between them, a ramp lands within one 8-bit step of the exact curve.</summary>
        public const int Size = 4096;

        /// <summary>The table's file name. lut1d finds it in the folder that ffmpeg runs in.</summary>
        public const string FileName = "srgb.cube";

        /// <summary>Returns the sRGB encoding of <paramref name="linear"/> light from 0 to 1, as IEC 61966-2-1 defines it.</summary>
        public static double Encode(double linear)
        {
            if (linear <= 0.0031308)
                return 12.92 * linear;

            return 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
        }

        /// <summary>Returns the .cube text: a size line, then <see cref="Size"/> lines of R G B for inputs evenly spaced from 0 to 1.</summary>
        /// <remarks>
        /// Decimals use a dot whatever the machine's culture.
        /// lut1d clips inputs outside 0 to 1 to the first or last line, so light above 1 becomes white.
        /// </remarks>
        public static string Text()
        {
            StringBuilder text = new StringBuilder(Size * 30);
            text.Append("LUT_1D_SIZE ").Append(Size.ToString(CultureInfo.InvariantCulture)).Append('\n');

            for (int i = 0; i < Size; i++)
            {
                string value = Encode(i / (double)(Size - 1)).ToString("0.0000000", CultureInfo.InvariantCulture);
                text.Append(value).Append(' ').Append(value).Append(' ').Append(value).Append('\n');
            }

            return text.ToString();
        }
    }
}
