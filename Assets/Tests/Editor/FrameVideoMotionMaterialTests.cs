using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Pipeline = Brian.FrameVideo.FrameVideoMotionMaterial.Pipeline;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Which motion shader Create Motion Material picks for a pipeline, and the shipped sub-graph and sample graphs it relies on.
    /// These run without a render pipeline or Shader Graph: the URP and HDRP graphs are checked as files.
    /// </summary>
    public class FrameVideoMotionMaterialTests
    {
        // The pipelines by name: the enum is internal, and a public test can't take it.
        [TestCase(null, "BuiltIn")]
        [TestCase("", "BuiltIn")]
        [TestCase("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset", "Universal")]
        [TestCase("UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset", "HighDefinition")]
        [TestCase("Studio.Rendering.CustomPipelineAsset", "Other")]
        [TestCase("UniversalRenderPipelineAsset", "Other")]
        public void PipelineOf_TheAssetType_IsThePipeline(string assetType, string expected)
        {
            Assert.AreEqual(expected, FrameVideoMotionMaterial.PipelineOf(assetType).ToString());
        }

        [Test]
        public void CurrentPipeline_InThisProject_IsBuiltIn()
        {
            Assert.AreEqual(Pipeline.BuiltIn, FrameVideoMotionMaterial.CurrentPipeline);
        }

        [Test]
        public void ShaderFor_BuiltInOrAnotherPipeline_IsTheBuiltInMotionShader()
        {
            Assert.AreEqual(FrameVideoMotionMaterial.ShaderName, FrameVideoMotionMaterial.ShaderFor(Pipeline.BuiltIn).name);
            Assert.AreEqual(FrameVideoMotionMaterial.ShaderName, FrameVideoMotionMaterial.ShaderFor(Pipeline.Other).name);
            Assert.IsNull(FrameVideoMotionMaterial.SampleName(Pipeline.BuiltIn));
            Assert.IsNull(FrameVideoMotionMaterial.SampleName(Pipeline.Other));
        }

        [Test]
        public void ShaderFor_UrpOrHdrpWithoutTheSampleImported_IsNone()
        {
            // The samples live in Samples~, which this project doesn't import.
            Assert.IsNull(FrameVideoMotionMaterial.ShaderFor(Pipeline.Universal));
            Assert.IsNull(FrameVideoMotionMaterial.ShaderFor(Pipeline.HighDefinition));
            Assert.AreEqual(FrameVideoMotionMaterial.UniversalSample, FrameVideoMotionMaterial.SampleName(Pipeline.Universal));
            Assert.AreEqual(FrameVideoMotionMaterial.HighDefinitionSample, FrameVideoMotionMaterial.SampleName(Pipeline.HighDefinition));
        }

        [Test]
        public void ShowsMotion_TheMotionShadersButNotOthers()
        {
            Assert.IsTrue(FrameVideoMotionMaterial.ShowsMotion(Shader.Find(FrameVideoMotionMaterial.ShaderName)));
            Assert.IsTrue(FrameVideoMotionMaterial.ShowsMotion(Shader.Find("Frame Video/UI Motion")));
            Assert.IsFalse(FrameVideoMotionMaterial.ShowsMotion(Shader.Find("Unlit/Texture")));
            Assert.IsFalse(FrameVideoMotionMaterial.ShowsMotion(null));
        }

        [Test]
        public void SubGraph_CallsTheIncludeThatDeclaresTheMotionProperties()
        {
            string subGraphPath = AssetDatabase.GUIDToAssetPath(FrameVideoMotionMaterial.SubGraphGuid);
            StringAssert.EndsWith("Runtime/Shaders/Frame Video Motion.shadersubgraph", subGraphPath);
            string includePath = AssetDatabase.GUIDToAssetPath(FrameVideoMotionMaterial.ShaderGraphIncludeGuid);
            StringAssert.EndsWith("Runtime/Shaders/FrameVideoSampleMotionShaderGraph.hlsl", includePath);

            string subGraph = File.ReadAllText(subGraphPath);
            StringAssert.Contains($"\"m_FunctionSource\": \"{FrameVideoMotionMaterial.ShaderGraphIncludeGuid}\"", subGraph);
            StringAssert.Contains("\"m_FunctionName\": \"FrameVideoMotion\"", subGraph);

            string include = File.ReadAllText(includePath);
            foreach (string property in new[] { "_FrameVideoNext", "_FrameVideoMotion", "_FrameVideoMotionParams", "_FrameVideoMotionScale" })
                StringAssert.IsMatch($@"\b{property}\b", include);
            StringAssert.Contains("void FrameVideoMotion_float(UnityTexture2D Frame, float2 UV, out float4 Color)", include);
        }

        [TestCase("URP", FrameVideoMotionMaterial.UniversalSample, FrameVideoMotionMaterial.UniversalUnlitGuid)]
        [TestCase("HDRP", FrameVideoMotionMaterial.HighDefinitionSample, FrameVideoMotionMaterial.HighDefinitionUnlitGuid)]
        public void Sample_ShipsAnUnlitAndALitGraphOnTheSubGraph(string folder, string sampleName, string unlitGuid)
        {
            string packageRoot = PackageRoot();
            string manifest = File.ReadAllText(Path.Combine(packageRoot, "package.json"));
            StringAssert.Contains($"\"displayName\": \"{sampleName}\"", manifest);
            StringAssert.Contains($"\"path\": \"Samples~/{folder}\"", manifest);

            string sampleFolder = Path.Combine(packageRoot, "Samples~", folder);
            StringAssert.Contains("guid: " + unlitGuid, File.ReadAllText(Path.Combine(sampleFolder, "Unlit Motion.shadergraph.meta")));

            foreach (string graphName in new[] { "Unlit Motion", "Lit Motion" })
            {
                string graph = File.ReadAllText(Path.Combine(sampleFolder, graphName + ".shadergraph"));
                StringAssert.Contains($"\"m_Path\": \"Frame Video/{folder}\"", graph, "each pipeline's shaders have their own names");
                StringAssert.Contains(FrameVideoMotionMaterial.SubGraphGuid, graph);
                StringAssert.Contains("\"m_OverrideReferenceName\": \"_BaseMap\"", graph);
                StringAssert.Contains("\"m_OverrideReferenceName\": \"_BaseColor\"", graph);
                StringAssert.IsMatch("\"useTilingAndOffset\": true", graph);

                // The include declares the motion properties, so a graph that also had them on its Blackboard wouldn't compile.
                Assert.IsFalse(Regex.IsMatch(graph, "\"m_OverrideReferenceName\": \"_FrameVideo"), graphName + " declares no motion property");
            }
        }

        [Test]
        public void Make_AlphaVideoOnTheBuiltInShader_BlendsByAlpha()
        {
            FrameVideo video = BakedVideo(TextureFormat.BC7);
            Material made = FrameVideoMotionMaterial.Make(Shader.Find(FrameVideoMotionMaterial.ShaderName), null, "_BaseMap", video, Pipeline.BuiltIn);
            try
            {
                Assert.AreEqual((int)UnityEngine.Rendering.RenderQueue.Transparent, made.renderQueue);
                Assert.AreEqual(0f, made.GetFloat("_ZWrite"));
            }
            finally
            {
                Object.DestroyImmediate(made);
                Object.DestroyImmediate(video);
            }
        }

        [TestCase("Universal")]
        [TestCase("HighDefinition")]
        public void Make_AlphaVideoForAPipelineThatIsNotInstalled_WarnsToSetTheSurfaceType(string pipelineName)
        {
            var pipeline = (Pipeline)System.Enum.Parse(typeof(Pipeline), pipelineName);
            // This project has neither pipeline, so the pipeline's own material code isn't there to set the blend state.
            FrameVideo video = BakedVideo(TextureFormat.BC7);
            Material made = null;
            try
            {
                LogAssert.Expect(LogType.Warning, new Regex("Set its Surface Type to Transparent"));
                made = FrameVideoMotionMaterial.Make(Shader.Find(FrameVideoMotionMaterial.ShaderName), null, "_BaseMap", video, pipeline);
            }
            finally
            {
                Object.DestroyImmediate(made);
                Object.DestroyImmediate(video);
            }
        }

        [Test]
        public void Make_OpaqueVideo_LeavesTheSurfaceAlone()
        {
            FrameVideo video = BakedVideo(TextureFormat.DXT1);
            Material made = FrameVideoMotionMaterial.Make(Shader.Find(FrameVideoMotionMaterial.ShaderName), null, "_BaseMap", video, Pipeline.Universal);
            try
            {
                LogAssert.NoUnexpectedReceived();
                Assert.AreNotEqual((int)UnityEngine.Rendering.RenderQueue.Transparent, made.renderQueue);
            }
            finally
            {
                Object.DestroyImmediate(made);
                Object.DestroyImmediate(video);
            }
        }

        static FrameVideo BakedVideo(TextureFormat format)
        {
            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.frameCount = 2;
            video.framesPerSecond = 10;
            video.textureFormat = format;
            return video;
        }

        /// <summary>The package's root folder: Assets in the package's own project, Packages/com.brian.framevideo elsewhere.</summary>
        static string PackageRoot()
        {
            string subGraphPath = AssetDatabase.GUIDToAssetPath(FrameVideoMotionMaterial.SubGraphGuid);
            return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(subGraphPath), "..", ".."));
        }
    }
}
