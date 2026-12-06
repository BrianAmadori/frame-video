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
            Texture2D image = new Texture2D(width, height, TextureFormat.RGBA32, false);
            Color32[] pixels = new Color32[width * height];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = new Color32(0, 0, 0, 255);
            }

            image.SetPixels32(pixels);
            byte[] png = image.EncodeToPNG();
            Object.DestroyImmediate(image);

            List<string> imagePaths = new List<string>(frameCount);
            for (int i = 0; i < frameCount; i++)
            {
                string imagePath = Path.Combine(folder, $"{name}_{i}.png");
                File.WriteAllBytes(imagePath, png);
                imagePaths.Add(imagePath);
            }

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = name;
            video.frameRate = 10;
            video.streamId = name + "-id";

            string streamPath = Path.Combine(folder, name + ".fvstream");
            Assert.AreEqual(FrameVideoBakeResult.Baked, FrameVideoBaker.BakeImages(video, imagePaths, streamPath), $"{name} didn't bake");
            video.streamPathOverride = streamPath;
            return video;
        }
    }
}
