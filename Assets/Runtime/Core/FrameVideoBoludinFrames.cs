using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>Gives out the distinct frames that Boludin packs, in batches for several threads.</summary>
    /// <remarks>A frame is only valid until the next batch.</remarks>
    internal abstract class FrameVideoBoludinFrames
    {
        /// <summary>The most bytes of unpacked frames in a stream's batch, unless the threads need more frames.</summary>
        const long BatchBytes = 64L << 20;

        /// <summary>The number of frames.</summary>
        public abstract int Count { get; }

        /// <summary>Returns the size of frame <paramref name="index"/> in bytes: its block map plus its stored blocks.</summary>
        public abstract int FrameSize(int index);

        /// <summary>Calls <paramref name="body"/> once per batch, in order, with the index of the batch's first frame.</summary>
        /// <remarks>Don't keep a batch's arrays, because the next batch may reuse them.</remarks>
        /// <param name="threadCount">How many threads may read a batch. A batch has at least that many frames, when there are enough.</param>
        public abstract void ForEachBatch(int threadCount, Action<int, IReadOnlyList<byte[]>> body);

        /// <summary>Returns <paramref name="threadCount"/>, or one thread per core when it is 0 or less.</summary>
        public static int ThreadsFor(int threadCount)
        {
            return threadCount > 0 ? threadCount : Environment.ProcessorCount;
        }

        /// <summary>Gives out frames that are already in memory, all in one batch.</summary>
        public sealed class InMemory : FrameVideoBoludinFrames
        {
            readonly IReadOnlyList<byte[]> frames;
            readonly IReadOnlyList<int> frameSizes;

            public InMemory(IReadOnlyList<byte[]> frames, IReadOnlyList<int> frameSizes)
            {
                this.frames = frames;
                this.frameSizes = frameSizes;
            }

            public override int Count => frames.Count;

            public override int FrameSize(int index)
            {
                return frameSizes[index];
            }

            public override void ForEachBatch(int threadCount, Action<int, IReadOnlyList<byte[]>> body)
            {
                body(0, frames);
            }
        }

        /// <summary>Reads frames of a stream file one batch at a time, and unpacks them on several threads.</summary>
        public sealed class FromStream : FrameVideoBoludinFrames
        {
            readonly Stream stream;
            readonly FrameVideoStreamHeader header;
            readonly IReadOnlyList<int> frames;
            readonly List<byte[]> packed = new List<byte[]>();
            readonly List<byte[]> unpacked = new List<byte[]>();

            /// <param name="stream">The stream file. Don't use it anywhere else while this object reads it.</param>
            /// <param name="header">The stream file's header.</param>
            /// <param name="frames">The frames to give out, by their index in the stream file.</param>
            public FromStream(Stream stream, FrameVideoStreamHeader header, IReadOnlyList<int> frames)
            {
                this.stream = stream;
                this.header = header;
                this.frames = frames;
            }

            public override int Count => frames.Count;

            public override int FrameSize(int index)
            {
                return header.frameSizes[frames[index]];
            }

            public override void ForEachBatch(int threadCount, Action<int, IReadOnlyList<byte[]>> body)
            {
                int largest = Math.Max(1, header.largestFrameSize);
                int batchSize = (int)Math.Min(frames.Count, Math.Max(threadCount, BatchBytes / largest));
                int[] packedSizes = new int[batchSize];
                ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = threadCount };

                while (packed.Count < batchSize)
                {
                    packed.Add(new byte[header.packedBufferSize]);
                    unpacked.Add(new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack]);
                }

                for (int first = 0; first < frames.Count; first += batchSize)
                {
                    int count = Math.Min(batchSize, frames.Count - first);

                    // Read the frames one by one, because they share the stream.
                    for (int i = 0; i < count; i++)
                    {
                        packedSizes[i] = FrameVideoStreamFormat.ReadFrame(stream, header, frames[first + i], packed[i]);
                    }

                    int batchFirst = first;
                    // Unpack them on several threads, because each frame has its own buffers.
                    Parallel.For(0, count, options, i =>
                    {
                        FrameVideoStreamFormat.UnpackFrame(header, frames[batchFirst + i], packed[i], packedSizes[i], unpacked[i]);
                    });

                    body(first, count == unpacked.Count ? unpacked : unpacked.GetRange(0, count));
                }
            }
        }
    }
}
