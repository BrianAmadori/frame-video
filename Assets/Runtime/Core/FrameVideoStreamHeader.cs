using System;

namespace Brian.FrameVideo
{
    /// <summary>The start of a stream file. Says what the frames are, and where each one starts.</summary>
    public sealed class FrameVideoStreamHeader
    {
        /// <summary>
        /// The stream format version of the file. New files use <see cref="FrameVideoStreamFormat.Version"/> with motion,
        /// and <see cref="FrameVideoStreamFormat.VersionWithoutMotion"/> without it.
        /// </summary>
        public int version = FrameVideoStreamFormat.VersionWithoutMotion;

        /// <summary>The width of a frame and its texture in pixels, padded to a multiple of 4.</summary>
        public int width;

        /// <summary>The height of a frame and its texture in pixels, padded to a multiple of 4.</summary>
        public int height;

        /// <summary>The width of the source picture inside the padded frame, from its left edge.</summary>
        public int contentWidth;

        /// <summary>The height of the source picture inside the padded frame, from its bottom edge.</summary>
        public int contentHeight;

        /// <summary>The number of frames that the stream stores.</summary>
        public int frameCount;

        /// <summary>The playback rate of the stored frames. With motion, it is the decode rate divided by <see cref="motionInterval"/>.</summary>
        public float framesPerSecond;

        /// <summary>The compressed texture format of every block, as the numeric value of Unity's <c>TextureFormat</c>.</summary>
        public int textureFormat;

        /// <summary>The size in bytes of one compressed 4x4 block: 8 for BC1, 16 for BC7.</summary>
        public int blockSize;

        /// <summary>
        /// How the file packs its frames: <see cref="FrameVideoStreamFormat.CompressionNone"/>, <see cref="FrameVideoStreamFormat.CompressionLz4"/>
        /// or <see cref="FrameVideoStreamFormat.CompressionBoludin"/>. Always <see cref="FrameVideoStreamFormat.CompressionNone"/> in version 1.
        /// </summary>
        public int compression;

        /// <summary>The word tables of a Boludin stream, null otherwise. They load once, with the header.</summary>
        public FrameVideoBoludinTables boludinTables;

        /// <summary>The compressed empty block, which fills every block that a frame doesn't store.</summary>
        public byte[] emptyBlock;

        /// <summary>
        /// Each frame's offset in bytes from <see cref="frameDataStart"/>. A held frame has the offset of the frame before it.
        /// </summary>
        public long[] frameOffsets;

        /// <summary>Each frame's size in the file, in bytes. Equal to its size in <see cref="frameSizes"/> when stored unpacked.</summary>
        public int[] packedFrameSizes;

        /// <summary>Each frame's unpacked size in bytes: its block map plus its stored blocks.</summary>
        public int[] frameSizes;

        /// <summary>The offset in bytes of the first frame, after the header and its tables.</summary>
        public long frameDataStart;

        /// <summary>
        /// <see cref="FrameVideoStreamFormat.MotionFlagHasMotion"/> when the stream stores motion fields, 0 otherwise. Always 0 before version 5.
        /// </summary>
        public int motionFlags;

        /// <summary>How many decoded frames each stored frame stands for, when the stream has motion.</summary>
        public int motionInterval;

        /// <summary>The size of a motion block in pixels, 8 or 16, when the stream has motion.</summary>
        public int motionBlockSize;

        /// <summary>The longest motion that the bake searched for, in pixels between two stored frames. Playback doesn't use it.</summary>
        public int motionSearchRange;

        /// <summary>The number of decoded frames, when the stream has motion. The video lasts as long as all of them.</summary>
        public int motionSourceFrameCount;

        /// <summary>The offset in bytes of the motion fields, which follow the last frame.</summary>
        public long motionDataStart;

        /// <summary>Each motion field's offset in bytes from <see cref="motionDataStart"/>. Field k goes from frame k to frame k + 1.</summary>
        public long[] motionOffsets = new long[0];

        /// <summary>
        /// Each motion field's size in the file, in bytes. An empty field (0) crossfades everywhere,
        /// and <see cref="motionFieldSize"/> is an unpacked one.
        /// </summary>
        public int[] motionPackedSizes = new int[0];

        /// <summary>True when the stream stores motion fields.</summary>
        public bool hasMotion => (motionFlags & FrameVideoStreamFormat.MotionFlagHasMotion) != 0;

        /// <summary>The number of motion fields, one per motion pair. 0 without motion.</summary>
        public int motionPairCount => hasMotion ? Math.Max(0, frameCount - 1) : 0;

        /// <summary>The width of the padded frame in motion blocks.</summary>
        public int motionGridWidth => hasMotion ? FrameVideoMotion.GridSize(width, motionBlockSize) : 0;

        /// <summary>The height of the padded frame in motion blocks.</summary>
        public int motionGridHeight => hasMotion ? FrameVideoMotion.GridSize(height, motionBlockSize) : 0;

        /// <summary>The unpacked size of a motion field, in bytes.</summary>
        public int motionFieldSize => hasMotion ? FrameVideoMotion.FieldSize(motionGridWidth * motionGridHeight) : 0;

        /// <summary>The number of 4x4 blocks in one frame.</summary>
        public int blockCount => FrameVideoBlockMap.BlockCount(width, height);

        /// <summary>The size in bytes of a full frame, the way the texture needs it.</summary>
        public int expandedFrameSize => blockCount * blockSize;

        /// <summary>
        /// The size in bytes of the largest unpacked frame, which a buffer for <see cref="FrameVideoStreamFormat.UnpackFrame"/> must hold.
        /// </summary>
        public int largestFrameSize => Largest(frameSizes);

        /// <summary>The size in bytes of the largest frame in the file.</summary>
        public int largestPackedFrameSize => Largest(packedFrameSizes);

        /// <summary>
        /// How many bytes a buffer for <see cref="FrameVideoStreamFormat.ReadFrame"/> must hold.
        /// Boludin needs <see cref="FrameVideoBoludin.Slack"/> more, because its decoders read past the frame.
        /// </summary>
        public int packedBufferSize => largestPackedFrameSize + (compression == FrameVideoStreamFormat.CompressionBoludin ? FrameVideoBoludin.Slack : 0);

        /// <summary>Returns a copy with its own arrays. It shares the word tables, because they never change.</summary>
        public FrameVideoStreamHeader Clone()
        {
            // Copy any new array below too, or both headers would share it.
            FrameVideoStreamHeader copy = (FrameVideoStreamHeader)MemberwiseClone();
            copy.emptyBlock = CopyOf(emptyBlock);
            copy.frameOffsets = CopyOf(frameOffsets);
            copy.packedFrameSizes = CopyOf(packedFrameSizes);
            copy.frameSizes = CopyOf(frameSizes);
            copy.motionOffsets = CopyOf(motionOffsets);
            copy.motionPackedSizes = CopyOf(motionPackedSizes);
            return copy;
        }

        static T[] CopyOf<T>(T[] array)
        {
            return array != null ? (T[])array.Clone() : null;
        }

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
