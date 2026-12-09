using System.Collections.Generic;
using System.Globalization;

namespace Brian.FrameVideo
{
    /// <summary>How the bake packs each frame without loss, an import option of a frame video.</summary>
    public enum FrameVideoLosslessPass
    {
        /// <summary>Tries every pass the format supports and keeps the smallest: Boludin or LZ4 for BC1, LZ4 for BC7.</summary>
        Auto,

        /// <summary><see cref="FrameVideoBoludin"/>, BC1 only. A BC7 video falls back to LZ4.</summary>
        Boludin,

        /// <summary>One LZ4 block per frame.</summary>
        Lz4,

        /// <summary>Every frame stored unpacked.</summary>
        None,
    }

    /// <summary>Picks the pass a bake keeps, and describes the choice for the bake log and the inspector.</summary>
    public static class FrameVideoLosslessChoice
    {
        /// <summary>True when the bake packs with Boludin to compare or to keep it: an Auto or Boludin request on a BC1 video.</summary>
        public static bool TriesBoludin(FrameVideoLosslessPass requested, bool isBc1)
        {
            return isBc1 && (requested == FrameVideoLosslessPass.Auto || requested == FrameVideoLosslessPass.Boludin);
        }

        /// <summary>
        /// Returns the pass the bake keeps. Auto keeps Boludin on BC1 only when it is smaller than LZ4, tables included, and LZ4 on BC7.
        /// A forced pass stays, but Boludin on BC7 falls back to LZ4.
        /// </summary>
        /// <param name="requested">The import option.</param>
        /// <param name="isBc1">True for a BC1 video, false for BC7.</param>
        /// <param name="boludinBytes">The Boludin stream's frames and tables, or any value when Boludin wasn't tried.</param>
        /// <param name="lz4Bytes">The LZ4 stream's frames.</param>
        public static FrameVideoLosslessPass Pick(FrameVideoLosslessPass requested, bool isBc1, long boludinBytes, long lz4Bytes)
        {
            switch (requested)
            {
                case FrameVideoLosslessPass.None:
                case FrameVideoLosslessPass.Lz4:
                    return requested;

                case FrameVideoLosslessPass.Boludin:
                    return isBc1 ? FrameVideoLosslessPass.Boludin : FrameVideoLosslessPass.Lz4;

                default:
                    return isBc1 && boludinBytes < lz4Bytes ? FrameVideoLosslessPass.Boludin : FrameVideoLosslessPass.Lz4;
            }
        }

        /// <summary>
        /// Describes the kept pass and its size as a share of the unpacked frames, with the pass it was compared against, if any:
        /// for example "Boludin, 42.9% (LZ4: 58.4%)".
        /// </summary>
        /// <param name="kept">The pass the bake kept.</param>
        /// <param name="keptShare">The kept stream's frames, and tables if any, as a fraction of the unpacked frames.</param>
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
        /// Adds up a stream's frames, each stored frame once, as the file stores them, tables included, and unpacked.
        /// Frames that share an offset share their data, so they count once.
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
