using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>Packs the frames of a baked BC1 or BC7 stream file with <see cref="FrameVideoBoludin"/>, into a new stream file.</summary>
    /// <remarks>
    /// <see cref="Pack"/> reads the source once per word kind to build the tables, and once more to pack. It reads a batch of frames at a time,
    /// so a long video is never in memory whole. Several threads unpack, count and pack each batch, and the stream is the same byte for byte
    /// for any thread count. The packed frames go to a scratch stream, and <see cref="Write"/> copies them after the header.
    /// Frames that share their data in the source, like held frames, are packed once and share it in the output too.
    /// </remarks>
    public sealed class FrameVideoBoludinPacker
    {
        /// <summary>The header of the stream file that <see cref="Write"/> writes.</summary>
        public readonly FrameVideoStreamHeader header;

        /// <summary>The bytes of the source's frames in its file, with shared data counted once.</summary>
        public readonly long sourceBytes;

        /// <summary>The bytes of the packed frames and the word tables, with shared data counted once.</summary>
        public readonly long packedBytes;

        /// <summary>The bytes of the unpacked frames, with shared data counted once.</summary>
        public readonly long unpackedBytes;

        /// <summary>How many threads the packing ran on.</summary>
        public readonly int threadCount;

        /// <summary>How long it took to build the tables.</summary>
        public readonly TimeSpan tableTime;

        /// <summary>How long it took to pack the frames with the tables.</summary>
        public readonly TimeSpan frameTime;

        readonly Stream scratch;

        FrameVideoBoludinPacker(FrameVideoStreamHeader header, long sourceBytes, long packedBytes, long unpackedBytes, Stream scratch, int threadCount, TimeSpan tableTime, TimeSpan frameTime)
        {
            this.header = header;
            this.sourceBytes = sourceBytes;
            this.packedBytes = packedBytes;
            this.unpackedBytes = unpackedBytes;
            this.scratch = scratch;
            this.threadCount = threadCount;
            this.tableTime = tableTime;
            this.frameTime = frameTime;
        }

        /// <summary>
        /// Packs every frame of <paramref name="source"/> into <paramref name="scratch"/>. Returns the packer that writes the new stream file.
        /// </summary>
        /// <param name="source">A BC1 or BC7 stream file, with any compression and at any position.</param>
        /// <param name="scratch">
        /// Receives the packed frames. Must be readable, writable, seekable and empty. Keep it open until <see cref="Write"/> has copied them.
        /// </param>
        /// <param name="threadCount">How many threads unpack, count and pack, or 0 for one per core.</param>
        /// <param name="kernels">The loops to run, or null for the managed ones. The stream doesn't depend on them.</param>
        public static FrameVideoBoludinPacker Pack(Stream source, Stream scratch, int threadCount = 0, FrameVideoBoludinKernels kernels = null)
        {
            FrameVideoStreamHeader sourceHeader = FrameVideoStreamFormat.ReadHeader(source);
            if (!FrameVideoBoludin.PacksBlockSize(sourceHeader.blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but the stream holds {sourceHeader.blockSize}-byte blocks.", nameof(source));

            // Keep one frame per offset, because the others share its data.
            List<int> distinctFrames = new List<int>();
            Dictionary<long, int> distinctByOffset = new Dictionary<long, int>();
            for (int i = 0; i < sourceHeader.frameCount; i++)
            {
                if (distinctByOffset.ContainsKey(sourceHeader.frameOffsets[i]))
                    continue;

                distinctByOffset.Add(sourceHeader.frameOffsets[i], distinctFrames.Count);
                distinctFrames.Add(i);
            }

            threadCount = FrameVideoBoludinFrames.ThreadsFor(threadCount);
            Stopwatch time = Stopwatch.StartNew();
            FrameVideoBoludinFrames frames = new FrameVideoBoludinFrames.FromStream(source, sourceHeader, distinctFrames);
            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, sourceHeader.blockCount, sourceHeader.blockSize, threadCount, kernels);
            TimeSpan tableTime = time.Elapsed;

            // Create these now, or several threads could build them at once.
            FrameVideoBoludinTables.KernelPositions unused = tables.kernelPositions;

            long[] offsets = new long[distinctFrames.Count];
            int[] packedSizes = new int[distinctFrames.Count];
            long sourceBytes = 0;
            long packedBytes = tables.storedSize;
            long unpackedBytes = 0;
            byte[][] packed = new byte[0][];
            int[] sizes = new int[0];
            ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = threadCount };

            frames.ForEachBatch(threadCount, (first, batch) =>
            {
                if (packed.Length < batch.Count)
                    Array.Resize(ref packed, batch.Count);

                if (sizes.Length < batch.Count)
                    sizes = new int[batch.Count];

                // Pack each frame into its own buffer, because the threads only share the tables.
                Parallel.For(0, batch.Count, options, i =>
                {
                    byte[] destination = packed[i];
                    sizes[i] = FrameVideoBoludin.Encode(batch[i], frames.FrameSize(first + i), sourceHeader.blockCount, tables, ref destination, kernels);
                    packed[i] = destination;
                });

                // Write the frames in order, so the stream is the same for any thread count.
                for (int i = 0; i < batch.Count; i++)
                {
                    int distinct = first + i;
                    int frame = distinctFrames[distinct];
                    int frameSize = frames.FrameSize(distinct);

                    // Store a frame as it is when it didn't shrink. The reader copies it.
                    offsets[distinct] = scratch.Position;
                    if (sizes[i] < frameSize)
                    {
                        scratch.Write(packed[i], 0, sizes[i]);
                        packedSizes[distinct] = sizes[i];
                    }
                    else
                    {
                        scratch.Write(batch[i], 0, frameSize);
                        packedSizes[distinct] = frameSize;
                    }

                    sourceBytes += sourceHeader.packedFrameSizes[frame];
                    packedBytes += packedSizes[distinct];
                    unpackedBytes += frameSize;
                }
            });

            TimeSpan frameTime = time.Elapsed - tableTime;

            // Keep the source's other fields, motion included. Boludin only changes the ones below.
            FrameVideoStreamHeader header = sourceHeader.Clone();
            header.version = Math.Max(sourceHeader.version, FrameVideoStreamFormat.VersionWithoutMotion);
            header.compression = FrameVideoStreamFormat.CompressionBoludin;
            header.boludinTables = tables;
            header.frameOffsets = new long[sourceHeader.frameCount];
            header.packedFrameSizes = new int[sourceHeader.frameCount];

            for (int i = 0; i < sourceHeader.frameCount; i++)
            {
                int distinct = distinctByOffset[sourceHeader.frameOffsets[i]];
                header.frameOffsets[i] = offsets[distinct];
                header.packedFrameSizes[i] = packedSizes[distinct];
            }

            header.frameDataStart = FrameVideoStreamFormat.HeaderSize(header);

            // Motion offsets stay, because they count from the start of the motion data.
            byte[] motionData = ReadMotionData(source, sourceHeader);
            header.motionDataStart = header.frameDataStart + scratch.Length;
            return new FrameVideoBoludinPacker(header, sourceBytes, packedBytes, unpackedBytes, scratch, threadCount, tableTime, frameTime) { motionData = motionData };
        }

        /// <summary>The source's motion fields as its file stores them. Empty for a video without motion.</summary>
        byte[] motionData = new byte[0];

        static byte[] ReadMotionData(Stream source, FrameVideoStreamHeader header)
        {
            long length = 0;
            for (int i = 0; i < header.motionPairCount; i++)
            {
                length = Math.Max(length, header.motionOffsets[i] + header.motionPackedSizes[i]);
            }

            byte[] data = new byte[length];
            source.Position = header.motionDataStart;
            int read = 0;
            while (read < data.Length)
            {
                int count = source.Read(data, read, data.Length - read);
                if (count == 0)
                    throw new EndOfStreamException("The stream ends inside its motion fields.");

                read += count;
            }

            return data;
        }

        /// <summary>Writes the Boludin stream file to <paramref name="output"/>, and leaves the stream open.</summary>
        public void Write(Stream output)
        {
            using (BinaryWriter writer = new BinaryWriter(output, System.Text.Encoding.UTF8, true))
            {
                FrameVideoStreamFormat.WriteHeader(writer, header);
            }

            scratch.Position = 0;
            scratch.CopyTo(output);
            output.Write(motionData, 0, motionData.Length);
            output.Flush();
        }
    }
}
