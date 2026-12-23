namespace Brian.FrameVideo
{
    /// <summary>Rewrites a frame's stored blocks in place, between the encoder and the lossless pass.</summary>
    /// <remarks>
    /// It runs on the packing threads, one frame at a time, just before LZ4 packs the frame.
    /// Frames can pass on several threads at once, because a pass touches only the frame that it is given and its own scratch.
    /// The stream doesn't depend on the thread count.
    /// </remarks>
    interface IFrameVideoBlockPass
    {
        /// <summary>True when the pass reads each block's source pixels, which the bake then keeps.</summary>
        /// <remarks>The bake keeps <see cref="FrameVideoBlockPacker.BlockPixelBytes"/> per block in stream order, until the chunk's frames pass.</remarks>
        bool needsPixels { get; }

        /// <summary>The scratch bytes that one frame's pass needs. Each packing frame keeps its own.</summary>
        int scratchBytes { get; }

        /// <summary>Runs the pass over one frame's stored blocks, and returns how many it changed.</summary>
        /// <param name="blocks">The frame's first stored block. The pass may rewrite <paramref name="blockCount"/> blocks from it.</param>
        /// <param name="pixels">The blocks' pixels, when <see cref="needsPixels"/>, otherwise undefined.</param>
        /// <param name="blockCount">How many blocks the frame stores.</param>
        /// <param name="scratch"><see cref="scratchBytes"/> bytes the pass may overwrite.</param>
        unsafe int Apply(byte* blocks, byte* pixels, int blockCount, byte* scratch);
    }

    /// <summary>Runs the BC1 RDO pass through Burst, with the Compression Strength as lambda.</summary>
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

    /// <summary>Runs the BC7 RDO pass through Burst, with a lambda in sixteenths.</summary>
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
        /// <summary>Returns the pass for the format and strength, or null when none applies.</summary>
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
