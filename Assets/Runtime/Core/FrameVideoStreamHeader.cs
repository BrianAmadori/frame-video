using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The start of a frame video stream file: what the frames are, and where each one lives in the file.
    /// </summary>
    public sealed class FrameVideoStreamHeader
    {
        /// <summary>
        /// The stream format version the file was written with. <see cref="FrameVideoStreamWriter"/> writes <see cref="FrameVideoStreamFormat.Version"/>
        /// for a stream with motion and <see cref="FrameVideoStreamFormat.VersionWithoutMotion"/> for one without.
        /// </summary>
        public int version = FrameVideoStreamFormat.VersionWithoutMotion;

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

        /// <summary>The offset in the file where the first frame starts, right after the header, the frame table and, in a motion stream, the motion table.</summary>
        public long frameDataStart;

        /// <summary>
        /// From version 5: <see cref="FrameVideoStreamFormat.MotionFlagHasMotion"/> when the stream stores a motion field per pair of neighboring frames.
        /// 0 in older versions.
        /// </summary>
        public int motionFlags;

        /// <summary>How many decoded frames each stored frame stands for, when the stream has motion. The shader rebuilds the ones in between.</summary>
        public int motionInterval;

        /// <summary>The motion field's block size in pixels, 8 or 16, when the stream has motion.</summary>
        public int motionBlockSize;

        /// <summary>The longest motion the bake searched for, in pixels between two stored frames, when the stream has motion. Recorded for the inspector.</summary>
        public int motionSearchRange;

        /// <summary>
        /// The number of decoded frames the stored frames stand for, when the stream has motion. The stream stores every <see cref="motionInterval"/>-th
        /// of them and the last one, and lasts as long as they do: see <see cref="FrameVideoTiming.MotionPositionAt"/>.
        /// </summary>
        public int motionSourceFrameCount;

        /// <summary>The offset in the file where the motion fields start, after the last frame's data.</summary>
        public long motionDataStart;

        /// <summary>Each pair's offset in bytes from <see cref="motionDataStart"/>. Pair k runs from frame k to frame k + 1.</summary>
        public long[] motionOffsets = new long[0];

        /// <summary>Each pair's size in bytes in the file. 0 is an empty field, which crossfades everywhere. <see cref="motionFieldSize"/> is a field stored unpacked.</summary>
        public int[] motionPackedSizes = new int[0];

        /// <summary>True when the stream stores motion fields.</summary>
        public bool hasMotion => (motionFlags & FrameVideoStreamFormat.MotionFlagHasMotion) != 0;

        /// <summary>The number of motion fields: one per pair of neighboring frames. 0 without motion.</summary>
        public int motionPairCount => hasMotion ? Math.Max(0, frameCount - 1) : 0;

        /// <summary>The motion field's width in blocks, over the padded frame.</summary>
        public int motionGridWidth => hasMotion ? FrameVideoMotion.GridSize(width, motionBlockSize) : 0;

        /// <summary>The motion field's height in blocks, over the padded frame.</summary>
        public int motionGridHeight => hasMotion ? FrameVideoMotion.GridSize(height, motionBlockSize) : 0;

        /// <summary>The size in bytes of one motion field unpacked: the x plane, the y plane, then one bit per block.</summary>
        public int motionFieldSize => hasMotion ? FrameVideoMotion.FieldSize(motionGridWidth * motionGridHeight) : 0;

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

        /// <summary>
        /// Returns a copy of every field, with its own arrays, so a pass that writes a new stream of the same frames, as the Boludin pass does,
        /// starts from all of the source's layout and changes only the fields it owns. A field added later is copied without a change here.
        /// The word tables are shared: nothing changes them once built.
        /// </summary>
        public FrameVideoStreamHeader Clone()
        {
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
