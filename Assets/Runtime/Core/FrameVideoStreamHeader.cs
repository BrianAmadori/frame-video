namespace Brian.FrameVideo
{
    /// <summary>
    /// The start of a frame video stream file: what the frames are, and where each one lives in the file.
    /// </summary>
    public sealed class FrameVideoStreamHeader
    {
        /// <summary>The stream format version the file was written with.</summary>
        public int version = FrameVideoStreamFormat.Version;

        /// <summary>The frame width in pixels, padded to a multiple of 4. The texture that shows the frames has this width.</summary>
        public int width;

        /// <summary>The frame height in pixels, padded to a multiple of 4. The texture that shows the frames has this height.</summary>
        public int height;

        /// <summary>The width of the source picture inside the padded frame, from its left edge.</summary>
        public int contentWidth;

        /// <summary>The height of the source picture inside the padded frame, from its bottom edge.</summary>
        public int contentHeight;

        /// <summary>The number of frames in the stream.</summary>
        public int frameCount;

        /// <summary>The playback rate the frames were baked at.</summary>
        public float framesPerSecond;

        /// <summary>The compressed texture format of every block, as the numeric value of Unity's <c>TextureFormat</c>.</summary>
        public int textureFormat;

        /// <summary>The size in bytes of one compressed 4x4 block: 8 for BC1, 16 for BC7.</summary>
        public int blockSize;

        /// <summary>The compressed bytes of the block that fills every block a frame doesn't store.</summary>
        public byte[] emptyBlock;

        /// <summary>Each frame's offset in bytes from <see cref="frameDataStart"/>.</summary>
        public long[] frameOffsets;

        /// <summary>Each frame's size in bytes: its block map plus its stored blocks.</summary>
        public int[] frameSizes;

        /// <summary>The offset in the file where the first frame starts, right after the header and the frame table.</summary>
        public long frameDataStart;

        /// <summary>The number of 4x4 blocks in one frame.</summary>
        public int blockCount => FrameVideoBlockMap.BlockCount(width, height);

        /// <summary>The size in bytes of one full frame, as the texture expects it.</summary>
        public int expandedFrameSize => blockCount * blockSize;

        /// <summary>The size in bytes of the largest frame in the file, which a read buffer must hold.</summary>
        public int largestFrameSize
        {
            get
            {
                int largest = 0;

                for (int i = 0; i < frameSizes.Length; i++)
                {
                    if (frameSizes[i] > largest)
                        largest = frameSizes[i];
                }

                return largest;
            }
        }
    }
}
