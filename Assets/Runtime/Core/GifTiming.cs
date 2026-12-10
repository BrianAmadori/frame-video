using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// What a GIF file says about its animation: each frame's delay, how many times it loops, and whether it shows transparency.
    /// ffprobe reports none of these reliably for a GIF, so the bake reads them from the file with <see cref="Read"/>.
    /// </summary>
    public sealed class GifTiming
    {
        /// <summary>The delay browsers and ffmpeg give a frame whose stored delay is 0 or 1 hundredths, in hundredths of a second.</summary>
        public const int DefaultDelay = 10;

        /// <summary>
        /// The shortest frame time a bake uses, in hundredths of a second: 2, so a GIF bakes at 50 frames per second at most.
        /// Without it, one odd delay among even ones, as in 3 and 10, would bake every hundredth of a second, 100 frames per second.
        /// </summary>
        public const int ShortestFrameTime = 2;

        /// <summary>Each frame's delay as the file stores it, in hundredths of a second. 0 when a frame has no Graphic Control Extension.</summary>
        public readonly List<int> delays = new List<int>();

        /// <summary>
        /// The loop count of the NETSCAPE2.0 block: 0 loops forever, and N plays N more times after the first. Null when the file has no such block,
        /// so it plays once.
        /// </summary>
        public int? loopCount;

        /// <summary>
        /// True when the animation can show transparent pixels: the first frame marks a transparent color, or the file marks one and either a frame
        /// clears its area to the background or the first frame leaves part of the canvas uncovered. Without a transparent color, decoders fill
        /// uncovered pixels with the opaque background. A later frame that marks a transparent color over the frame before it only leaves those
        /// pixels unchanged, as optimized GIFs do.
        /// </summary>
        public bool hasTransparency;

        /// <summary>
        /// Returns <paramref name="delay"/>, in hundredths of a second, as browsers and ffmpeg play it: 0 and 1 play as <see cref="DefaultDelay"/>.
        /// </summary>
        public static int PlayedDelay(int delay)
        {
            if (delay <= 1)
                return DefaultDelay;

            return delay;
        }

        /// <summary>
        /// Returns the frame time a bake uses for <paramref name="delays"/>, in hundredths of a second: the greatest common divisor of the played delays,
        /// so each frame shows for exactly its delay, but never under <see cref="ShortestFrameTime"/>. When the divisor is 1, ffmpeg's fps filter
        /// rounds each frame's start time to the nearest multiple of 2, so a frame shows for its delay to within a hundredth.
        /// A frame whose start rounds to the same time as the next one's would merge into it, but no played delay is short enough for that.
        /// </summary>
        public static int FrameTime(IReadOnlyList<int> delays)
        {
            if (delays == null || delays.Count == 0)
                throw new ArgumentException("A GIF needs at least one frame.", nameof(delays));

            int divisor = PlayedDelay(delays[0]);
            for (int i = 1; i < delays.Count; i++)
            {
                divisor = GreatestCommonDivisor(divisor, PlayedDelay(delays[i]));
            }

            return Math.Max(divisor, ShortestFrameTime);
        }

        /// <summary>The frame rate that shows every frame of <paramref name="delays"/> for its played delay, as the fraction ffmpeg reads, such as 100/3.</summary>
        public static string FrameRate(IReadOnlyList<int> delays)
        {
            return "100/" + FrameTime(delays).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>The frame rate that shows every frame of <paramref name="delays"/> for its played delay, in frames per second.</summary>
        public static float FramesPerSecond(IReadOnlyList<int> delays)
        {
            return 100f / FrameTime(delays);
        }

        /// <summary>
        /// Returns the frame video wrap that matches a GIF's <paramref name="loopCount"/>: Loop for a GIF that loops at least once, forever or a set
        /// number of times, and Hold for one without a NETSCAPE2.0 block, which plays once.
        /// </summary>
        public static FrameVideoWrap Wrap(int? loopCount)
        {
            if (loopCount.HasValue)
                return FrameVideoWrap.Loop;

            return FrameVideoWrap.Hold;
        }

        /// <summary>
        /// Reads the frames' delays, the loop count and the transparency of the GIF file in <paramref name="stream"/>, without decoding its pixels.
        /// Throws <see cref="InvalidDataException"/> when it isn't a GIF, or holds no frame. A file cut short after its first frame reads up to the cut.
        /// </summary>
        public static GifTiming Read(Stream stream)
        {
            BinaryReader reader = new BinaryReader(stream);
            GifTiming timing = new GifTiming();

            byte[] signature = reader.ReadBytes(6);
            string text = Encoding.ASCII.GetString(signature);
            bool isGif = text == "GIF87a" || text == "GIF89a";
            if (!isGif)
                throw new InvalidDataException("The file isn't a GIF: it doesn't start with GIF87a or GIF89a.");

            int canvasWidth = reader.ReadUInt16();
            int canvasHeight = reader.ReadUInt16();
            byte screenFlags = reader.ReadByte();
            reader.ReadBytes(2);
            SkipColorTable(reader, screenFlags);

            // The Graphic Control Extension applies to the next image only.
            int pendingDelay = 0;
            bool pendingTransparent = false;
            int pendingDisposal = 0;
            bool marksTransparentColor = false;
            bool clearsToBackground = false;
            bool firstLeavesGaps = false;

            try
            {
                while (true)
                {
                    int block = stream.ReadByte();
                    if (block < 0 || block == 0x3B)
                        break;

                    if (block == 0x21)
                    {
                        int label = reader.ReadByte();
                        if (label == 0xF9)
                        {
                            List<byte> control = ReadSubBlocks(reader);
                            if (control.Count >= 4)
                            {
                                pendingTransparent = (control[0] & 1) != 0;
                                pendingDisposal = (control[0] >> 2) & 7;
                                pendingDelay = control[1] | control[2] << 8;
                            }
                        }
                        else if (label == 0xFF)
                        {
                            ReadApplication(reader, timing);
                        }
                        else
                        {
                            ReadSubBlocks(reader);
                        }

                        continue;
                    }

                    if (block != 0x2C)
                    {
                        // Bytes after the frames, such as padding in place of the trailer, end the file as decoders read it.
                        if (timing.delays.Count > 0)
                            break;

                        throw new InvalidDataException($"The GIF has an unknown block 0x{block:X2}.");
                    }

                    int left = reader.ReadUInt16();
                    int top = reader.ReadUInt16();
                    int width = reader.ReadUInt16();
                    int height = reader.ReadUInt16();
                    byte imageFlags = reader.ReadByte();
                    SkipColorTable(reader, imageFlags);
                    reader.ReadByte();
                    ReadSubBlocks(reader);

                    bool isFirst = timing.delays.Count == 0;
                    if (isFirst)
                    {
                        firstLeavesGaps = left > 0 || top > 0 || width < canvasWidth || height < canvasHeight;
                        if (pendingTransparent)
                            timing.hasTransparency = true;
                    }

                    marksTransparentColor |= pendingTransparent;
                    clearsToBackground |= pendingDisposal == 2;

                    timing.delays.Add(pendingDelay);
                    pendingDelay = 0;
                    pendingTransparent = false;
                    pendingDisposal = 0;
                }
            }
            catch (EndOfStreamException) when (timing.delays.Count > 0)
            {
                // A file cut short keeps the frames read before the cut, as decoders show them.
            }

            if (timing.delays.Count == 0)
                throw new InvalidDataException("The GIF holds no frame.");

            if (marksTransparentColor && (clearsToBackground || firstLeavesGaps))
                timing.hasTransparency = true;

            return timing;
        }

        /// <summary>Reads an Application Extension, and the loop count when it is NETSCAPE2.0 or ANIMEXTS1.0.</summary>
        static void ReadApplication(BinaryReader reader, GifTiming timing)
        {
            int size = reader.ReadByte();
            string identifier = Encoding.ASCII.GetString(reader.ReadBytes(size));
            bool isLoopBlock = identifier == "NETSCAPE2.0" || identifier == "ANIMEXTS1.0";

            while (true)
            {
                int length = reader.ReadByte();
                if (length == 0)
                    return;

                byte[] data = reader.ReadBytes(length);
                if (data.Length < length)
                    throw new EndOfStreamException();

                if (isLoopBlock && length >= 3 && data[0] == 1)
                    timing.loopCount = data[1] | data[2] << 8;
            }
        }

        static List<byte> ReadSubBlocks(BinaryReader reader)
        {
            List<byte> bytes = new List<byte>();

            while (true)
            {
                int length = reader.ReadByte();
                if (length == 0)
                    return bytes;

                byte[] data = reader.ReadBytes(length);
                if (data.Length < length)
                    throw new EndOfStreamException();

                bytes.AddRange(data);
            }
        }

        /// <summary>Skips the color table that <paramref name="flags"/>, a screen or image descriptor's packed byte, announces.</summary>
        static void SkipColorTable(BinaryReader reader, byte flags)
        {
            bool hasTable = (flags & 0x80) != 0;
            if (!hasTable)
                return;

            int entries = 1 << ((flags & 7) + 1);
            byte[] table = reader.ReadBytes(entries * 3);
            if (table.Length < entries * 3)
                throw new EndOfStreamException();
        }

        static int GreatestCommonDivisor(int a, int b)
        {
            while (b != 0)
            {
                int remainder = a % b;
                a = b;
                b = remainder;
            }

            return a;
        }
    }
}
