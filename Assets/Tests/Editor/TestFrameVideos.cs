using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Makes small frame videos for tests, baked into a temporary folder rather than the project,
    /// and read through <see cref="FrameVideo.streamPathOverride"/>.
    /// </summary>
    static class TestFrameVideos
    {
        /// <summary>
        /// Bakes <paramref name="frameCount"/> black frames of <paramref name="width"/> x <paramref name="height"/> at 10 fps
        /// into <paramref name="folder"/>, as &lt;name&gt;.fvstream, with the stream ID &lt;name&gt;-id. Destroy the returned frame video when done.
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

        /// <summary>
        /// Bakes <paramref name="frames"/>, RGBA32 pixels with the bottom row first, at 10 fps into a new stream file at <paramref name="streamPath"/>,
        /// and writes the bake result into <paramref name="video"/>.
        /// </summary>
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
        /// Bakes <paramref name="frameCount"/> opaque frames of <paramref name="width"/> x <paramref name="height"/>, each one flat color that differs
        /// from the other frames, at 10 fps into <paramref name="folder"/>, as &lt;name&gt;.fvstream. Every block of a frame compresses alike,
        /// so each frame packs well. Destroy the returned frame video when done.
        /// </summary>
        /// <param name="losslessPass">The bake's lossless pass.</param>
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
        /// Reads frame <paramref name="frame"/> from an open stream file and unpacks it into <paramref name="frameData"/>, which this allocates
        /// with the decoder's slack. Returns the frame's size: its block map plus its stored blocks.
        /// </summary>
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
