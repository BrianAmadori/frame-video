namespace Brian.FrameVideo
{
    /// <summary>
    /// The start of a frame video stream file: what the frames are, and where each one lives in the file.
    /// </summary>
    public sealed class FrameVideoStreamHeader
    {
        /// <summary>The stream format version the file was written with. <see cref="FrameVideoStreamWriter"/> writes <see cref="FrameVideoStreamFormat.Version"/>.</summary>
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

        /// <summary>
        /// How the file packs each frame's data: <see cref="FrameVideoStreamFormat.CompressionNone"/>, <see cref="FrameVideoStreamFormat.CompressionLz4"/>
        /// or <see cref="FrameVideoStreamFormat.CompressionBoludin"/>. A version 1 file reads as <see cref="FrameVideoStreamFormat.CompressionNone"/>.
        /// </summary>
        public int compression;

        /// <summary>
        /// The video's word tables when <see cref="compression"/> is <see cref="FrameVideoStreamFormat.CompressionBoludin"/>, else null.
        /// They load once with the header, so a seek still reads one frame.
        /// </summary>
        public FrameVideoBoludinTables boludinTables;

        /// <summary>The compressed bytes of the block that fills every block a frame doesn't store.</summary>
        public byte[] emptyBlock;

        /// <summary>
        /// Each frame's offset in bytes from <see cref="frameDataStart"/>. A frame that repeats the frame before it has that frame's offset and sizes,
        /// so offsets don't always rise.
        /// </summary>
        public long[] frameOffsets;

        /// <summary>Each frame's size in bytes in the file. It equals the frame's <see cref="frameSizes"/> entry when the file stores the frame unpacked.</summary>
        public int[] packedFrameSizes;

        /// <summary>Each frame's size in bytes unpacked: its block map plus its stored blocks.</summary>
        public int[] frameSizes;

        /// <summary>The offset in the file where the first frame starts, right after the header and the frame table.</summary>
        public long frameDataStart;

        /// <summary>The number of 4x4 blocks in one frame.</summary>
        public int blockCount => FrameVideoBlockMap.BlockCount(width, height);

        /// <summary>The size in bytes of one full frame, as the texture expects it.</summary>
        public int expandedFrameSize => blockCount * blockSize;

        /// <summary>The size in bytes of the largest frame unpacked, which a buffer for <see cref="FrameVideoStreamFormat.UnpackFrame"/> must hold.</summary>
        public int largestFrameSize => Largest(frameSizes);

        /// <summary>The size in bytes of the largest frame in the file.</summary>
        public int largestPackedFrameSize => Largest(packedFrameSizes);

        /// <summary>
        /// The size in bytes a buffer for <see cref="FrameVideoStreamFormat.ReadFrame"/> must hold: the largest frame in the file,
        /// plus <see cref="FrameVideoBoludin.Slack"/> spare bytes in a Boludin stream, which its decoders read past a frame.
        /// </summary>
        public int packedBufferSize => largestPackedFrameSize + (compression == FrameVideoStreamFormat.CompressionBoludin ? FrameVideoBoludin.Slack : 0);

        static int Largest(int[] sizes)
        {
            int largest = 0;

            for (int i = 0; i < sizes.Length; i++)
            {
                if (sizes[i] > largest)
                    largest = sizes[i];
            }

            return largest;
        }
    }
}
