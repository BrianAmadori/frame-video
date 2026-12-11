using System;
using System.IO;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Compresses a bake's chunks to BC1 or BC7 with Unity's compressor, <see cref="EditorUtility.CompressTexture"/>.
    /// It keeps one texture for every chunk, so a chunk allocates nothing. It takes a Texture2D, so use it from the main thread only.
    /// </summary>
    sealed class FrameVideoChunkCompressor : IFrameVideoBlockEncoder
    {
        readonly FrameVideoBlockFormat formatValue;
        readonly TextureFormat textureFormat;
        readonly int blockSize;
        readonly Texture2D texture;

        /// <summary>Starts a compressor to <paramref name="format"/>.</summary>
        public FrameVideoChunkCompressor(FrameVideoBlockFormat format)
        {
            formatValue = format;
            textureFormat = (TextureFormat)format.textureFormat;
            blockSize = format.blockBytes;
            texture = new Texture2D(4, 4, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };
        }

        /// <summary>
        /// Compresses <paramref name="chunk"/> and writes its blocks into <paramref name="blocks"/> in slot order,
        /// one block of the block size per packed block.
        /// </summary>
        public FrameVideoBlockFormat format => formatValue;

        public void Encode(FrameVideoChunk chunk, byte[] blocks)
        {
            int pixelBytes = chunk.width * chunk.height * 4;
            int blockBytes = chunk.blockCount * blockSize;

            if (blocks.Length < blockBytes)
                throw new ArgumentException($"A chunk of {chunk.blockCount} blocks needs {blockBytes} bytes, but got {blocks.Length}.", nameof(blocks));

            // Reinitializing to the chunk's size and format reuses the texture's memory when the size didn't change, as for every full chunk.
            texture.Reinitialize(chunk.width, chunk.height, TextureFormat.RGBA32, false);
            NativeArray<byte>.Copy(chunk.pixels, 0, texture.GetRawTextureData<byte>(), 0, pixelBytes);
            EditorUtility.CompressTexture(texture, textureFormat, TextureCompressionQuality.Normal);

            NativeArray<byte> compressed = texture.GetRawTextureData<byte>();
            int expectedSize = FrameVideoBlockMap.BlockCount(chunk.width, chunk.height) * blockSize;
            bool isExpectedFormat = texture.format == textureFormat && compressed.Length == expectedSize;
            if (!isExpectedFormat)
                throw new InvalidDataException($"Unity compressed a {chunk.width}x{chunk.height} chunk to {texture.format}, {compressed.Length} bytes, instead of {textureFormat}, {expectedSize} bytes.");

            NativeArray<byte>.Copy(compressed, 0, blocks, 0, blockBytes);
        }

        public void Dispose()
        {
            Object.DestroyImmediate(texture);
        }
    }
}
