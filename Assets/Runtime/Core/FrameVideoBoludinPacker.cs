using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs a baked BC1 or BC7 stream file with <see cref="FrameVideoBoludin"/>: it reads the stream's frames, builds the video's word tables, packs each frame,
    /// and writes a stream file of the same frames with Boludin compression. The bake runs it after the LZ4 pass, and keeps whichever stream is smaller.
    /// </summary>
    /// <remarks>
    /// <see cref="Pack"/> reads the source once per word kind to build the tables and once more to pack, a batch of frames at a time, so a long video never
    /// sits in memory. Each batch unpacks, counts and packs on several threads, and the stream is the same byte for byte whatever the thread count.
    /// The packed frames go to a scratch stream, and <see cref="Write"/> copies them after the header.
    /// Frames that share their data in the source, as a held frame does, share it in the output too, and are packed once.
    /// </remarks>
    public sealed class FrameVideoBoludinPacker
    {
        /// <summary>The header of the Boludin stream <see cref="Write"/> writes.</summary>
        public readonly FrameVideoStreamHeader header;

        /// <summary>The source's frames as it stores them, each stored frame once.</summary>
        public readonly long sourceBytes;

        /// <summary>The Boludin stream's frames and tables, each stored frame once.</summary>
        public readonly long packedBytes;

        /// <summary>The frames unpacked, each stored frame once.</summary>
        public readonly long unpackedBytes;

        /// <summary>The threads the packing ran on.</summary>
        public readonly int threadCount;

        /// <summary>The time spent building the tables.</summary>
        public readonly TimeSpan tableTime;

        /// <summary>The time spent packing the frames with the tables.</summary>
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
        /// Packs every frame of the stream file in <paramref name="source"/> into <paramref name="scratch"/>, and returns the packer that writes them.
        /// </summary>
        /// <param name="source">A BC1 or BC7 stream file, in any compression, positioned anywhere.</param>
        /// <param name="scratch">A writable, readable, seekable stream, empty and positioned at its start, which holds the packed frames.</param>
        /// <param name="threadCount">The threads that unpack, count and pack, or 0 for one per core.</param>
        /// <param name="kernels">The inner loops to run, such as their Burst entry points, or null for the managed ones. The stream doesn't depend on it.</param>
        public static FrameVideoBoludinPacker Pack(Stream source, Stream scratch, int threadCount = 0, FrameVideoBoludinKernels kernels = null)
        {
            FrameVideoStreamHeader sourceHeader = FrameVideoStreamFormat.ReadHeader(source);
            if (!FrameVideoBoludin.PacksBlockSize(sourceHeader.blockSize))
                throw new ArgumentException($"Boludin packs 8- or 16-byte blocks, but the stream holds {sourceHeader.blockSize}-byte blocks.", nameof(source));

            // Each stored frame once, in file order of first use.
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

            // Every frame's encoder reads the tables' positions, so they are made once before the threads start.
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
                // Each thread writes only its own frame's entries.
                if (packed.Length < batch.Count)
                    Array.Resize(ref packed, batch.Count);

                if (sizes.Length < batch.Count)
                    sizes = new int[batch.Count];

                // Frames pack apart with the same tables, each into its own buffer.
                Parallel.For(0, batch.Count, options, i =>
                {
                    byte[] destination = packed[i];
                    sizes[i] = FrameVideoBoludin.Encode(batch[i], frames.FrameSize(first + i), sourceHeader.blockCount, tables, ref destination, kernels);
                    packed[i] = destination;
                });

                // The frames go into the scratch stream in order.
                for (int i = 0; i < batch.Count; i++)
                {
                    int distinct = first + i;
                    int frame = distinctFrames[distinct];
                    int frameSize = frames.FrameSize(distinct);

                    // A frame that doesn't get smaller is stored as it is, as the LZ4 pass does, and a reader copies it.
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

            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                version = sourceHeader.version >= FrameVideoStreamFormat.VersionWithoutMotion ? sourceHeader.version : FrameVideoStreamFormat.VersionWithoutMotion,
                motionFlags = sourceHeader.motionFlags,
                motionInterval = sourceHeader.motionInterval,
                motionBlockSize = sourceHeader.motionBlockSize,
                motionSearchRange = sourceHeader.motionSearchRange,
                motionSourceFrameCount = sourceHeader.motionSourceFrameCount,
                motionOffsets = sourceHeader.motionOffsets,
                motionPackedSizes = sourceHeader.motionPackedSizes,
                width = sourceHeader.width,
                height = sourceHeader.height,
                contentWidth = sourceHeader.contentWidth,
                contentHeight = sourceHeader.contentHeight,
                frameCount = sourceHeader.frameCount,
                framesPerSecond = sourceHeader.framesPerSecond,
                textureFormat = sourceHeader.textureFormat,
                blockSize = sourceHeader.blockSize,
                compression = FrameVideoStreamFormat.CompressionBoludin,
                boludinTables = tables,
                emptyBlock = sourceHeader.emptyBlock,
                frameOffsets = new long[sourceHeader.frameCount],
                packedFrameSizes = new int[sourceHeader.frameCount],
                frameSizes = sourceHeader.frameSizes,
            };

            for (int i = 0; i < sourceHeader.frameCount; i++)
            {
                int distinct = distinctByOffset[sourceHeader.frameOffsets[i]];
                header.frameOffsets[i] = offsets[distinct];
                header.packedFrameSizes[i] = packedSizes[distinct];
            }

            header.frameDataStart = FrameVideoStreamFormat.HeaderSize(header);

            // The motion fields move as they are, after the new frames. Their offsets count from the motion data's start, so they stay.
            byte[] motionData = ReadMotionData(source, sourceHeader);
            header.motionDataStart = header.frameDataStart + scratch.Length;
            return new FrameVideoBoludinPacker(header, sourceBytes, packedBytes, unpackedBytes, scratch, threadCount, tableTime, frameTime) { motionData = motionData };
        }

        /// <summary>The source stream's motion fields, back to back as the file stores them, or nothing without motion.</summary>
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

        /// <summary>Writes the Boludin stream file to <paramref name="output"/>: the header, then the packed frames. Leaves the stream open.</summary>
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
