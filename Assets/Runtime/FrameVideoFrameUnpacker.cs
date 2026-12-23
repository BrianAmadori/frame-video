namespace Brian.FrameVideo
{
    /// <summary>Unpacks frames as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.</summary>
    /// <remarks>
    /// Burst replaces calls to a <c>[BurstCompile]</c> method with native code (a Burst direct call), from any thread.
    /// A Boludin frame goes to the fastest decoder that the CPU supports: <see cref="FrameVideoBoludinSsse3"/>, <see cref="FrameVideoBoludinNeon"/>,
    /// or the scalar loop.
    /// </remarks>
#if FRAME_VIDEO_BURST
    [Unity.Burst.BurstCompile]
#endif
    public static unsafe class FrameVideoFrameUnpacker
    {
        /// <summary>True when the package was compiled with com.unity.burst installed, which defines FRAME_VIDEO_BURST.</summary>
#if FRAME_VIDEO_BURST
        public const bool HasBurst = true;
#else
        public const bool HasBurst = false;
#endif

        /// <summary>
        /// Unpacks one frame like <see cref="FrameVideoStreamFormat.UnpackFrame"/>, but through Burst when it is installed. Returns the frame's size.
        /// </summary>
        /// <param name="header">The header of the frame's stream file.</param>
        /// <param name="frame">The index of the frame.</param>
        /// <param name="packed">
        /// The frame's stored data, as <see cref="FrameVideoStreamFormat.ReadFrame"/> read it, in a buffer of
        /// <see cref="FrameVideoStreamHeader.packedBufferSize"/> bytes.
        /// </param>
        /// <param name="packedSize">The size that <see cref="FrameVideoStreamFormat.ReadFrame"/> returned.</param>
        /// <param name="frameData">
        /// Receives the frame's data. The decoder may write anywhere in the array, so the bytes past the frame are undefined.
        /// LZ4 is fastest when it holds <see cref="FrameVideoStreamHeader.largestFrameSize"/> plus <see cref="FrameVideoLz4Decoder.Slack"/> bytes.
        /// </param>
        public static int Unpack(FrameVideoStreamHeader header, int frame, byte[] packed, int packedSize, byte[] frameData)
        {
            return FrameVideoStreamFormat.UnpackFrame(header, frame, packed, packedSize, frameData, FrameVideoBurstFrameDecoder.Instance);
        }

        /// <summary>The fastest Boludin decoder that this CPU supports, picked on first use.</summary>
        /// <remarks>
        /// One of <see cref="FrameVideoBoludinSsse3.Ssse3Path"/>, <see cref="FrameVideoBoludinSsse3.NeonPath"/> or
        /// <see cref="FrameVideoBoludinSsse3.ScalarPath"/>.
        /// </remarks>
        public static int boludinPath
        {
            get
            {
                if (boludinPathPlusOne == 0)
                {
                    int path = FrameVideoBoludinSsse3.ScalarPath;
                    FrameVideoBoludinSsse3.ReadPath(ref path);
                    if (path == FrameVideoBoludinSsse3.ScalarPath)
                    {
                        int isBurst = 0;
                        FrameVideoBoludinNeon.ReadPath(ref path, ref isBurst);
                    }

                    boludinPathPlusOne = path + 1;
                }

                return boludinPathPlusOne - 1;
            }
        }

        /// <summary><see cref="boludinPath"/> plus one, or 0 when it isn't picked yet.</summary>
        /// <remarks>Don't give it an initializer, because that would give this Burst-compiled class a static constructor.</remarks>
        static int boludinPathPlusOne;

        /// <summary>Unpacks one Boludin frame with the decoder of <see cref="boludinPath"/>.</summary>
        internal static int UnpackBoludin(byte* from, int packedSize, byte* to, int frameSize, int blockCount, int blockSize, uint* table)
        {
            byte* lookup = FrameVideoBoludinSsse3.Lookup;
            int path = boludinPath;

            if (path == FrameVideoBoludinSsse3.Ssse3Path)
                return FrameVideoBoludinSsse3.Unpack(from, packedSize, to, frameSize, blockCount, blockSize, table, lookup);

            if (path == FrameVideoBoludinSsse3.NeonPath)
                return FrameVideoBoludinNeon.Unpack(from, packedSize, to, frameSize, blockCount, blockSize, table, lookup);

            return DecodeBoludin(from, packedSize, to, frameSize, blockCount, blockSize, table);
        }

        /// <summary>
        /// Unpacks one LZ4 block like <see cref="FrameVideoLz4Decoder.Decode(byte*, int, byte*, int, int)"/>, through Burst when it is installed.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity)
        {
            return FrameVideoLz4Decoder.Decode(source, sourceLength, destination, destinationLength, destinationCapacity);
        }

        /// <summary>Unpacks one Boludin frame with the scalar loop, through Burst when it is installed.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int DecodeBoludin(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables)
        {
            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, blockSize, tables);
        }

        /// <summary>Sets <paramref name="isBurst"/> to 1 in Burst-compiled code, and to 0 in managed code.</summary>
        /// <remarks>
        /// It is there to test that Burst takes the calls. The flag is an int because a bool would need a conversion to cross to native code.
        /// </remarks>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void IsBurst(ref int isBurst)
        {
            isBurst = 1;
            MarkManaged(ref isBurst);
        }

        /// <summary>Clears the flag in managed code only, because Burst removes calls to a <c>[BurstDiscard]</c> method.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstDiscard]
#endif
        static void MarkManaged(ref int isBurst)
        {
            isBurst = 0;
        }
    }

    /// <summary>Unpacks LZ4 through Burst, and Boludin with the fastest decoder that the CPU supports.</summary>
    sealed unsafe class FrameVideoBurstFrameDecoder : FrameVideoFrameDecoder
    {
        public static readonly FrameVideoBurstFrameDecoder Instance = new FrameVideoBurstFrameDecoder();

        public override int DecodeLz4(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity)
        {
            return FrameVideoFrameUnpacker.Decode(source, sourceLength, destination, destinationLength, destinationCapacity);
        }

        public override int DecodeBoludin(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, int blockSize, uint* tables)
        {
            return FrameVideoFrameUnpacker.UnpackBoludin(source, sourceLength, destination, frameSize, blockCount, blockSize, tables);
        }
    }
}
