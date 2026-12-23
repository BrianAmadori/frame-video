using System.Collections.Generic;
using System.Globalization;

namespace Brian.FrameVideo
{
    /// <summary>How a bake packs each frame without loss, an import option of the video.</summary>
    public enum FrameVideoLosslessPass
    {
        /// <summary>Packs with both Boludin (tables included) and LZ4, and keeps the smaller one.</summary>
        Auto,

        /// <summary>Packs each frame with <see cref="FrameVideoBoludin"/>.</summary>
        Boludin,

        /// <summary>Packs each frame as one LZ4 block.</summary>
        Lz4,

        /// <summary>Stores every frame unpacked.</summary>
        None,
    }

    /// <summary>Picks the lossless pass that a bake keeps, and describes it in text.</summary>
    public static class FrameVideoLosslessChoice
    {
        /// <summary>Returns true when the bake has to pack with Boludin, to keep it or to compare it.</summary>
        public static bool TriesBoludin(FrameVideoLosslessPass requested)
        {
            return requested == FrameVideoLosslessPass.Auto || requested == FrameVideoLosslessPass.Boludin;
        }

        /// <summary>Returns the pass that the bake keeps: the requested one, or the smaller one for Auto.</summary>
        /// <param name="requested">The import option.</param>
        /// <param name="boludinBytes">The bytes of the Boludin stream's frames and tables. Any value works when Boludin wasn't tried.</param>
        /// <param name="lz4Bytes">The bytes of the LZ4 stream's frames.</param>
        public static FrameVideoLosslessPass Pick(FrameVideoLosslessPass requested, long boludinBytes, long lz4Bytes)
        {
            if (requested != FrameVideoLosslessPass.Auto)
                return requested;

            return boludinBytes < lz4Bytes ? FrameVideoLosslessPass.Boludin : FrameVideoLosslessPass.Lz4;
        }

        /// <summary>Describes the pass that the bake kept and its size, for example "Boludin, 42.9% (LZ4: 58.4%)".</summary>
        /// <param name="kept">The pass that the bake kept.</param>
        /// <param name="keptShare">The size of the kept stream's frames (and tables, if any) as a fraction of the unpacked frames.</param>
        /// <param name="other">The pass it was compared against, or <see cref="FrameVideoLosslessPass.Auto"/> for none.</param>
        /// <param name="otherShare">The other pass's fraction.</param>
        public static string Describe(FrameVideoLosslessPass kept, double keptShare, FrameVideoLosslessPass other, double otherShare)
        {
            string text = $"{NameOf(kept)}, {Percent(keptShare)}";
            if (other != FrameVideoLosslessPass.Auto)
                text += $" ({NameOf(other)}: {Percent(otherShare)})";

            return text;
        }

        /// <summary>
        /// Adds up a stream's frames in bytes, as the file stores them (tables included) and unpacked. Shared data counts once.
        /// </summary>
        public static void MeasureFrames(FrameVideoStreamHeader header, out long storedBytes, out long unpackedBytes)
        {
            storedBytes = header.boludinTables != null ? header.boludinTables.storedSize : 0;
            unpackedBytes = 0;
            HashSet<long> seen = new HashSet<long>();

            for (int i = 0; i < header.frameCount; i++)
            {
                if (!seen.Add(header.frameOffsets[i]))
                    continue;

                storedBytes += header.packedFrameSizes[i];
                unpackedBytes += header.frameSizes[i];
            }
        }

        static string NameOf(FrameVideoLosslessPass pass)
        {
            return pass == FrameVideoLosslessPass.Lz4 ? "LZ4" : pass.ToString();
        }

        static string Percent(double share)
        {
            return (100 * share).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }
    }
}
