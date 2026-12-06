using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Compresses a bake's chunks to BC1 or BC7 with Unity's compressor, <see cref="EditorUtility.CompressTexture"/>.
    /// It takes a Texture2D, so call it from the main thread.
    /// </summary>
    static class FrameVideoChunkCompressor
    {
        /// <summary>
        /// Compresses <paramref name="chunk"/> to <paramref name="textureFormat"/> and returns its blocks in slot order,
        /// one block of <paramref name="blockSize"/> bytes per packed block.
        /// </summary>
        public static byte[] Compress(FrameVideoChunk chunk, TextureFormat textureFormat, int blockSize)
        {
            int pixelBytes = chunk.width * chunk.height * 4;
            byte[] pixels = chunk.pixels;

            // LoadRawTextureData takes exactly the texture's size, and a buffer may be longer than a last, shorter chunk.
            if (pixels.Length != pixelBytes)
            {
                pixels = new byte[pixelBytes];
                Buffer.BlockCopy(chunk.pixels, 0, pixels, 0, pixelBytes);
            }

            Texture2D texture = new Texture2D(chunk.width, chunk.height, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

            try
            {
                texture.LoadRawTextureData(pixels);
                EditorUtility.CompressTexture(texture, textureFormat, TextureCompressionQuality.Normal);

                byte[] blocks = texture.GetRawTextureData();
                int expectedSize = FrameVideoBlockMap.BlockCount(chunk.width, chunk.height) * blockSize;
                bool isExpectedFormat = texture.format == textureFormat && blocks.Length == expectedSize;
                if (!isExpectedFormat)
                    throw new InvalidDataException($"Unity compressed a {chunk.width}x{chunk.height} chunk to {texture.format}, {blocks.Length} bytes, instead of {textureFormat}, {expectedSize} bytes.");

                Array.Resize(ref blocks, chunk.blockCount * blockSize);
                return blocks;
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }
    }
}
