using System;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Unpacks frames with <see cref="FrameVideoLz4Decoder"/>, as Burst-compiled code when com.unity.burst is installed, and as managed code otherwise.
    /// Burst replaces calls to a <c>[BurstCompile]</c> method with native code (a Burst direct call), from any thread.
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
        /// <param name="packed">The frame's stored data, as <see cref="FrameVideoStreamFormat.ReadFrame"/> read it.</param>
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
            fixed (byte* from = packed)
            {
                fixed (byte* to = frameData)
                {
                    written = Decode(from, packedSize, to, frameSize, frameData.Length);
                }
            }

            if (written != frameSize)
                throw new InvalidDataException($"Frame {frame}'s packed data unpacks to {written} bytes instead of {frameSize}.");

            return frameSize;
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
        /// Unpacks one frame packed with word codes, as <see cref="FrameVideoWordCodes.Decode(byte*, int, byte*, int, int, uint*, uint*, int)"/> does.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int DecodeWords(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* endpointTable, uint* selectorTable, int flags)
        {
            return FrameVideoWordCodes.Decode(source, sourceLength, destination, frameSize, blockCount, endpointTable, selectorTable, flags);
        }

        /// <summary>
        /// Unpacks one frame packed with word codes with vector instructions, as <see cref="FrameVideoWordCodeVectors.Decode"/> does.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static int DecodeWordsVector(byte* source, int sourceLength, byte* destination, int frameSize, int blockCount, uint* endpointTable, uint* selectorTable, int flags, byte* lookup)
        {
            return FrameVideoWordCodeVectors.Decode(source, sourceLength, destination, frameSize, blockCount, endpointTable, selectorTable, flags, lookup);
        }

        /// <summary>
        /// Sets <paramref name="path"/> to the path <see cref="DecodeWordsVector"/> takes: <see cref="FrameVideoWordCodeVectors.Ssse3Path"/>,
        /// <see cref="FrameVideoWordCodeVectors.NeonPath"/> or <see cref="FrameVideoWordCodeVectors.ScalarPath"/>. Managed code always reports the scalar path.
        /// </summary>
#if FRAME_VIDEO_BURST
        [Unity.Burst.BurstCompile(CompileSynchronously = true)]
#endif
        public static void WordCodePath(ref int path)
        {
            path = FrameVideoWordCodeVectors.Path();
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
