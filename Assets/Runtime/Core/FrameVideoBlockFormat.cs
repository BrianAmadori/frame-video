using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// What a compressed block format is, as far as baking, storing and showing a frame go: its texture format, its block's size in pixels
    /// and bytes, whether it keeps alpha, and which passes suit it. Every "which format is this" question asks it, rather than an alpha flag
    /// or a block size, so a new format is one more entry here.
    /// </summary>
    /// <remarks>
    /// It keys on Unity's <c>TextureFormat</c> as a number, so Core stays free of Unity. A stream records only the texture format,
    /// and <see cref="TryOf"/> turns it back into the descriptor.
    /// </remarks>
    public readonly struct FrameVideoBlockFormat : IEquatable<FrameVideoBlockFormat>
    {
        /// <summary>The numeric value of Unity's <c>TextureFormat</c>.</summary>
        public readonly int textureFormat;

        /// <summary>The format's short name, for logs and the inspector.</summary>
        public readonly string name;

        /// <summary>The width in pixels one block covers.</summary>
        public readonly int blockWidth;

        /// <summary>The height in pixels one block covers.</summary>
        public readonly int blockHeight;

        /// <summary>The size in bytes of one compressed block.</summary>
        public readonly int blockBytes;

        /// <summary>
        /// True when the format keeps alpha: a block is empty when every pixel's alpha is 0, and the bake keeps the source's alpha.
        /// False for an opaque format: a block is empty when every pixel is at or below the black threshold, and the bake makes every pixel opaque.
        /// </summary>
        public readonly bool hasAlpha;

        /// <summary>True when the format stores light above 1, as BC6H does. No format does yet.</summary>
        public readonly bool isHdr;

        /// <summary>True when the bake's <see cref="FrameVideoBc1Rdo"/> pass may rewrite the format's blocks: BC1 only.</summary>
        public readonly bool supportsBc1Rdo;

        /// <summary>True when the <see cref="FrameVideoBc7Rdo"/> pass may rewrite the format's blocks, which is only for BC7.</summary>
        public readonly bool supportsBc7Rdo;

        /// <summary>BC1 (DXT1): 8 bytes per 4x4 block, opaque. Unity's <c>TextureFormat.DXT1</c>.</summary>
        public static readonly FrameVideoBlockFormat Bc1 = new FrameVideoBlockFormat(FrameVideoStreamFormat.Bc1TextureFormat, "BC1", 4, 4, 8, false, false, true, false);

        /// <summary>BC7: 16 bytes per 4x4 block, with alpha. Unity's <c>TextureFormat.BC7</c>.</summary>
        public static readonly FrameVideoBlockFormat Bc7 = new FrameVideoBlockFormat(FrameVideoStreamFormat.Bc7TextureFormat, "BC7", 4, 4, 16, true, false, false, true);

        FrameVideoBlockFormat(int textureFormat, string name, int blockWidth, int blockHeight, int blockBytes, bool hasAlpha, bool isHdr, bool supportsBc1Rdo, bool supportsBc7Rdo)
        {
            this.textureFormat = textureFormat;
            this.name = name;
            this.blockWidth = blockWidth;
            this.blockHeight = blockHeight;
            this.blockBytes = blockBytes;
            this.hasAlpha = hasAlpha;
            this.isHdr = isHdr;
            this.supportsBc1Rdo = supportsBc1Rdo;
            this.supportsBc7Rdo = supportsBc7Rdo;
        }

        /// <summary>
        /// Finds the format a stream's <paramref name="textureFormat"/> names. Returns false for a texture format no stream holds.
        /// </summary>
        public static bool TryOf(int textureFormat, out FrameVideoBlockFormat format)
        {
            if (textureFormat == Bc1.textureFormat)
            {
                format = Bc1;
                return true;
            }

            if (textureFormat == Bc7.textureFormat)
            {
                format = Bc7;
                return true;
            }

            format = default;
            return false;
        }

        /// <summary>
        /// The compressed block that fills a frame's unstored blocks: opaque black in BC1, transparent black in BC7.
        /// The bake writes these constants instead of compressing an empty block, so every compressor gives the same empty block.
        /// </summary>
        public byte[] EmptyBlock()
        {
            // BC1: both endpoints 0 and every index 0 decode to opaque black.
            if (textureFormat == Bc1.textureFormat)
                return new byte[8];

            // BC7 mode 6, the 1 bit after six 0 bits, with every endpoint, p-bit and index 0, decodes to (0, 0, 0, 0).
            if (textureFormat == Bc7.textureFormat)
            {
                byte[] block = new byte[16];
                block[0] = 0x40;
                return block;
            }

            throw new InvalidOperationException($"The format {name} has no empty block.");
        }

        public bool Equals(FrameVideoBlockFormat other)
        {
            return textureFormat == other.textureFormat;
        }

        public override bool Equals(object other)
        {
            return other is FrameVideoBlockFormat format && Equals(format);
        }

        public override int GetHashCode()
        {
            return textureFormat;
        }

        public override string ToString()
        {
            return name ?? "none";
        }
    }
}
