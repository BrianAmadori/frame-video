using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Turns a chunk's pixels into compressed blocks of one format. The bake encodes every chunk through one, on the main thread.
    /// </summary>
    interface IFrameVideoBlockEncoder : IDisposable
    {
        /// <summary>The format the encoder writes.</summary>
        FrameVideoBlockFormat format { get; }

        /// <summary>
        /// Encodes <paramref name="chunk"/> and writes its blocks into <paramref name="blocks"/> in slot order, <see cref="FrameVideoBlockFormat.blockBytes"/>
        /// per packed block.
        /// </summary>
        void Encode(FrameVideoChunk chunk, byte[] blocks);
    }

    /// <summary>Picks the encoder a bake uses for a format. Every bake asks here.</summary>
    static class FrameVideoBlockEncoders
    {
        /// <summary>A new encoder to <paramref name="format"/>, which the caller disposes: Unity's compressor for BC1 and BC7.</summary>
        public static IFrameVideoBlockEncoder For(FrameVideoBlockFormat format)
        {
            return new FrameVideoChunkCompressor(format);
        }
    }
}
