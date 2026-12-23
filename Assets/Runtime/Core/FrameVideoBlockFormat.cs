using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Describes a block format: its texture format, its block's size in pixels and bytes, whether it keeps alpha, and which passes suit it.
    /// </summary>
    /// <remarks>
    /// Code asks this type which format a stream holds, not an alpha flag or a block size, so a new format is one more entry here.
    /// It keys on Unity's <c>TextureFormat</c> as a number, as Core must stay free of Unity. A stream records only the texture format,
    /// and <see cref="TryOf"/> turns it back into the format.
    /// </remarks>
    public readonly struct FrameVideoBlockFormat : IEquatable<FrameVideoBlockFormat>
    {
        /// <summary>The numeric value of Unity's <c>TextureFormat</c>.</summary>
        public readonly int textureFormat;

        /// <summary>The format's short name, for logs and the inspector.</summary>
        public readonly string name;

        /// <summary>The width of a block, in pixels.</summary>
        public readonly int blockWidth;

        /// <summary>The height of a block, in pixels.</summary>
        public readonly int blockHeight;

        /// <summary>The size of a compressed block, in bytes.</summary>
        public readonly int blockBytes;

        /// <summary>
        /// True when the format keeps alpha. A block is then empty when all its pixels have an alpha of 0, and the bake keeps the source's alpha.
        /// False for an opaque format. A block is then empty when all its pixels are at or below the black threshold, and the bake makes them opaque.
        /// </summary>
        public readonly bool hasAlpha;

        /// <summary>True when the format stores light above 1, as BC6H does. It is false for every format so far.</summary>
        public readonly bool isHdr;

        /// <summary>True when the bake's <see cref="FrameVideoBc1Rdo"/> pass may rewrite the format's blocks: BC1 only.</summary>
        public readonly bool supportsBc1Rdo;

        /// <summary>BC1 (DXT1): 8 bytes per 4x4 block, opaque. Unity's <c>TextureFormat.DXT1</c>.</summary>
        public static readonly FrameVideoBlockFormat Bc1 = new FrameVideoBlockFormat(FrameVideoStreamFormat.Bc1TextureFormat, "BC1", 4, 4, 8, false, false, true);

        /// <summary>BC7: 16 bytes per 4x4 block, with alpha. Unity's <c>TextureFormat.BC7</c>.</summary>
        public static readonly FrameVideoBlockFormat Bc7 = new FrameVideoBlockFormat(FrameVideoStreamFormat.Bc7TextureFormat, "BC7", 4, 4, 16, true, false, false);

        /// <summary>ETC2 RGB: 8 bytes per 4x4 block, opaque. Unity's <c>TextureFormat.ETC2_RGB</c>.</summary>
        public static readonly FrameVideoBlockFormat Etc2Rgb = new FrameVideoBlockFormat(FrameVideoStreamFormat.Etc2RgbTextureFormat, "ETC2 RGB", 4, 4, 8, false, false, false);

        /// <summary>
        /// ETC2 RGBA8: 16 bytes per 4x4 block, an EAC alpha block and then an ETC2 RGB block. Unity's <c>TextureFormat.ETC2_RGBA8</c>.
        /// </summary>
        public static readonly FrameVideoBlockFormat Etc2Rgba = new FrameVideoBlockFormat(FrameVideoStreamFormat.Etc2RgbaTextureFormat, "ETC2 RGBA8", 4, 4, 16, true, false, false);

        /// <summary>
        /// The ASTC footprints that a stream may hold one day, in pixels on a side. Unity's <c>TextureFormat.ASTC_4x4</c> to <c>ASTC_8x8</c>.
        /// </summary>
        static readonly int[] AstcSizes = { 4, 5, 6, 8 };

        FrameVideoBlockFormat(int textureFormat, string name, int blockWidth, int blockHeight, int blockBytes, bool hasAlpha, bool isHdr, bool supportsBc1Rdo)
        {
            this.textureFormat = textureFormat;
            this.name = name;
            this.blockWidth = blockWidth;
            this.blockHeight = blockHeight;
            this.blockBytes = blockBytes;
            this.hasAlpha = hasAlpha;
            this.isHdr = isHdr;
            this.supportsBc1Rdo = supportsBc1Rdo;
        }

        /// <summary>
        /// Returns an ASTC format with 16 bytes per block of <paramref name="size"/> by <paramref name="size"/> pixels, with or without alpha.
        /// The opaque and the alpha format share one texture format, so they are equal.
        /// Only <see cref="hasAlpha"/> and <see cref="EmptyBlock"/> differ.
        /// </summary>
        /// <param name="size">
        /// The side of the footprint in pixels, 4, 5, 6 or 8. Any other size throws <see cref="ArgumentOutOfRangeException"/>.
        /// </param>
        /// <param name="hasAlpha">True for a video with alpha, false for an opaque one.</param>
        public static FrameVideoBlockFormat Astc(int size, bool hasAlpha)
        {
            int index = Array.IndexOf(AstcSizes, size);
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(size), size, "An ASTC footprint here is 4, 5, 6 or 8 pixels on a side.");

            return new FrameVideoBlockFormat(FrameVideoStreamFormat.Astc4x4TextureFormat + index, $"ASTC {size}x{size}", size, size, 16, hasAlpha, false, false);
        }

        /// <summary>
        /// Finds the format that a stream's <paramref name="textureFormat"/> names. Returns false for a texture format that a stream can't hold.
        /// </summary>
        /// <remarks>
        /// Returns the ASTC format with alpha, because ASTC's texture format doesn't say whether the video has alpha.
        /// A stream records its own empty block, so a reader never needs the opaque one.
        /// Finds only 4x4 blocks, because the block map and the stream reader count 4x4 blocks and would misread larger ones.
        /// </remarks>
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

            if (textureFormat == Etc2Rgb.textureFormat)
            {
                format = Etc2Rgb;
                return true;
            }

            if (textureFormat == Etc2Rgba.textureFormat)
            {
                format = Etc2Rgba;
                return true;
            }

            if (textureFormat == FrameVideoStreamFormat.Astc4x4TextureFormat)
            {
                format = Astc(4, true);
                return true;
            }

            format = default;
            return false;
        }

        /// <summary>
        /// Returns the compressed block that fills a frame's empty blocks: opaque black in an opaque format, transparent black in a format with alpha.
        /// The bake writes this constant instead of compressing an empty block, so the empty block is the same whatever the compressor.
        /// Throws <see cref="InvalidOperationException"/> for a format without one.
        /// </summary>
        public byte[] EmptyBlock()
        {
            // Both BC1 endpoints and every index at 0 decode to opaque black.
            if (textureFormat == Bc1.textureFormat)
                return new byte[8];

            // BC7 mode 6 (a 1 after six 0 bits), with every endpoint, p-bit and index at 0, decodes to (0, 0, 0, 0).
            if (textureFormat == Bc7.textureFormat)
            {
                byte[] block = new byte[16];
                block[0] = 0x40;
                return block;
            }

            if (textureFormat == Etc2Rgb.textureFormat)
                return Etc2Black();

            // The EAC alpha block comes first, then the ETC2 color block.
            if (textureFormat == Etc2Rgba.textureFormat)
            {
                // Alpha base 0 with every 3-bit index at 0 gives 0 + (-3), clamped to 0.
                byte[] block = new byte[16];
                // Multiplier 1 and table 0, because decoders may treat a multiplier of 0 differently.
                block[1] = 0x10;
                Buffer.BlockCopy(Etc2Black(), 0, block, 8, 8);
                return block;
            }

            // Use one void-extent block for every footprint, because its layout doesn't depend on the block's size.
            if (IsAstc)
                return AstcVoidExtent(0, 0, 0, hasAlpha ? (ushort)0 : ushort.MaxValue);

            throw new InvalidOperationException($"The format {name} has no empty block.");
        }

        bool IsAstc => textureFormat >= FrameVideoStreamFormat.Astc4x4TextureFormat && textureFormat < FrameVideoStreamFormat.Astc4x4TextureFormat + AstcSizes.Length;

        /// <summary>Returns an ETC2 RGB block of opaque black.</summary>
        /// <remarks>
        /// The 64 bits are big-endian. Bytes 0 to 3 at 0 are individual mode (diff and flip bits 0), with both base colors 0
        /// and both table codewords 0, whose modifiers are +-2 and +-8. Bytes 4 and 5 are the index msb plane, and bytes 6 and 7 the lsb plane.
        /// All 1s pick index 11, which is -8, so every pixel is 0 - 8, clamped to 0. Eight zero bytes would pick +2 and decode to (2, 2, 2).
        /// </remarks>
        static byte[] Etc2Black()
        {
            return new byte[] { 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF };
        }

        /// <summary>Returns an LDR ASTC void-extent block of one color, given as 16-bit UNORM channels.</summary>
        /// <remarks>
        /// Bits 0 to 8 are 1 1111 1100 (0x1FC), which marks a void extent. Bit 9 is 0 for LDR, and bits 10 and 11 are reserved 1s.
        /// Bits 12 to 63 are four 13-bit extent coordinates, all 1s for "the whole block".
        /// Bytes 8 to 15 hold R, G, B and A, little-endian. The layout doesn't depend on the footprint.
        /// </remarks>
        public static byte[] AstcVoidExtent(ushort r, ushort g, ushort b, ushort a)
        {
            byte[] block = { 0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0 };
            ushort[] channels = { r, g, b, a };
            for (int i = 0; i < channels.Length; i++)
            {
                block[8 + 2 * i] = (byte)channels[i];
                block[9 + 2 * i] = (byte)(channels[i] >> 8);
            }

            return block;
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
