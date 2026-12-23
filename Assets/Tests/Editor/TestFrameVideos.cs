using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Bakes small frame videos for tests into a temporary folder, not into the project.</summary>
    static class TestFrameVideos
    {
        /// <summary>
        /// Bakes black frames at 10 fps into <paramref name="folder"/>, as &lt;name&gt;.fvstream, with the stream ID &lt;name&gt;-id.
        /// Destroy the returned frame video when done.
        /// </summary>
        public static FrameVideo BakeBlack(string folder, string name, int frameCount, int width = 8, int height = 8)
        {
            byte[] black = new byte[width * height * 4];
            for (int i = 3; i < black.Length; i += 4)
            {
                black[i] = 255;
            }

            List<byte[]> frames = new List<byte[]>(frameCount);
            for (int i = 0; i < frameCount; i++)
            {
                frames.Add(black);
            }

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = name;
            video.frameRate = 10;
            video.streamId = name + "-id";

            string streamPath = Path.Combine(folder, name + ".fvstream");
            Assert.AreEqual(FrameVideoBakeResult.Baked, Bake(video, frames, width, height, false, streamPath), $"{name} didn't bake");
            video.streamPathOverride = streamPath;
            return video;
        }

        /// <summary>Bakes <paramref name="frames"/> at 10 fps into a new stream file. Writes the bake result into <paramref name="video"/>.</summary>
        /// <remarks>The frames are RGBA32 pixels, from the bottom row up.</remarks>
        public static FrameVideoBakeResult Bake(FrameVideo video, IReadOnlyList<byte[]> frames, int width, int height, bool hasAlpha, string streamPath)
        {
            FrameVideoBaker.FrameSettings settings = new FrameVideoBaker.FrameSettings
            {
                contentWidth = width,
                contentHeight = height,
                framesPerSecond = 10,
                format = hasAlpha ? FrameVideoBlockFormat.Bc7 : FrameVideoBlockFormat.Bc1,
                blackThreshold = video.blackThreshold,
            };

            int next = 0;

            int ReadFrame(byte[] buffer, Func<bool> isCanceled)
            {
                if (next == frames.Count)
                    return 0;

                Buffer.BlockCopy(frames[next], 0, buffer, 0, buffer.Length);
                next++;
                return buffer.Length;
            }

            return FrameVideoBaker.BakeFrames(video, settings, ReadFrame, streamPath, video.name, frames.Count);
        }

        /// <summary>
        /// Bakes opaque frames of one flat color each at 10 fps into <paramref name="folder"/>, as &lt;name&gt;.fvstream.
        /// Destroy the returned frame video when done.
        /// </summary>
        /// <remarks>Each frame has its own color. All blocks of a frame compress alike, so it packs well.</remarks>
        /// <param name="losslessPass">The video's Lossless Pass.</param>
        public static FrameVideo BakeFlatColors(string folder, string name, int frameCount, int width = 64, int height = 64, FrameVideoLosslessPass losslessPass = FrameVideoLosslessPass.Auto)
        {
            List<byte[]> frames = new List<byte[]>(frameCount);

            for (int frame = 0; frame < frameCount; frame++)
            {
                byte[] pixels = new byte[width * height * 4];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = (byte)(40 + frame * 20);
                    pixels[i + 1] = (byte)(200 - frame * 15);
                    pixels[i + 2] = 90;
                    pixels[i + 3] = 255;
                }

                frames.Add(pixels);
            }

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = name;
            video.frameRate = 10;
            video.streamId = name + "-id";
            video.losslessPass = losslessPass;

            string streamPath = Path.Combine(folder, name + ".fvstream");
            Assert.AreEqual(FrameVideoBakeResult.Baked, Bake(video, frames, width, height, false, streamPath), $"{name} didn't bake");
            video.streamPathOverride = streamPath;
            return video;
        }

        /// <summary>
        /// Reads <paramref name="frame"/> from an open stream file and unpacks it into a new <paramref name="frameData"/>. Returns its size.
        /// </summary>
        /// <remarks>The buffer has room for the decoder's slack. The size counts the block map and the stored blocks.</remarks>
        public static int ReadUnpackedFrame(Stream stream, FrameVideoStreamHeader header, int frame, out byte[] frameData)
        {
            byte[] packed = new byte[header.packedBufferSize];
            frameData = new byte[header.largestFrameSize + FrameVideoLz4Decoder.Slack];

            int packedSize = FrameVideoStreamFormat.ReadFrame(stream, header, frame, packed);
            return FrameVideoStreamFormat.UnpackFrame(header, frame, packed, packedSize, frameData);
        }

        /// <summary>Returns <paramref name="pixels"/> as RGBA32 bytes, in the same order.</summary>
        public static byte[] ToBytes(Color32[] pixels)
        {
            byte[] bytes = new byte[pixels.Length * 4];

            for (int i = 0; i < pixels.Length; i++)
            {
                bytes[i * 4] = pixels[i].r;
                bytes[i * 4 + 1] = pixels[i].g;
                bytes[i * 4 + 2] = pixels[i].b;
                bytes[i * 4 + 3] = pixels[i].a;
            }

            return bytes;
        }
    }
}
