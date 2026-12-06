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
        /// Marks which 4x4 blocks of an RGBA32 frame hold content and must be stored.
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
        /// <param name="storedBlocks">Receives one flag per block, true for a stored block. Must hold <see cref="BlockCount"/> flags.</param>
        public static void FindStoredBlocks(byte[] pixels, int width, int height, bool hasAlpha, int blackThreshold, bool[] storedBlocks)
        {
            int blockCount = BlockCount(width, height);
            int blocksWide = width / BlockPixels;

            if (pixels.Length < width * height * 4)
                throw new ArgumentException($"A {width}x{height} RGBA32 frame needs {width * height * 4} bytes, but got {pixels.Length}.", nameof(pixels));

            if (storedBlocks.Length != blockCount)
                throw new ArgumentException($"A {width}x{height} frame has {blockCount} blocks, but got {storedBlocks.Length} flags.", nameof(storedBlocks));

            Array.Clear(storedBlocks, 0, storedBlocks.Length);

            for (int y = 0; y < height; y++)
            {
                int blockRowStart = (y / BlockPixels) * blocksWide;

                for (int x = 0; x < width; x++)
                {
                    int block = blockRowStart + x / BlockPixels;
                    if (storedBlocks[block])
                        continue;

                    int pixel = (y * width + x) * 4;
                    bool isContent;

                    if (hasAlpha)
                    {
                        isContent = pixels[pixel + 3] != 0;
                    }
                    else
                    {
                        isContent = pixels[pixel] > blackThreshold
                                    || pixels[pixel + 1] > blackThreshold
                                    || pixels[pixel + 2] > blackThreshold;
                    }

                    if (isContent)
                        storedBlocks[block] = true;
                }
            }
        }

        /// <summary>
        /// Turns per-block stored flags into the block map's run lengths, starting with an empty run.
        /// </summary>
        public static void GetRuns(IReadOnlyList<bool> storedBlocks, List<int> runs)
        {
            runs.Clear();

            bool runIsStored = false;
            int runLength = 0;

            for (int i = 0; i < storedBlocks.Count; i++)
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
        public static int Write(IReadOnlyList<bool> storedBlocks, Stream output)
        {
            List<int> runs = new List<int>();
            GetRuns(storedBlocks, runs);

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

        static void CheckBlockAligned(int width, int height)
        {
            bool isBlockAligned = width > 0 && height > 0 && width % BlockPixels == 0 && height % BlockPixels == 0;

            if (!isBlockAligned)
                throw new ArgumentException($"A frame's width and height must be positive multiples of {BlockPixels}, but got {width}x{height}.");
        }
    }
}
