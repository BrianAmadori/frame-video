using System;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Unpacks frames with <see cref="FrameVideoLz4Decoder"/> or <see cref="FrameVideoBoludin"/>, as Burst-compiled code when com.unity.burst is installed,
    /// and as managed code otherwise. Burst replaces calls to a <c>[BurstCompile]</c> method with native code (a Burst direct call), from any thread.
    /// A Boludin frame goes to the fastest decoder the CPU runs: <see cref="FrameVideoBoludinSsse3"/>, <see cref="FrameVideoBoludinNeon"/>, or the scalar loop.
    /// </summary>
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
        /// Unpacks frame <paramref name="frame"/>'s stored data into <paramref name="frameData"/> and returns the frame's size,
        /// as <see cref="FrameVideoStreamFormat.UnpackFrame"/> does, but through the Burst-compiled decoder.
        /// </summary>
        /// <param name="header">The header of the frame's stream file.</param>
        /// <param name="frame">The index of the frame.</param>
        /// <param name="packed">The frame's stored data, as <see cref="FrameVideoStreamFormat.ReadFrame"/> read it, in a buffer of <see cref="FrameVideoStreamHeader.packedBufferSize"/> bytes.</param>
        /// <param name="packedSize">The size <see cref="FrameVideoStreamFormat.ReadFrame"/> returned.</param>
        /// <param name="frameData">
        /// Receives the frame's data. Its whole length serves as the decoder's capacity, so <see cref="FrameVideoStreamHeader.largestFrameSize"/>
        /// plus <see cref="FrameVideoLz4Decoder.Slack"/> bytes decodes fastest.
        /// </param>
        public static int Unpack(FrameVideoStreamHeader header, int frame, byte[] packed, int packedSize, byte[] frameData)
        {
            int frameSize = header.frameSizes[frame];

            // A reader of a stream with no compression reads straight into frameData, so there is nothing to copy.
            bool isStoredUnpacked = packedSize == frameSize;
            if (isStoredUnpacked)
            {
                if (packed != frameData)
                    Buffer.BlockCopy(packed, 0, frameData, 0, frameSize);

                return frameSize;
            }

            bool fitsArrays = packedSize > 0 && packedSize <= packed.Length && frameSize <= frameData.Length;
            if (!fitsArrays)
                throw new InvalidDataException($"Frame {frame}'s packed data ({packedSize} bytes) or its unpacked size ({frameSize} bytes) doesn't fit its buffer.");

            int written;
            if (header.compression == FrameVideoStreamFormat.CompressionBoludin)
            {
                bool hasSlack = (long)packedSize + FrameVideoBoludin.Slack <= packed.Length;
                if (!hasSlack)
                    throw new InvalidDataException($"Frame {frame}'s buffer holds {packed.Length} bytes, too few for its {packedSize} bytes and the decoder's {FrameVideoBoludin.Slack} spare bytes.");

                written = UnpackBoludin(header, packed, packedSize, frameData, frameSize);
            }
            else
            {
                fixed (byte* from = packed)
                {
                    fixed (byte* to = frameData)
                    {
                        written = Decode(from, packedSize, to, frameSize, frameData.Length);
                    }
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"Frame {frame}'s packed data unpacks to {written} bytes instead of {frameSize}.");

            return frameSize;
        }

        /// <summary>The Boludin decoder this CPU runs fastest, picked on first use: one of <see cref="FrameVideoBoludinSsse3.Ssse3Path"/>, <see cref="FrameVideoBoludinSsse3.NeonPath"/> or <see cref="FrameVideoBoludinSsse3.ScalarPath"/>.</summary>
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

        /// <summary>
        /// <see cref="boludinPath"/> plus one, so 0 means not picked yet. A field with no initializer gives this Burst-compiled class no static constructor.
        /// </summary>
        static int boludinPathPlusOne;

        static int UnpackBoludin(FrameVideoStreamHeader header, byte[] packed, int packedSize, byte[] frameData, int frameSize)
        {
            FrameVideoBoludinTables tables = header.boludinTables;
            byte* lookup = FrameVideoBoludinSsse3.Lookup;
            int path = boludinPath;

            fixed (byte* from = packed)
            fixed (byte* to = frameData)
            fixed (uint* endpointTable = tables.endpointTable)
            fixed (uint* selectorTable = tables.selectorTable)
            {
                if (path == FrameVideoBoludinSsse3.Ssse3Path)
                    return FrameVideoBoludinSsse3.Unpack(from, packedSize, to, frameSize, header.blockCount, endpointTable, selectorTable, tables.flags, lookup);

                if (path == FrameVideoBoludinSsse3.NeonPath)
                    return FrameVideoBoludinNeon.Unpack(from, packedSize, to, frameSize, header.blockCount, endpointTable, selectorTable, tables.flags, lookup);

                return DecodeBoludin(from, packedSize, to, frameSize, header.blockCount, endpointTable, selectorTable, tables.flags);
            }
        }

        /// <summary>
        /// Decodes one LZ4 block, as <see cref="FrameVideoLz4Decoder.Decode(byte*, int, byte*, int, int)"/> does: the one Burst-compiled entry point.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int Decode(byte* source, int sourceLength, byte* destination, int destinationLength, int destinationCapacity)
        {
            return FrameVideoLz4Decoder.Decode(source, sourceLength, destination, destinationLength, destinationCapacity);
        }

        /// <summary>
        /// Unpacks one frame packed with Boludin, as <see cref="FrameVideoBoludin.Decode(byte*, int, byte*, int, int, uint*, uint*, int)"/> does.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int DecodeBoludin(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* endpointTable, uint* selectorTable, int flags)
        {
            return FrameVideoBoludin.Decode(source, sourceLength, destination, frameSize, blockCount, endpointTable, selectorTable, flags);
        }

        /// <summary>
        /// Sets <paramref name="isBurst"/> to 1 when this call ran as Burst-compiled code, and to 0 when it ran as managed code,
        /// so a test can check that Burst takes the calls. An int, so the flag crosses to native code with no conversion.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void IsBurst(ref int isBurst)
        {
            isBurst = 1;
            MarkManaged(ref isBurst);
        }

        /// <summary>Clears the flag. Burst removes calls to a <c>[BurstDiscard]</c> method, so only managed code runs it.</summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstDiscard]
#endif
        static void MarkManaged(ref int isBurst)
        {
            isBurst = 0;
        }
    }
}
