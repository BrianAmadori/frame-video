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
        Material otherMaterial;
        Texture2D otherTexture;
        GameObject owner;
        MeshRenderer meshRenderer;
        FrameVideoSurface surface;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);

            // 30x18 pads to 32x20, so the crop is 30/32 = 0.9375 wide and 18/20 = 0.9 high.
            video = TestFrameVideos.BakeBlack(folder, "Ember", 3, 30, 18);

            material = new Material(Shader.Find("Unlit/Texture"));
            otherMaterial = new Material(Shader.Find("Unlit/Texture"));
            otherTexture = new Texture2D(4, 4);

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
            Object.DestroyImmediate(otherMaterial);
            Object.DestroyImmediate(otherTexture);
            Object.DestroyImmediate(video);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Show_CropsThePaddingOnTopOfTheMaterialsTilingAndOffset()
        {
            // Tiling (1, 1) and offset (0.25, 0.5) scaled by the crop (0.9375, 0.9): (0.9375, 0.9, 0.234375, 0.45).
            material.SetTextureScale("_MainTex", new Vector2(1, 1));
            material.SetTextureOffset("_MainTex", new Vector2(0.25f, 0.5f));

            ShowVideo();

            MaterialPropertyBlock block = BlockAt(0);
            Texture frame = block.GetTexture("_MainTex");
            Assert.IsNotNull(frame);
            Assert.AreEqual("Ember", frame.name);

            Vector4 scaleOffset = block.GetVector("_MainTex_ST");
            Assert.AreEqual(0.9375f, scaleOffset.x, 1e-6f);
            Assert.AreEqual(0.9f, scaleOffset.y, 1e-6f);
            Assert.AreEqual(0.234375f, scaleOffset.z, 1e-6f);
            Assert.AreEqual(0.45f, scaleOffset.w, 1e-6f);
        }

        [Test]
        public void Show_OnSlotOne_LeavesSlotZeroAlone()
        {
            meshRenderer.sharedMaterials = new[] { otherMaterial, material };
            surface.materialIndex = 1;

            ShowVideo();

            Assert.IsTrue(BlockAt(0).isEmpty, "slot 0 gets no property block");
            Assert.AreEqual("Ember", BlockAt(1).GetTexture("_MainTex").name);
        }

        [Test]
        public void Disable_OnASlotWithNoEarlierBlock_ClearsTheBlock()
        {
            ShowVideo();

            surface.enabled = false;

            Assert.IsTrue(BlockAt(0).isEmpty);
            Assert.IsFalse(meshRenderer.HasPropertyBlock());

            // With no override left, a texture set on the material afterwards is what the renderer uses.
            material.mainTexture = otherTexture;
            Assert.IsFalse(BlockAt(0).HasTexture("_MainTex"));
        }

        [Test]
        public void Disable_OnASlotWithAnEarlierBlock_PutsItsValuesBack()
        {
            Vector4 earlierScaleOffset = new Vector4(0.5f, 0.5f, 0.1f, 0.2f);
            MaterialPropertyBlock earlier = new MaterialPropertyBlock();
            earlier.SetTexture("_MainTex", otherTexture);
            earlier.SetVector("_MainTex_ST", earlierScaleOffset);
            earlier.SetColor("_Color", Color.red);
            meshRenderer.SetPropertyBlock(earlier, 0);

            ShowVideo();
            surface.enabled = false;

            MaterialPropertyBlock block = BlockAt(0);
            Assert.AreSame(otherTexture, block.GetTexture("_MainTex"));
            Assert.AreEqual(earlierScaleOffset, block.GetVector("_MainTex_ST"));
            Assert.AreEqual(Color.red, block.GetColor("_Color"), "another script's value stays");
        }

        [Test]
        public void APerSlotValueSetAfterTheFirstFrame_SurvivesTheNextFrame()
        {
            ShowVideo();

            // A hit flash another script sets on the video's slot after the first frame, read first so the frame stays.
            MaterialPropertyBlock flash = BlockAt(0);
            flash.SetColor("_Color", Color.red);
            meshRenderer.SetPropertyBlock(flash, 0);

            // 3 frames at 10 fps: 0.15 s is frame 1.
            surface.time = 0.15f;
            InvokeLateUpdate();

            Assert.AreEqual(1, surface.showingFrame);
            MaterialPropertyBlock slot = BlockAt(0);
            Assert.AreEqual(Color.red, slot.GetColor("_Color"), "the per-slot value stays");
            Assert.AreEqual("Ember", slot.GetTexture("_MainTex").name);
        }

        [TestCase(1f, 0f, false)]
        [TestCase(1f, 0.25f, true)]
        [TestCase(0.5f, 0.5f, false)]
        [TestCase(-1f, 1f, false)]
        [TestCase(-1f, 0.5f, true)]
        public void ReachesPastFrame_ChecksTheMappedRange(float tiling, float offset, bool expected)
        {
            // The mapped range runs from offset to offset + tiling: [0, 1], [0.25, 1.25], [0.5, 1], [0, 1] flipped, [-0.5, 0.5] flipped.
            Assert.AreEqual(expected, FrameVideoSurfaceEditor.ReachesPastFrame(tiling, offset));
        }

        [Test]
        public void ClearingTheTextureProperty_TakesTheFrameOff()
        {
            ShowVideo();

            surface.textureProperty = "";
            InvokeLateUpdate();

            Assert.AreSame(video, surface.showingVideo, "the surface still shows the video, on nothing");
            Assert.IsTrue(BlockAt(0).isEmpty);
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

        void ShowVideo()
        {
            surface.textureProperty = "_MainTex";
            surface.video = video;

            // OnEnable shows the surface's own video at once.
            surface.enabled = false;
            surface.enabled = true;

            Assert.AreSame(video, surface.showingVideo);
        }

        void InvokeLateUpdate()
        {
            typeof(FrameVideoSurface).GetMethod("LateUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(surface, null);
        }

        MaterialPropertyBlock BlockAt(int materialIndex)
        {
            MaterialPropertyBlock block = new MaterialPropertyBlock();
            meshRenderer.GetPropertyBlock(block, materialIndex);
            return block;
        }
    }
}
