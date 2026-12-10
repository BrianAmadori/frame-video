using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoMotionBakeTests
    {
        const int Size = 64;

        string folder;
        FrameVideo video;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = "Motion";
            video.frameRate = 10;
            video.interpolateMotion = true;
            video.storedFrameInterval = 2;
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoBaker.MotionThreadsForTests = 0;
            UnityEngine.Object.DestroyImmediate(video);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        /// <summary>Seeded noise, alpha 255.</summary>
        static byte[] Noise(int width, int height, int seed)
        {
            System.Random random = new System.Random(seed);
            byte[] pixels = new byte[width * height * 4];
            random.NextBytes(pixels);
            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }

            return pixels;
        }

        static byte[] Moved(byte[] source, int width, int height, int dx, int dy)
        {
            byte[] moved = new byte[source.Length];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int sx = Math.Min(Math.Max(x - dx, 0), width - 1);
                    int sy = Math.Min(Math.Max(y - dy, 0), height - 1);
                    Buffer.BlockCopy(source, (sy * width + sx) * 4, moved, (y * width + x) * 4, 4);
                }
            }

            return moved;
        }

        /// <summary><paramref name="count"/> frames of noise moving right 4 px a frame.</summary>
        static List<byte[]> MovingNoise(int count)
        {
            byte[] start = Noise(Size, Size, 21);
            List<byte[]> frames = new List<byte[]>(count);
            for (int i = 0; i < count; i++)
            {
                frames.Add(Moved(start, Size, Size, 4 * i, 0));
            }

            return frames;
        }

        string Bake(List<byte[]> frames, string name)
        {
            string path = Path.Combine(folder, name);
            Assert.AreEqual(FrameVideoBakeResult.Baked, TestFrameVideos.Bake(video, frames, Size, Size, false, path));
            return path;
        }

        static FrameVideoStreamHeader ReadHeader(string path, out byte[][] fields)
        {
            using (FileStream stream = File.OpenRead(path))
            {
                FrameVideoStreamHeader header = FrameVideoStreamFormat.ReadHeader(stream);
                fields = new byte[header.motionPairCount][];
                byte[] packed = new byte[header.motionFieldSize];
                for (int i = 0; i < header.motionPairCount; i++)
                {
                    fields[i] = new byte[header.motionFieldSize + FrameVideoLz4Decoder.Slack];
                    FrameVideoStreamFormat.ReadMotionField(stream, header, i, packed, fields[i]);
                }

                return header;
            }
        }

        [Test]
        public void MotionKernels_BurstAndManaged_BuildTheSameField()
        {
            byte[] a = Noise(96, 64, 5);
            byte[] b = Moved(a, 96, 64, -5, 3);
            byte[] middle = Moved(a, 96, 64, -2, 1);
            FrameVideoMotionSettings settings = new FrameVideoMotionSettings { interval = 2, blockSize = 8, searchRange = 16 };

            byte[] managed = FrameVideoMotionField.Build(a, b, new[] { middle }, 96, 64, false, settings, 1, FrameVideoMotionKernels.Managed).stored;
            byte[] burst = FrameVideoMotionField.Build(a, b, new[] { middle }, 96, 64, false, settings, 1, FrameVideoMotionBurst.Kernels).stored;

            CollectionAssert.AreEqual(managed, burst);

#if FRAME_VIDEO_BURST
            int isBurst = 0;
            FrameVideoMotionBurst.IsBurst(ref isBurst);
            Assert.AreEqual(1, isBurst, "Burst runs the motion loops.");
#endif
        }

        [Test]
        public void BakeFrames_WithMotion_StoresEveryOtherFrameAndTheMoveBetween()
        {
            // 9 frames moving 4 px a frame store frames 0, 2, 4, 6 and 8 at 5 fps, and 4 pairs, each moving 8 px.
            string path = Bake(MovingNoise(9), "Moving.fvstream");

            FrameVideoStreamHeader header = ReadHeader(path, out byte[][] fields);
            Assert.AreEqual(4, header.version);
            Assert.AreEqual(5, header.frameCount);
            Assert.AreEqual(5f, header.framesPerSecond);
            Assert.AreEqual(4, header.motionPairCount);
            Assert.AreEqual(9, header.motionSourceFrameCount);
            Assert.AreEqual(0.9f, video.length, 1e-5f);
            Assert.AreEqual(2, video.motionInterval);
            Assert.AreEqual(5f, video.framesPerSecond);
            StringAssert.StartsWith("every 2nd frame", video.motionResult);

            int blockCount = header.motionGridWidth * header.motionGridHeight;
            Assert.AreEqual(64, blockCount);
            for (int row = 2; row < 6; row++)
            {
                for (int column = 2; column < 6; column++)
                {
                    int block = row * 8 + column;
                    Assert.AreEqual(8, (sbyte)fields[0][block], $"x of block {column}, {row}");
                    Assert.AreEqual(0, (sbyte)fields[0][blockCount + block], $"y of block {column}, {row}");
                    Assert.AreEqual(1, (fields[0][blockCount * 2 + (block >> 3)] >> (block & 7)) & 1, $"block {column}, {row} warps");
                }
            }
        }

        [Test]
        public void BakeFrames_WithMotion_WritesTheSameStreamOnAnyThreadCount()
        {
            List<byte[]> frames = MovingNoise(9);

            FrameVideoBaker.MotionThreadsForTests = 1;
            byte[] one = File.ReadAllBytes(Bake(frames, "One.fvstream"));
            FrameVideoBaker.MotionThreadsForTests = 4;
            byte[] four = File.ReadAllBytes(Bake(frames, "Four.fvstream"));

            CollectionAssert.AreEqual(one, four);
        }

        // D decoded frames at interval N store 0, N, 2N and so on plus the last decoded frame, and last D / 10 s at 10 fps decoded.
        // The pair before the last frame is (D - 1) - (stored - 2) x N decoded frames long, and moves 4 px per decoded frame.
        [TestCase(5, 2)] // 0, 2, 4: the last pair is 2 frames long, 8 px.
        [TestCase(7, 2)] // 0, 2, 4, 6: 8 px.
        [TestCase(5, 3)] // 0, 3, 4: the last pair is 1 frame long, with no frame between, so it crossfades.
        [TestCase(7, 3)] // 0, 3, 6: 12 px.
        public void BakeFrames_WithMotion_KeepsTheSourcesLength(int decodedFrames, int interval)
        {
            video.storedFrameInterval = interval;
            if (interval == 3)
                video.motionSearchRange = FrameVideoMotionSearchRange.Pixels16;

            FrameVideoStreamHeader header = ReadHeader(Bake(MovingNoise(decodedFrames), $"Length{decodedFrames}x{interval}.fvstream"), out byte[][] fields);

            int stored = FrameVideoTiming.MotionStoredFrameCount(decodedFrames, interval);
            Assert.AreEqual(stored, header.frameCount);
            Assert.AreEqual(decodedFrames, header.motionSourceFrameCount);
            Assert.AreEqual(decodedFrames / 10f, video.length, 1e-5f);
            Assert.AreEqual(stored - 1, video.FrameAt(video.length - 0.01f), "the last decoded frame's time shows the last stored frame");
            Assert.AreEqual(stored - 1, video.FrameAt(video.length + 1), "Hold ends on the last stored frame");

            int lastGap = decodedFrames - 1 - (stored - 2) * interval;
            if (lastGap == 1)
            {
                Assert.AreEqual(0, header.motionPackedSizes[stored - 2], "a pair with no frame between crossfades");
                return;
            }

            int blockCount = header.motionGridWidth * header.motionGridHeight;
            int block = 3 * 8 + 3;
            Assert.AreEqual(4 * lastGap, (sbyte)fields[stored - 2][block], "the last pair's vector spans its own gap");
            Assert.AreEqual(1, (fields[stored - 2][blockCount * 2 + (block >> 3)] >> (block & 7)) & 1);
        }

        [Test]
        public void BakeFrames_LoopingWithMotion_RepeatsEveryDecodedFrame()
        {
            // 8 frames store 0, 2, 4, 6 and 7, and loop every 0.8 s.
            video.wrap = FrameVideoWrap.Loop;
            ReadHeader(Bake(MovingNoise(8), "Loop.fvstream"), out byte[][] _);

            Assert.AreEqual(5, video.frameCount);
            Assert.AreEqual(0.8f, video.length, 1e-5f);
            Assert.AreEqual(0, video.FrameAt(0.85f));
            Assert.AreEqual(4, video.FrameAt(0.75f));
        }

        [Test]
        public void BakeFrames_BoludinWithMotion_KeepsTheSameFields()
        {
            List<byte[]> frames = MovingNoise(9);

            video.losslessPass = FrameVideoLosslessPass.Lz4;
            ReadHeader(Bake(frames, "Lz4.fvstream"), out byte[][] lz4Fields);
            video.losslessPass = FrameVideoLosslessPass.Boludin;
            FrameVideoStreamHeader header = ReadHeader(Bake(frames, "Boludin.fvstream"), out byte[][] boludinFields);

            Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, header.compression);
            Assert.AreEqual(lz4Fields.Length, boludinFields.Length);
            for (int i = 0; i < lz4Fields.Length; i++)
            {
                CollectionAssert.AreEqual(lz4Fields[i], boludinFields[i], $"pair {i}");
            }
        }

        [Test]
        public void BakeFrames_WithoutMotion_StaysVersion3()
        {
            video.interpolateMotion = false;
            FrameVideoStreamHeader header = ReadHeader(Bake(MovingNoise(4), "Plain.fvstream"), out byte[][] _);

            Assert.AreEqual(3, header.version);
            Assert.AreEqual(4, header.frameCount);
            Assert.AreEqual(0, video.motionInterval);
            Assert.IsEmpty(video.motionResult ?? "");
        }

        [Test]
        public void Surface_PlayingAMotionVideo_BlendsTowardTheNextFrame()
        {
            video.streamId = "motion-id";
            string path = Bake(MovingNoise(9), "Surface.fvstream");
            video.streamPathOverride = path;

            Material material = new Material(Shader.Find(FrameVideoMotionMaterial.ShaderName));
            GameObject owner = GameObject.CreatePrimitive(PrimitiveType.Quad);
            try
            {
                MeshRenderer meshRenderer = owner.GetComponent<MeshRenderer>();
                meshRenderer.sharedMaterial = material;
                FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
                surface.textureProperty = "_BaseMap";

                // 0.1 s into a 5 fps video is half way from frame 0 to frame 1. The next frame is read ahead in the background,
                // so the surface blends once it has it.
                MaterialPropertyBlock block = new MaterialPropertyBlock();
                float t = 0;
                for (int attempt = 0; attempt < 100 && t == 0; attempt++)
                {
                    surface.Show(video, 0.1f);
                    meshRenderer.GetPropertyBlock(block, 0);
                    t = block.GetVector("_FrameVideoMotionParams").x;
                    if (t == 0)
                        Thread.Sleep(10);
                }

                Assert.AreEqual(0.5f, t, 1e-4f);
                Assert.AreNotEqual(block.GetTexture("_BaseMap"), block.GetTexture("_FrameVideoNext"));
                Assert.IsNotNull(block.GetTexture("_FrameVideoMotion"));

                // The video's last frame shows alone, for its own decoded frame.
                surface.Show(video, 0.85f);
                meshRenderer.GetPropertyBlock(block, 0);
                Assert.AreEqual(0f, block.GetVector("_FrameVideoMotionParams").x);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
                UnityEngine.Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void Surface_JumpingBackward_BlendsOnceTheNextFrameIsReadWithoutAnotherShow()
        {
            // A scrubbed Timeline or a paused director shows a time once. After a jump backward, the read-ahead turns backward,
            // yet the surface must still get the frame after the shown one and start blending on its own.
            video.streamId = "motion-id";
            video.streamPathOverride = Bake(MovingNoise(9), "Backward.fvstream");

            Material material = new Material(Shader.Find(FrameVideoMotionMaterial.ShaderName));
            GameObject owner = GameObject.CreatePrimitive(PrimitiveType.Quad);
            try
            {
                MeshRenderer meshRenderer = owner.GetComponent<MeshRenderer>();
                meshRenderer.sharedMaterial = material;
                FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
                surface.textureProperty = "_BaseMap";

                // Stored frames sit every 0.2 s. Show the last one, then jump back to half way between stored frames 1 and 2.
                surface.Show(video, 0.85f);
                surface.Show(video, 0.3f);

                // Only polling runs from here on, as the surface's update does: no other Show.
                MaterialPropertyBlock block = new MaterialPropertyBlock();
                float t = 0;
                for (int attempt = 0; attempt < 200 && t == 0; attempt++)
                {
                    surface.PollBlendFrame();
                    meshRenderer.GetPropertyBlock(block, 0);
                    t = block.GetVector("_FrameVideoMotionParams").x;
                    if (t == 0)
                        Thread.Sleep(10);
                }

                Assert.AreEqual(0.5f, t, 1e-4f, "the frame after the shown one arrived and the blend started");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
                UnityEngine.Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void Image_MotionVideo_DrawsWithTheMotionShaderAndGoesBack()
        {
            GameObject owner = new GameObject("Motion Image", typeof(RectTransform));
            try
            {
                FrameVideoImage image = owner.AddComponent<FrameVideoImage>();

                image.SetMotion(Texture2D.whiteTexture, Texture2D.blackTexture, new Vector4(0.5f, 0, 0, 0), new Vector4(1, 1, 0.1f, 0.1f));
                Assert.IsTrue(image.isDrawingMotion);
                Assert.AreEqual(FrameVideoImage.MotionShaderName, image.defaultMaterial.shader.name);
                Assert.AreEqual(0.5f, image.defaultMaterial.GetVector("_FrameVideoMotionParams").x);
                Assert.IsFalse(EditorUtility.IsPersistent(image.defaultMaterial), "the motion material is never saved");

                image.ClearMotion();
                Assert.IsFalse(image.isDrawingMotion);
                Assert.AreNotEqual(FrameVideoImage.MotionShaderName, image.defaultMaterial.shader.name);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [Test]
        public void SurfaceEditor_MotionVideoOnAnotherShader_OffersANewMaterialAndLeavesTheOldOne()
        {
            const string testFolder = "Assets/_FrameVideoMotionMaterialTest";
            AssetDatabase.CreateFolder("Assets", "_FrameVideoMotionMaterialTest");
            GameObject owner = GameObject.CreatePrimitive(PrimitiveType.Quad);
            try
            {
                video.streamId = "motion-id";
                video.streamPathOverride = Bake(MovingNoise(5), "Editor.fvstream");

                Material oldMaterial = new Material(Shader.Find("Unlit/Texture"));
                oldMaterial.SetTextureScale("_MainTex", new Vector2(0.5f, 1));
                string oldPath = testFolder + "/Old.mat";
                AssetDatabase.CreateAsset(oldMaterial, oldPath);
                AssetDatabase.SaveAssets();
                byte[] oldBytes = File.ReadAllBytes(oldPath);

                MeshRenderer meshRenderer = owner.GetComponent<MeshRenderer>();
                meshRenderer.sharedMaterial = oldMaterial;
                FrameVideoSurface surface = owner.AddComponent<FrameVideoSurface>();
                surface.video = video;
                surface.textureProperty = "_MainTex";

                Assert.IsTrue(FrameVideoSurfaceEditor.NeedsMotionMaterial(video, oldMaterial));

                Material made = FrameVideoSurfaceEditor.CreateMotionMaterial(surface, meshRenderer, oldMaterial);
                try
                {
                    Assert.AreEqual(FrameVideoMotionMaterial.ShaderName, made.shader.name);
                    Assert.AreEqual(made, meshRenderer.sharedMaterial);
                    Assert.AreEqual("_BaseMap", surface.textureProperty);
                    Assert.AreEqual(new Vector2(0.5f, 1), made.GetTextureScale("_BaseMap"));
                    Assert.IsFalse(FrameVideoSurfaceEditor.NeedsMotionMaterial(video, made));

                    AssetDatabase.SaveAssets();
                    CollectionAssert.AreEqual(oldBytes, File.ReadAllBytes(oldPath), "the old material is untouched");
                }
                finally
                {
                    AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(made));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
                AssetDatabase.DeleteAsset(testFolder);
            }
        }
    }
}
