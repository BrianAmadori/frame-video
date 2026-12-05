using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoSurfaceRendererTests
    {
        string folder;
        FrameVideo video;
        Material material;
        GameObject owner;
        MeshRenderer meshRenderer;
        FrameVideoSurface surface;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            video = TestFrameVideos.BakeBlack(folder, "Ember", 3);

            material = new Material(Shader.Find("Unlit/Texture"));
            material.SetTextureScale("_MainTex", new Vector2(2, 3));

            owner = new GameObject("Frame Video Renderer Test");
            meshRenderer = owner.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = material;
            surface = owner.AddComponent<FrameVideoSurface>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(owner);
            Object.DestroyImmediate(material);
            Object.DestroyImmediate(video);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Show_OnARenderer_SetsTheFrameThroughAPropertyBlockAndLeavesTheMaterialAlone()
        {
            ShowVideo("_MainTex");

            MaterialPropertyBlock block = new MaterialPropertyBlock();
            meshRenderer.GetPropertyBlock(block);
            Texture frame = block.GetTexture("_MainTex");

            Assert.IsNotNull(frame);
            Assert.AreEqual("Ember", frame.name);
            Assert.AreEqual(new Vector4(2, 3, 0, 0), block.GetVector("_MainTex_ST"), "the 8x8 frame has no padding, so the material's own tiling stays");
            Assert.IsNull(material.mainTexture, "the material asset keeps its own texture");
        }

        [Test]
        public void Disable_PutsTheMaterialsOwnTextureBack()
        {
            ShowVideo("_MainTex");

            surface.enabled = false;

            MaterialPropertyBlock block = new MaterialPropertyBlock();
            meshRenderer.GetPropertyBlock(block);
            Assert.AreSame(Texture2D.whiteTexture, block.GetTexture("_MainTex"), "a material with no texture gets the shaders' white default");
            Assert.AreEqual(new Vector4(2, 3, 0, 0), block.GetVector("_MainTex_ST"));
        }

        [Test]
        public void Reset_OnABuiltInShaderRenderer_PicksMainTex()
        {
            Object.DestroyImmediate(surface);
            surface = owner.AddComponent<FrameVideoSurface>();

            // Reset runs only from the inspector's menu or on an editor add, so call it as Unity does.
            typeof(FrameVideoSurface).GetMethod("Reset", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(surface, null);

            Assert.AreEqual("_MainTex", surface.textureProperty);
        }

        void ShowVideo(string textureProperty)
        {
            surface.textureProperty = textureProperty;
            surface.video = video;

            // OnEnable shows the surface's own video at once.
            surface.enabled = false;
            surface.enabled = true;

            Assert.AreSame(video, surface.showingVideo);
        }
    }
}
