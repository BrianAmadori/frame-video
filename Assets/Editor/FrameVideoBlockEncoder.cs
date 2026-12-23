using System;

namespace Brian.FrameVideo
{
    /// <summary>Compresses the pixels of chunks into blocks of one block format.</summary>
    /// <remarks>Use it from the main thread only.</remarks>
    interface IFrameVideoBlockEncoder : IDisposable
    {
        /// <summary>The block format that the chunks are compressed to.</summary>
        FrameVideoBlockFormat format { get; }

        /// <summary>
        /// Compresses <paramref name="chunk"/> into <paramref name="blocks"/>, in slot order,
        /// with <see cref="FrameVideoBlockFormat.blockBytes"/> bytes per block.
        /// </summary>
        void Encode(FrameVideoChunk chunk, byte[] blocks);
    }

    /// <summary>Picks the encoder for a block format. Get it here, so every bake uses the same one.</summary>
    static class FrameVideoBlockEncoders
    {
        /// <summary>Returns a new encoder for <paramref name="format"/>, which the caller must dispose. It uses Unity's compressor.</summary>
        public static IFrameVideoBlockEncoder For(FrameVideoBlockFormat format)
        {
            return new FrameVideoChunkCompressor(format);
        }
    }
}
