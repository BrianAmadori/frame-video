namespace Brian.FrameVideo
{
    /// <summary>Unpacks frames, with one method per compression. Derive from it to run the decoders through Burst.</summary>
    /// <remarks>
    /// <see cref="FrameVideoStreamFormat.UnpackFrame(FrameVideoStreamHeader, int, byte[], int, byte[], FrameVideoFrameDecoder)"/> checks
    /// the buffers and the result the same way for any decoder.
    /// </remarks>
    public abstract unsafe class FrameVideoFrameDecoder
    {
        /// <summary>Runs the decoders as managed code.</summary>
        public static readonly FrameVideoFrameDecoder Managed = new ManagedDecoder();

        /// <summary>Unpacks one LZ4 block like <see cref="FrameVideoLz4Decoder.Decode(byte*, int, byte*, int, int)"/>.</summary>
        public abstract int DecodeLz4(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity);

        /// <summary>Unpacks one Boludin frame like <see cref="FrameVideoBoludin.Decode(byte*, int, byte*, int, int, int, uint*)"/>.</summary>
        /// <remarks>The <see cref="FrameVideoBoludin.Slack"/> bytes after the packed frame must be readable.</remarks>
        public abstract int DecodeBoludin(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables);

        sealed class ManagedDecoder : FrameVideoFrameDecoder
        {
            public override int DecodeLz4(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity)
            {
                return FrameVideoLz4Decoder.Decode(source, sourceLength, destination, destinationLength, destinationCapacity);
            }

            public override int DecodeBoludin(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables)
            {
                return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, blockSize, tables);
            }
        }
    }
}
