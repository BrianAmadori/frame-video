using System;
using System.Collections.Generic;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds which blocks of a frame are stored, and writes and reads the block map that lists them.
    /// </summary>
    /// <remarks>
    /// Blocks are numbered in Unity's texture data order: along a row of blocks first, starting at the bottom row.
    /// Block 0 covers pixels x 0..3, y 0..3.
    /// The block map is a list of run lengths that alternate empty and stored blocks. It starts with an empty run, which may be 0 long.
    /// Each length is a <see cref="VariableLengthInteger"/>. The list ends when the runs add up to the frame's block count.
    /// </remarks>
    public static class FrameVideoBlockMap
    {
        /// <summary>The width and height of a block, in pixels.</summary>
        public const int BlockPixels = 4;

        /// <summary>The bytes of one pixel row of a block: 4 RGBA32 pixels.</summary>
        const int BlockRowBytes = BlockPixels * 4;

        /// <summary>The highest black threshold that the 8-byte scan supports. Above it, the scan reads one byte at a time.</summary>
        const int MaxEightByteThreshold = 127;

        /// <summary>
        /// Returns how many blocks a frame has. <paramref name="width"/> and <paramref name="height"/> are in pixels, and must be multiples of 4.
        /// </summary>
        public static int BlockCount(int width, int height)
        {
            CheckBlockAligned(width, height);
            return (width / BlockPixels) * (height / BlockPixels);
        }

        /// <summary>
        /// Marks the stored blocks in some block rows of an RGBA32 frame.
        /// Several threads can mark different block rows at once, because each row has its own pixels and flags.
        /// </summary>
        /// <param name="pixels">The frame's pixels, 4 bytes each (r, g, b, a), from the bottom row up.</param>
        /// <param name="width">The frame's width in pixels, a multiple of 4.</param>
        /// <param name="height">The frame's height in pixels, a multiple of 4.</param>
        /// <param name="hasAlpha">
        /// True for a video with alpha, where a block is empty when all its pixels have an alpha of 0.
        /// False for an opaque video, where a block is empty when all its r, g and b values are at or below <paramref name="blackThreshold"/>.
        /// </param>
        /// <param name="blackThreshold">The brightest channel value that still counts as black in an opaque video.</param>
        /// <param name="storedBlocks">
        /// Receives true for each stored block of those rows. Must hold a flag for every block of the frame (<see cref="BlockCount"/>).
        /// </param>
        /// <param name="firstBlockRow">The first block row to mark. Row 0 is at the bottom of the frame.</param>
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

            // Stop at the first pixel with content, because a stored block usually has one right away.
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
        /// Marks one block row like <see cref="FindStoredBlocks"/>, but reads 8 bytes (two pixels) at a time.
        /// Needs a little-endian machine. In an opaque video, the black threshold can't pass <see cref="MaxEightByteThreshold"/>.
        /// </summary>
        static unsafe void MarkBlockRowEightBytes(byte[] pixels, int rowBytes, int rowStart, int blocksWide, bool hasAlpha, int blackThreshold, bool[] storedBlocks, int firstBlock)
        {
            // Two pixels as one little-endian number: r g b a r g b a, from the low byte up.
            const ulong AlphaBytes = 0xFF000000FF000000;
            const ulong ColorBytes = 0x00FFFFFF00FFFFFF;
            const ulong ColorHighBits = 0x0080808000808080;

            // Adding this to a color byte up to 127 sets its high bit only when the byte is above the threshold.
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
                            // Clear the alpha first, or its carry would reach the next color byte.
                            ulong firstColor = first & ColorBytes;
                            ulong secondColor = second & ColorBytes;
                            // Or the colors back in to count the bytes of 128 and up. An empty block is never marked, because only those bytes carry.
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
        /// Turns the flags of a frame's stored blocks into the run lengths of the block map, starting with an empty run.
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
        /// Writes the block map of <paramref name="storedBlocks"/> to <paramref name="output"/>. Returns its size in bytes.
        /// </summary>
        /// <param name="storedBlocks">One flag per block, true for a stored block.</param>
        /// <param name="output">The stream that receives the block map.</param>
        /// <param name="runs">A list to reuse from frame to frame. Null creates a new one.</param>
        public static int Write(bool[] storedBlocks, Stream output, List<int> runs = null)
        {
            if (runs == null)
                runs = new List<int>();

            GetRuns(storedBlocks, runs);
            return WriteRuns(runs, output);
        }

        /// <summary>
        /// Writes the block map of the <paramref name="runs"/> that <see cref="GetRuns"/> returns to <paramref name="output"/>.
        /// Returns its size in bytes.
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
        /// Reads the block map at the start of a frame's data. Returns where the stored blocks start.
        /// </summary>
        /// <param name="frameData">The frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameDataLength">How many bytes of <paramref name="frameData"/> belong to the frame.</param>
        /// <param name="blockCount">The frame's block count. The runs must add up to it.</param>
        /// <param name="storedBlocks">Receives true for each stored block. Pass null to only find where the map ends.</param>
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
        /// Rebuilds the full compressed frame that a texture needs. Puts each stored block back in its place,
        /// and fills the rest with <paramref name="emptyBlock"/>.
        /// Throws <see cref="InvalidDataException"/> when the block map and the stored blocks don't take up exactly the frame's data.
        /// </summary>
        /// <param name="frameData">The frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameDataLength">How many bytes of <paramref name="frameData"/> belong to the frame.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="emptyBlock">The compressed bytes of one empty block. Its length sets the block size.</param>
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

        /// <summary>How many ints <see cref="GetStoredRuns"/> writes per run: its first block, its block count, and its first stored block.</summary>
        public const int IntsPerRun = 3;

        /// <summary>
        /// Lists the runs of a frame's stored blocks, so the caller can place them without rebuilding the full frame. Returns how many there are.
        /// Throws <see cref="InvalidDataException"/> when the block map and the stored blocks don't take up exactly the frame's data.
        /// </summary>
        /// <param name="frameData">The frame's data: its block map, then its stored blocks.</param>
        /// <param name="frameDataLength">How many bytes of <paramref name="frameData"/> belong to the frame.</param>
        /// <param name="blockCount">The frame's block count.</param>
        /// <param name="blockSize">The bytes of one compressed block.</param>
        /// <param name="runs">
        /// Receives <see cref="IntsPerRun"/> ints per run: its first block in the frame, its block count, and its first block among the stored ones.
        /// A larger array replaces it when the runs don't fit. It stays as it is (even null) when the frame has no stored blocks.
        /// </param>
        /// <param name="storedStart">Receives where the stored blocks start in <paramref name="frameData"/>, which is the end of the block map.</param>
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
