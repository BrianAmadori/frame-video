using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Packs a baked BC1 or BC7 stream file with <see cref="FrameVideoBoludin"/>: it reads the stream's frames, builds the video's word tables, packs each frame,
    /// and writes a stream file of the same frames with Boludin compression. The bake runs it after the LZ4 pass, and keeps whichever stream is smaller.
    /// </summary>
    /// <remarks>
    /// <see cref="Pack"/> reads the source twice to build the tables and once more to pack, one frame at a time, so a long video never sits in memory.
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

        readonly Stream scratch;

        FrameVideoBoludinPacker(FrameVideoStreamHeader header, long sourceBytes, long packedBytes, long unpackedBytes, Stream scratch)
        {
            this.header = header;
            this.sourceBytes = sourceBytes;
            this.packedBytes = packedBytes;
            this.unpackedBytes = unpackedBytes;
            this.scratch = scratch;
        }

        /// <summary>
        /// Packs every frame of the stream file in <paramref name="source"/> into <paramref name="scratch"/>, and returns the packer that writes them.
        /// </summary>
        /// <param name="source">A BC1 or BC7 stream file, in any compression, positioned anywhere.</param>
        /// <param name="scratch">A writable, readable, seekable stream, empty and positioned at its start, which holds the packed frames.</param>
        public static FrameVideoBoludinPacker Pack(Stream source, Stream scratch)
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

            SourceFrames frames = new SourceFrames(source, sourceHeader, distinctFrames);
            List<int> frameSizes = distinctFrames.ConvertAll(frame => sourceHeader.frameSizes[frame]);
            FrameVideoBoludinTables tables = FrameVideoBoludinTables.Build(frames, frameSizes, sourceHeader.blockCount, sourceHeader.blockSize);

            long[] offsets = new long[distinctFrames.Count];
            int[] packedSizes = new int[distinctFrames.Count];
            long sourceBytes = 0;
            long packedBytes = tables.storedSize;
            long unpackedBytes = 0;
            byte[] packed = null;

            for (int i = 0; i < distinctFrames.Count; i++)
            {
                int frame = distinctFrames[i];
                byte[] frameData = frames[i];
                int frameSize = frameSizes[i];
                int size = FrameVideoBoludin.Encode(frameData, frameSize, sourceHeader.blockCount, tables, ref packed);

                // A frame that doesn't get smaller is stored as it is, as the LZ4 pass does, and a reader copies it.
                offsets[i] = scratch.Position;
                if (size < frameSize)
                {
                    scratch.Write(packed, 0, size);
                    packedSizes[i] = size;
                }
                else
                {
                    scratch.Write(frameData, 0, frameSize);
                    packedSizes[i] = frameSize;
                }

                sourceBytes += sourceHeader.packedFrameSizes[frame];
                packedBytes += packedSizes[i];
                unpackedBytes += frameSize;
            }

            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                version = FrameVideoStreamFormat.Version,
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
            return new FrameVideoBoludinPacker(header, sourceBytes, packedBytes, unpackedBytes, scratch);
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
            output.Flush();
        }

        /// <summary>
        /// The source's distinct frames, unpacked one at a time on each read. Every read returns the same buffer, so a caller uses one frame before it reads the next,
        /// as <see cref="FrameVideoBoludinTables.Build"/> does.
        /// </summary>
        sealed class SourceFrames : IReadOnlyList<byte[]>
        {
            readonly Stream stream;
            readonly FrameVideoStreamHeader header;
            readonly List<int> frames;
            readonly byte[] packed;
            readonly byte[] frameData;

            public SourceFrames(Stream stream, FrameVideoStreamHeader header, List<int> frames)
            {
                this.stream = stream;
                this.header = header;
                this.frames = frames;
                packed = new byte[header.packedBufferSize];
                frameData = new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack];
            }

            public int Count => frames.Count;

            public byte[] this[int index]
            {
                get
                {
                    int frame = frames[index];
                    int packedSize = FrameVideoStreamFormat.ReadFrame(stream, header, frame, packed);
                    FrameVideoStreamFormat.UnpackFrame(header, frame, packed, packedSize, frameData);
                    return frameData;
                }
            }

            public IEnumerator<byte[]> GetEnumerator()
            {
                for (int i = 0; i < frames.Count; i++)
                {
                    yield return this[i];
                }
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }
    }
}
