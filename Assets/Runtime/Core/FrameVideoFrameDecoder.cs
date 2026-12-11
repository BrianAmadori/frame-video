namespace Brian.FrameVideo
{
    /// <summary>
    /// The decoders <see cref="FrameVideoStreamFormat.UnpackFrame(FrameVideoStreamHeader, int, byte[], int, byte[], FrameVideoFrameDecoder)"/> unpacks
    /// a frame with, one per compression. <see cref="Managed"/> runs them as managed code. The runtime's <c>FrameVideoFrameUnpacker</c> passes one
    /// that runs them through Burst and the vector decoders. Unpacking checks the buffers and the result the same way whichever decoder runs.
    /// </summary>
    public abstract unsafe class FrameVideoFrameDecoder
    {
        /// <summary>The decoders as managed code, which Core and the bake use.</summary>
        public static readonly FrameVideoFrameDecoder Managed = new ManagedDecoder();

        /// <summary>Decodes one LZ4 block, as <see cref="FrameVideoLz4Decoder.Decode(byte*, int, byte*, int, int)"/> does.</summary>
        public abstract int DecodeLz4(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity);

        /// <summary>
        /// Unpacks one Boludin frame, as <see cref="FrameVideoBoludin.Decode(byte*, int, byte*, int, int, int, uint*)"/> does.
        /// The <see cref="FrameVideoBoludin.Slack"/> bytes after the packed frame are readable.
        /// </summary>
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
