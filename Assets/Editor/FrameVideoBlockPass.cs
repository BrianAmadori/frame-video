namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs a lossy pass such as RDO over each frame's stored blocks, between the encoder and the lossless pass, and may rewrite them in place.
    /// It runs on the packing threads, one frame at a time, just before LZ4 packs the frame.
    /// </summary>
    /// <remarks>
    /// Frames can pass on several threads at once, because a pass touches only the frame that it is given and its own scratch.
    /// The stream doesn't depend on the thread count.
    /// </remarks>
    interface IFrameVideoBlockPass
    {
        /// <summary>
        /// True when the pass reads the pixels that each block was encoded from. The bake then keeps every chunk's pixels until its frames pass,
        /// <see cref="FrameVideoBlockPacker.BlockPixelBytes"/> per block in stream order.
        /// </summary>
        bool needsPixels { get; }

        /// <summary>The scratch bytes that one frame's pass needs. Each packing frame keeps its own.</summary>
        int scratchBytes { get; }

        /// <summary>
        /// Runs the pass over one frame's stored blocks, back to back. Returns how many blocks it gave other bytes.
        /// </summary>
        /// <param name="blocks">The frame's first stored block. The pass may rewrite <paramref name="blockCount"/> blocks from it.</param>
        /// <param name="pixels">The blocks' pixels, when <see cref="needsPixels"/>, otherwise undefined.</param>
        /// <param name="blockCount">How many blocks the frame stores.</param>
        /// <param name="scratch"><see cref="scratchBytes"/> bytes the pass may overwrite.</param>
        unsafe int Apply(byte* blocks, byte* pixels, int blockCount, byte* scratch);
    }

    /// <summary>Runs the BC1 RDO pass through Burst (<see cref="FrameVideoBc1Rdo"/>), at the video's Compression Strength as its lambda.</summary>
    sealed class FrameVideoBc1RdoPass : IFrameVideoBlockPass
    {
        /// <summary>The pass's lambda, above 0.</summary>
        public readonly int lambda;

        public FrameVideoBc1RdoPass(int lambda)
        {
            this.lambda = lambda;
        }

        public bool needsPixels => true;

        public int scratchBytes => FrameVideoBc1Rdo.ScratchBytes;

        public unsafe int Apply(byte* blocks, byte* pixels, int blockCount, byte* scratch)
        {
            // Pass no alpha, because only an opaque format allows this pass.
            return FrameVideoBc1RdoBurst.Apply(blocks, pixels, blockCount, lambda, 0, scratch);
        }
    }

    /// <summary>
    /// Runs the BC7 RDO pass through Burst (<see cref="FrameVideoBc7Rdo"/>), at a lambda in sixteenths from the video's Compression Strength.
    /// </summary>
    sealed class FrameVideoBc7RdoPass : IFrameVideoBlockPass
    {
        /// <summary>The pass's lambda in sixteenths, above 0.</summary>
        public readonly int lambda;

        public FrameVideoBc7RdoPass(int lambda)
        {
            this.lambda = lambda;
        }

        public bool needsPixels => true;

        public int scratchBytes => FrameVideoBc7Rdo.ScratchBytes;

        public unsafe int Apply(byte* blocks, byte* pixels, int blockCount, byte* scratch)
        {
            return FrameVideoBc7RdoBurst.Apply(blocks, pixels, blockCount, lambda, scratch);
        }
    }

    /// <summary>Picks the lossy pass that a bake runs, from the format and the video's settings.</summary>
    static class FrameVideoBlockPasses
    {
        /// <summary>
        /// Returns the pass for <paramref name="format"/> at <paramref name="compressionStrength"/>. Returns null for a strength of 0 or less,
        /// or for a format that no pass rewrites.
        /// </summary>
        public static IFrameVideoBlockPass For(FrameVideoBlockFormat format, int compressionStrength)
        {
            if (compressionStrength <= 0)
                return null;

            if (format.supportsBc1Rdo)
                return new FrameVideoBc1RdoPass(compressionStrength);

            if (format.supportsBc7Rdo)
                return new FrameVideoBc7RdoPass(FrameVideoBc7Rdo.LambdaOf(compressionStrength));

            return null;
        }
    }
}
