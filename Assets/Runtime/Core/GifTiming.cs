using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Holds the frame delays, the loop count and the transparency of a GIF.
    /// </summary>
    /// <remarks>
    /// Read them from the file with <see cref="Read"/>, because ffprobe doesn't report any of them reliably for a GIF.
    /// </remarks>
    public sealed class GifTiming
    {
        /// <summary>The delay that browsers and ffmpeg give a frame that stores 0 or 1, in hundredths of a second.</summary>
        public const int DefaultDelay = 10;

        /// <summary>
        /// The shortest frame time that a bake uses, in hundredths of a second.
        /// </summary>
        /// <remarks>
        /// It limits a GIF to 50 frames per second. Without it, one odd delay among even ones (such as 3 and 10) would bake at 100.
        /// </remarks>
        public const int ShortestFrameTime = 2;

        /// <summary>The stored delay of each frame, in hundredths of a second. 0 without a Graphic Control Extension.</summary>
        public readonly List<int> delays = new List<int>();

        /// <summary>
        /// How many more times the animation plays, where 0 means forever. Null without a loop block, which plays once.
        /// </summary>
        public int? loopCount;

        /// <summary>
        /// True when the animation can show transparent pixels.
        /// </summary>
        /// <remarks>
        /// Either the first frame has a transparent color, or a later one has. The later one only counts when a frame clears its area
        /// to the background, or when the first frame doesn't cover the whole canvas.
        /// </remarks>
        public bool hasTransparency;

        /// <summary>
        /// Returns the delay that browsers and ffmpeg play, where 0 and 1 become <see cref="DefaultDelay"/>.
        /// </summary>
        public static int PlayedDelay(int delay)
        {
            if (delay <= 1)
                return DefaultDelay;

            return delay;
        }

        /// <summary>
        /// Returns the frame time that a bake uses for <paramref name="delays"/>, in hundredths of a second.
        /// </summary>
        /// <remarks>
        /// It is the greatest common divisor of the played delays, so each frame shows for exactly its delay.
        /// A divisor of 1 becomes <see cref="ShortestFrameTime"/>. Then ffmpeg rounds each start time to a multiple of 2,
        /// so a frame can show for a hundredth more or less.
        /// </remarks>
        public static int FrameTime(IReadOnlyList<int> delays)
        {
            if (delays == null || delays.Count == 0)
                throw new ArgumentException("A GIF needs at least one frame.", nameof(delays));

            int divisor = PlayedDelay(delays[0]);
            for (int i = 1; i < delays.Count; i++)
            {
                divisor = GreatestCommonDivisor(divisor, PlayedDelay(delays[i]));
            }

            // This can't merge two frames, because the shortest played delay is 2.
            return Math.Max(divisor, ShortestFrameTime);
        }

        /// <summary>Returns the frame rate that <see cref="FrameTime"/> gives, as a fraction for ffmpeg, such as 100/3.</summary>
        public static string FrameRate(IReadOnlyList<int> delays)
        {
            return "100/" + FrameTime(delays).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Returns the frame rate that <see cref="FrameTime"/> gives, in frames per second.</summary>
        public static float FramesPerSecond(IReadOnlyList<int> delays)
        {
            return 100f / FrameTime(delays);
        }

        /// <summary>
        /// Returns Loop for a GIF with a loop count (even a finite one), and Hold for one without.
        /// </summary>
        public static FrameVideoWrap Wrap(int? loopCount)
        {
            if (loopCount.HasValue)
                return FrameVideoWrap.Loop;

            return FrameVideoWrap.Hold;
        }

        /// <summary>
        /// Reads the delays, the loop count and the transparency of a GIF, without decoding its pixels.
        /// </summary>
        /// <remarks>
        /// Throws <see cref="InvalidDataException"/> or <see cref="EndOfStreamException"/> when it isn't a GIF, or has no complete frame.
        /// A file that is cut later keeps the frames before the cut.
        /// </remarks>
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
                        // Stop at unknown bytes after the frames, as decoders do.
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

                    // A later transparent color isn't enough, because optimized GIFs use it to keep the previous pixels.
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
                // Keep the frames before the cut, because decoders show them too.
            }

            if (timing.delays.Count == 0)
                throw new InvalidDataException("The GIF holds no frame.");

            // Uncovered pixels need a transparent color too, or decoders fill them with the opaque background.
            if (marksTransparentColor && (clearsToBackground || firstLeavesGaps))
                timing.hasTransparency = true;

            return timing;
        }

        /// <summary>Reads an Application Extension, and its loop count when it is NETSCAPE2.0 or ANIMEXTS1.0.</summary>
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

        /// <summary>Skips the color table after a descriptor, if any. <paramref name="flags"/> is the descriptor's packed byte.</summary>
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
