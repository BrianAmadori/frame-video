using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The distinct frames Boludin builds its tables from and packs, handed over in batches so several threads can work on a batch at once.
    /// A frame in a batch stays valid until the next batch.
    /// </summary>
    internal abstract class FrameVideoBoludinFrames
    {
        /// <summary>The most bytes of frames a stream's batch holds, unless the thread count needs more frames.</summary>
        const long BatchBytes = 64L << 20;

        /// <summary>The number of frames.</summary>
        public abstract int Count { get; }

        /// <summary>Frame <paramref name="index"/>'s size in bytes: its block map, then its stored blocks.</summary>
        public abstract int FrameSize(int index);

        /// <summary>
        /// Calls <paramref name="body"/> with every frame in order, a batch at a time, with the index of the batch's first frame.
        /// The batch's arrays may be reused for the next batch.
        /// </summary>
        /// <param name="threadCount">The threads that may read a batch, and that each batch holds at least as many frames as, when there are enough.</param>
        public abstract void ForEachBatch(int threadCount, Action<int, IReadOnlyList<byte[]>> body);

        /// <summary>Returns <paramref name="threadCount"/>, or one thread per core for 0 or less.</summary>
        public static int ThreadsFor(int threadCount)
        {
            return threadCount > 0 ? threadCount : Environment.ProcessorCount;
        }

        /// <summary>Frames already in memory, all in one batch.</summary>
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

        /// <summary>
        /// Some frames of a stream file, read one after another from the stream and unpacked on several threads, so a long video never sits in memory.
        /// </summary>
        public sealed class FromStream : FrameVideoBoludinFrames
        {
            readonly Stream stream;
            readonly FrameVideoStreamHeader header;
            readonly IReadOnlyList<int> frames;
            readonly List<byte[]> packed = new List<byte[]>();
            readonly List<byte[]> unpacked = new List<byte[]>();

            /// <param name="stream">The stream file, which only this reads while it is used.</param>
            /// <param name="header">The stream file's header.</param>
            /// <param name="frames">The frames to hand over, by their index in the stream file.</param>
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

                    // The stream reads one frame after another. Unpacking touches only each frame's own buffers, so it runs on several threads.
                    for (int i = 0; i < count; i++)
                    {
                        packedSizes[i] = FrameVideoStreamFormat.ReadFrame(stream, header, frames[first + i], packed[i]);
                    }

                    int batchFirst = first;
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
