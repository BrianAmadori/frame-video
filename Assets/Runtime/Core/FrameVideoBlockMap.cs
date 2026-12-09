using System;
using System.Collections.Generic;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Decides which 4x4 blocks of a frame are stored, and writes and reads the block map that records it.
    /// </summary>
    /// <remarks>
    /// A frame's blocks are numbered in Unity's texture data order: block 0 covers pixels x 0..3, y 0..3,
    /// where row 0 is the bottom row, and the numbering runs along a row of blocks first.
    /// The block map is a list of run lengths over those blocks, alternating empty and stored, starting with an empty run
    /// (which may be 0). Each run length is a <see cref="VariableLengthInteger"/>. The list ends when the runs add up to the
    /// frame's block count.
    /// </remarks>
    public static class FrameVideoBlockMap
    {
        /// <summary>The width and height in pixels of one compressed block.</summary>
        public const int BlockPixels = 4;

        /// <summary>The bytes of one pixel row of a block: 4 RGBA32 pixels.</summary>
        const int BlockRowBytes = BlockPixels * 4;

        /// <summary>The highest black threshold the 8-bytes-at-a-time scan handles. A higher one scans one byte at a time.</summary>
        const int MaxEightByteThreshold = 127;

        /// <summary>
        /// Returns the compressed block that fills a frame's unstored blocks: opaque black in BC1, or transparent black in BC7.
        /// The bake writes these constants instead of compressing an empty block, so every compressor gives the same empty block.
        /// </summary>
        /// <param name="hasAlpha">True for a BC7 video with alpha, false for an opaque BC1 video.</param>
        public static byte[] EmptyBlock(bool hasAlpha)
        {
            // BC1: both endpoints 0 and every index 0 decode to opaque black.
            if (!hasAlpha)
                return new byte[8];

            // BC7 mode 6, the 1 bit after six 0 bits, with every endpoint, p-bit and index 0, decodes to (0, 0, 0, 0).
            byte[] block = new byte[16];
            block[0] = 0x40;
            return block;
        }

        /// <summary>
        /// Returns the number of 4x4 blocks in a frame of <paramref name="width"/> by <paramref name="height"/> pixels.
        /// Both must be multiples of 4.
        /// </summary>
        public static int BlockCount(int width, int height)
        {
            CheckBlockAligned(width, height);
            return (width / BlockPixels) * (height / BlockPixels);
        }

        /// <summary>
        /// Marks which 4x4 blocks of some block rows of an RGBA32 frame hold content and must be stored.
        /// Calls for different block rows touch different pixels and flags, so they may run at the same time.
        /// </summary>
        /// <param name="pixels">
        /// The frame's pixels in Unity's texture data order: row 0 is the bottom row, and each pixel is 4 bytes, r, g, b, a.
        /// </param>
        /// <param name="width">The frame's width in pixels, a multiple of 4.</param>
        /// <param name="height">The frame's height in pixels, a multiple of 4.</param>
        /// <param name="hasAlpha">
        /// True for an alpha video, where a block is empty when every pixel's alpha is 0.
        /// False for an opaque video, where a block is empty when every pixel's r, g and b are at or below <paramref name="blackThreshold"/>.
        /// </param>
        /// <param name="blackThreshold">The brightest channel value an opaque video still treats as black.</param>
        /// <param name="storedBlocks">
        /// Receives one flag per block of the given block rows, true for a stored block. Must hold <see cref="BlockCount"/> flags.
        /// </param>
        /// <param name="firstBlockRow">The first block row to mark. Block row 0 covers pixel rows 0 to 3, the bottom of the frame.</param>
        /// <param name="blockRowCount">How many block rows to mark.</param>
        public static void FindStoredBlocks(byte[] pixels, int width, int height, bool hasAlpha, int blackThreshold, bool[] storedBlocks, int firstBlockRow, int blockRowCount)
        {
            int blockCount = BlockCount(width, height);
            int blocksWide = width / BlockPixels;

            if (pixels.Length < width * height * 4)
                throw new ArgumentException($"A {width}x{height} RGBA32 frame needs {width * height * 4} bytes, but got {pixels.Length}.", nameof(pixels));

            if (storedBlocks.Length != blockCount)
                throw new ArgumentException($"A {width}x{height} frame has {blockCount} blocks, but got {storedBlocks.Length} flags.", nameof(storedBlocks));

            bool isInFrame = firstBlockRow >= 0 && blockRowCount >= 0 && firstBlockRow + blockRowCount <= height / BlockPixels;
            if (!isInFrame)
                throw new ArgumentOutOfRangeException(nameof(firstBlockRow), $"Block rows {firstBlockRow} to {firstBlockRow + blockRowCount - 1} aren't all in a frame of {height / BlockPixels} block rows.");

            int rowBytes = width * 4;
            bool canReadEightBytes = BitConverter.IsLittleEndian && (hasAlpha || blackThreshold <= MaxEightByteThreshold);

            if (canReadEightBytes)
            {
                for (int blockY = firstBlockRow; blockY < firstBlockRow + blockRowCount; blockY++)
                {
                    MarkBlockRowEightBytes(pixels, rowBytes, blockY * BlockPixels * rowBytes, blocksWide, hasAlpha, blackThreshold, storedBlocks, blockY * blocksWide);
                }

                return;
            }

            // Returns true at the block's first pixel with content, so a block with content usually costs one pixel.
            bool HasContent(int blockStart)
            {
                for (int row = 0; row < BlockPixels; row++)
                {
                    int rowStart = blockStart + row * rowBytes;
                    int rowEnd = rowStart + BlockRowBytes;

                    for (int pixel = rowStart; pixel < rowEnd; pixel += 4)
                    {
                        if (hasAlpha)
                        {
                            if (pixels[pixel + 3] != 0)
                                return true;

                            continue;
                        }

                        bool isColored = pixels[pixel] > blackThreshold || pixels[pixel + 1] > blackThreshold || pixels[pixel + 2] > blackThreshold;
                        if (isColored)
                            return true;
                    }
                }

                return false;
            }

            for (int blockY = firstBlockRow; blockY < firstBlockRow + blockRowCount; blockY++)
            {
                int rowStart = blockY * BlockPixels * rowBytes;
                int firstBlock = blockY * blocksWide;

                for (int blockX = 0; blockX < blocksWide; blockX++)
                {
                    storedBlocks[firstBlock + blockX] = HasContent(rowStart + blockX * BlockRowBytes);
                }
            }
        }

        /// <summary>
        /// Marks one block row's blocks, as <see cref="FindStoredBlocks"/> does, reading 8 bytes, two pixels, at a time.
        /// Needs a little-endian machine, and a black threshold of at most <see cref="MaxEightByteThreshold"/> for an opaque video.
        /// </summary>
        static unsafe void MarkBlockRowEightBytes(byte[] pixels, int rowBytes, int rowStart, int blocksWide, bool hasAlpha, int blackThreshold, bool[] storedBlocks, int firstBlock)
        {
            // Two pixels, r g b a r g b a, as a little-endian 8-byte number: byte 0 is the first pixel's r.
            const ulong AlphaBytes = 0xFF000000FF000000;
            const ulong ColorBytes = 0x00FFFFFF00FFFFFF;
            const ulong ColorHighBits = 0x0080808000808080;

            // Adding 127 - threshold to a color byte up to 127 sets its high bit exactly when the byte is above the threshold.
            // A byte of 128 or more has its high bit set already, and or-ing the bytes back in counts it. Its carry may set the next
            // byte's high bit too, which changes nothing, since the block holds content either way. Alpha is cleared first, so it
            // never carries into a color byte.
            ulong addToEachByte = 0x0101010101010101UL * (ulong)(MaxEightByteThreshold - blackThreshold);

            fixed (byte* frame = pixels)
            {
                for (int blockX = 0; blockX < blocksWide; blockX++)
                {
                    byte* block = frame + rowStart + blockX * BlockRowBytes;
                    bool hasContent = false;

                    for (int row = 0; row < BlockPixels; row++)
                    {
                        ulong* pairs = (ulong*)(block + row * rowBytes);
                        ulong first = pairs[0];
                        ulong second = pairs[1];

                        if (hasAlpha)
                        {
                            hasContent = ((first | second) & AlphaBytes) != 0;
                        }
                        else
                        {
                            ulong firstColor = first & ColorBytes;
                            ulong secondColor = second & ColorBytes;
                            ulong highBits = ((firstColor + addToEachByte) | firstColor | (secondColor + addToEachByte) | secondColor) & ColorHighBits;
                            hasContent = highBits != 0;
                        }

                        if (hasContent)
                            break;
                    }

                    storedBlocks[firstBlock + blockX] = hasContent;
                }
            }
        }

        /// <summary>
        /// Turns per-block stored flags into the block map's run lengths, starting with an empty run.
        /// </summary>
        public static void GetRuns(bool[] storedBlocks, List<int> runs)
        {
            runs.Clear();

            bool runIsStored = false;
            int runLength = 0;

            for (int i = 0; i < storedBlocks.Length; i++)
            {
                if (storedBlocks[i] == runIsStored)
                {
                    runLength++;
                    continue;
                }

                runs.Add(runLength);
                runIsStored = storedBlocks[i];
                runLength = 1;
            }

            runs.Add(runLength);
        }

        /// <summary>
        /// Writes the block map for <paramref name="storedBlocks"/> to <paramref name="output"/> and returns its size in bytes.
        /// </summary>
        /// <param name="storedBlocks">One flag per block, true for a stored block.</param>
        /// <param name="output">The stream the block map goes to.</param>
        /// <param name="runs">A list to build the runs in, so a caller that writes many frames can reuse one. Null makes a new one.</param>
        public static int Write(bool[] storedBlocks, Stream output, List<int> runs = null)
        {
            if (runs == null)
                runs = new List<int>();

            GetRuns(storedBlocks, runs);
            return WriteRuns(runs, output);
        }

        /// <summary>
        /// Writes the block map of <paramref name="runs"/>, as <see cref="GetRuns"/> makes them, to <paramref name="output"/>
        /// and returns its size in bytes.
        /// </summary>
        public static int WriteRuns(List<int> runs, Stream output)
        {
            int byteCount = 0;

            for (int i = 0; i < runs.Count; i++)
            {
                byteCount += VariableLengthInteger.Write(runs[i], output);
            }

            return byteCount;
        }

        /// <summary>
        /// Reads the block map at the start of one frame's data and returns where the frame's stored blocks start.
        /// </summary>
        /// <param name="frameData">One frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameDataLength">The number of bytes in <paramref name="frameData"/> that belong to the frame.</param>
        /// <param name="blockCount">The frame's block count, which the runs must add up to.</param>
        /// <param name="storedBlocks">Receives one flag per block, true for a stored block. May be null to only find the map's end.</param>
        public static int Read(byte[] frameData, int frameDataLength, int blockCount, bool[] storedBlocks)
        {
            int cursor = 0;
            int block = 0;
            bool runIsStored = false;

            while (block < blockCount)
            {
                int run = VariableLengthInteger.Read(frameData, ref cursor, frameDataLength);
                bool isValidRun = run >= 0 && run <= blockCount - block;
                if (!isValidRun)
                    throw new InvalidDataException($"The block map holds a run of {run}, outside the frame's remaining {blockCount - block} blocks.");

                if (storedBlocks != null)
                {
                    for (int i = block; i < block + run; i++)
                    {
                        storedBlocks[i] = runIsStored;
                    }
                }

                block += run;
                runIsStored = !runIsStored;
            }

            return cursor;
        }

        /// <summary>
        /// Rebuilds the full compressed frame a texture expects from one frame's data:
        /// each stored block goes back in its place, and <paramref name="emptyBlock"/> fills every other block.
        /// Throws <see cref="InvalidDataException"/> when the block map and the stored blocks don't fill the frame's data exactly.
        /// </summary>
        /// <param name="frameData">One frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameDataLength">The number of bytes in <paramref name="frameData"/> that belong to the frame.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="emptyBlock">The compressed bytes of one empty block. Its length is the block size.</param>
        /// <param name="destination">Receives the full frame. Must hold <paramref name="blockCount"/> blocks.</param>
        public static void Expand(byte[] frameData, int frameDataLength, int blockCount, byte[] emptyBlock, byte[] destination)
        {
            int blockSize = emptyBlock.Length;

            if (destination.Length < blockCount * blockSize)
                throw new ArgumentException($"A frame of {blockCount} blocks of {blockSize} bytes needs {blockCount * blockSize} bytes, but got {destination.Length}.", nameof(destination));

            int mapEnd = Read(frameData, frameDataLength, blockCount, null);
            int mapCursor = 0;
            int blockCursor = mapEnd;
            int block = 0;
            bool runIsStored = false;

            while (block < blockCount)
            {
                int run = VariableLengthInteger.Read(frameData, ref mapCursor, mapEnd);

                if (runIsStored)
                {
                    int runBytes = run * blockSize;
                    if (blockCursor + runBytes > frameDataLength)
                        throw new InvalidDataException("The frame's data ends before its last stored block.");

                    Buffer.BlockCopy(frameData, blockCursor, destination, block * blockSize, runBytes);
                    blockCursor += runBytes;
                }
                else
                {
                    for (int i = block; i < block + run; i++)
                    {
                        Buffer.BlockCopy(emptyBlock, 0, destination, i * blockSize, blockSize);
                    }
                }

                block += run;
                runIsStored = !runIsStored;
            }

            bool fillsFrameData = blockCursor == frameDataLength;
            if (!fillsFrameData)
                throw new InvalidDataException($"The frame's block map and stored blocks take {blockCursor} bytes, but the frame holds {frameDataLength}.");
        }

        /// <summary>The number of ints <see cref="GetStoredRuns"/> writes per stored run: first block, block count, first stored block.</summary>
        public const int IntsPerRun = 3;

        /// <summary>
        /// Lists one frame's stored runs, so a caller can place the stored blocks without rebuilding the full frame:
        /// for each run of stored blocks, its first block, its block count, and the index of its first block among the frame's stored blocks.
        /// Returns the number of runs. Throws <see cref="InvalidDataException"/> when the block map and the stored blocks don't fill
        /// the frame's data exactly, as <see cref="Expand"/> does.
        /// </summary>
        /// <param name="frameData">One frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameDataLength">The number of bytes in <paramref name="frameData"/> that belong to the frame.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="blockSize">The bytes of one compressed block.</param>
        /// <param name="runs">
        /// Receives <see cref="IntsPerRun"/> ints per run. Replaced with a larger array when the runs don't fit, so a caller can keep one array per frame buffer. Left as it is, even null, for a frame with no stored block.
        /// </param>
        /// <param name="storedStart">Receives where the stored blocks start in <paramref name="frameData"/>: the end of the block map.</param>
        public static int GetStoredRuns(byte[] frameData, int frameDataLength, int blockCount, int blockSize, ref int[] runs, out int storedStart)
        {
            int mapEnd = Read(frameData, frameDataLength, blockCount, null);
            int cursor = 0;
            int block = 0;
            int storedBlocks = 0;
            int runCount = 0;
            bool runIsStored = false;

            while (block < blockCount)
            {
                int run = VariableLengthInteger.Read(frameData, ref cursor, mapEnd);
                bool isStoredRun = runIsStored && run > 0;

                if (isStoredRun)
                {
                    int needed = (runCount + 1) * IntsPerRun;
                    if (runs == null || runs.Length < needed)
                        Array.Resize(ref runs, Math.Max(needed, runs == null ? 0 : runs.Length * 2));

                    runs[runCount * IntsPerRun] = block;
                    runs[runCount * IntsPerRun + 1] = run;
                    runs[runCount * IntsPerRun + 2] = storedBlocks;
                    runCount++;
                    storedBlocks += run;
                }

                block += run;
                runIsStored = !runIsStored;
            }

            long storedEnd = mapEnd + (long)storedBlocks * blockSize;
            if (storedEnd != frameDataLength)
                throw new InvalidDataException($"The frame's block map and stored blocks take {storedEnd} bytes, but the frame holds {frameDataLength}.");

            storedStart = mapEnd;
            return runCount;
        }

        static void CheckBlockAligned(int width, int height)
        {
            bool isBlockAligned = width > 0 && height > 0 && width % BlockPixels == 0 && height % BlockPixels == 0;

            if (!isBlockAligned)
                throw new ArgumentException($"A frame's width and height must be positive multiples of {BlockPixels}, but got {width}x{height}.");
        }
    }
}
