using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.PackageManager.UI;
using UnityEngine;
using UnityEngine.Rendering;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Picks and makes the material the surface inspector offers for a video baked with motion: Frame Video/Unlit Motion in the built-in pipeline,
    /// and the Unlit Motion Shader Graph of the package's URP or HDRP sample in those pipelines.
    /// </summary>
    static class FrameVideoMotionMaterial
    {
        /// <summary>The render pipeline a project draws with, as far as the motion shaders go.</summary>
        internal enum Pipeline
        {
            BuiltIn,
            Universal,
            HighDefinition,

            /// <summary>A pipeline the package has no graph for. It gets the built-in shader, which may not draw there.</summary>
            Other
        }

        /// <summary>The shader of a motion material on a mesh in the built-in pipeline.</summary>
        public const string ShaderName = "Frame Video/Unlit Motion";

        public const string PackageName = "com.brian.framevideo";

        /// <summary>The Frame Video Motion sub-graph, Runtime/Shaders/Frame Video Motion.shadersubgraph.</summary>
        public const string SubGraphGuid = "9d9ac336371a79440a1e6f52c97ed311";

        /// <summary>The sub-graph's Custom Function file, Runtime/Shaders/FrameVideoSampleMotionShaderGraph.hlsl.</summary>
        public const string ShaderGraphIncludeGuid = "7fcd00f37d4f4f219bb6558b1516379f";

        /// <summary>The Unlit Motion graph of the URP sample, Samples~/URP/Unlit Motion.shadergraph. Importing the sample keeps its GUID.</summary>
        public const string UniversalUnlitGuid = "807b5fe048bf46329000975e0177d15b";

        /// <summary>The Unlit Motion graph of the HDRP sample, Samples~/HDRP/Unlit Motion.shadergraph.</summary>
        public const string HighDefinitionUnlitGuid = "9e82013b2d044910965ef5b39cec8bcf";

        public const string UniversalSample = "URP Motion Shaders";
        public const string HighDefinitionSample = "HDRP Motion Shaders";

        const string UniversalAssetType = "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset";
        const string HighDefinitionAssetType = "UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset";

        /// <summary>The pipeline of a render pipeline asset's full type name: built-in for none, Other for a pipeline the package has no graph for.</summary>
        internal static Pipeline PipelineOf(string pipelineAssetType)
        {
            if (string.IsNullOrEmpty(pipelineAssetType))
                return Pipeline.BuiltIn;
            if (pipelineAssetType == UniversalAssetType)
                return Pipeline.Universal;
            if (pipelineAssetType == HighDefinitionAssetType)
                return Pipeline.HighDefinition;
            return Pipeline.Other;
        }

        /// <summary>The pipeline the project draws with now: the quality level's pipeline asset, or the graphics settings' one.</summary>
        internal static Pipeline CurrentPipeline => PipelineOf(GraphicsSettings.currentRenderPipeline?.GetType().FullName);

        /// <summary>The package sample that holds <paramref name="pipeline"/>'s graphs, or null when its motion shader is built in.</summary>
        internal static string SampleName(Pipeline pipeline)
        {
            switch (pipeline)
            {
                case Pipeline.Universal:
                    return UniversalSample;
                case Pipeline.HighDefinition:
                    return HighDefinitionSample;
                default:
                    return null;
            }
        }

        /// <summary>The GUID of <paramref name="pipeline"/>'s Unlit Motion graph, or null when its motion shader is built in.</summary>
        internal static string UnlitGraphGuid(Pipeline pipeline)
        {
            switch (pipeline)
            {
                case Pipeline.Universal:
                    return UniversalUnlitGuid;
                case Pipeline.HighDefinition:
                    return HighDefinitionUnlitGuid;
                default:
                    return null;
            }
        }

        /// <summary>
        /// The motion shader for a mesh in <paramref name="pipeline"/>: Frame Video/Unlit Motion in the built-in pipeline and in pipelines
        /// without a graph, otherwise the imported sample's Unlit Motion graph, found by its GUID wherever the sample went. Null when that sample isn't imported.
        /// </summary>
        internal static Shader ShaderFor(Pipeline pipeline)
        {
            string guid = UnlitGraphGuid(pipeline);
            if (guid == null)
                return Shader.Find(ShaderName);

            string path = AssetDatabase.GUIDToAssetPath(guid);
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<Shader>(path);
        }

        /// <summary>
        /// True when <paramref name="shader"/> shows motion: it has the _FrameVideoMotion property, as the built-in motion shaders do,
        /// or it is a Shader Graph that uses the Frame Video Motion sub-graph or its Custom Function file, which declare the motion
        /// properties as shader globals rather than material properties.
        /// </summary>
        internal static bool ShowsMotion(Shader shader)
        {
            if (shader == null)
                return false;
            if (shader.FindPropertyIndex("_FrameVideoMotion") >= 0)
                return true;

            // The surface inspector asks on every repaint, so a graph's answer is kept until the project changes.
            ForgetWhenTheProjectChanges();
            if (graphShowsMotion.TryGetValue(shader, out bool shows))
                return shows;

            string path = AssetDatabase.GetAssetPath(shader);
            shows = false;
            if (!string.IsNullOrEmpty(path) && path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase))
            {
                string subGraph = AssetDatabase.GUIDToAssetPath(SubGraphGuid);
                string include = AssetDatabase.GUIDToAssetPath(ShaderGraphIncludeGuid);
                shows = AssetDatabase.GetDependencies(path, true).Any(dependency => dependency == subGraph || dependency == include);
            }

            graphShowsMotion[shader] = shows;
            return shows;
        }

        /// <summary>
        /// The package sample named <paramref name="sampleName"/>, or null when Package Manager doesn't list it,
        /// as in the package's own project, where the package is the project's Assets folder. Kept until the project changes, as an import does.
        /// </summary>
        internal static Sample? FindSample(string sampleName)
        {
            ForgetWhenTheProjectChanges();
            if (samples.TryGetValue(sampleName, out Sample? found))
                return found;

            found = null;
            foreach (Sample sample in Sample.FindByPackage(PackageName, null))
            {
                if (sample.displayName == sampleName)
                    found = sample;
            }

            samples[sampleName] = found;
            return found;
        }

        static readonly Dictionary<Shader, bool> graphShowsMotion = new Dictionary<Shader, bool>();
        static readonly Dictionary<string, Sample?> samples = new Dictionary<string, Sample?>();
        static bool isForgettingOnProjectChange;

        static void ForgetWhenTheProjectChanges()
        {
            if (isForgettingOnProjectChange)
                return;

            isForgettingOnProjectChange = true;
            EditorApplication.projectChanged += () =>
            {
                graphShowsMotion.Clear();
                samples.Clear();
            };
        }

        /// <summary>
        /// A new material with <paramref name="shader"/> that looks like <paramref name="oldMaterial"/> where it can: the color from _BaseColor or _Color,
        /// and the tiling and offset of <paramref name="frameProperty"/>. A video with alpha blends with it; others draw opaque.
        /// <paramref name="oldMaterial"/> isn't changed.
        /// </summary>
        public static Material Make(Shader shader, Material oldMaterial, string frameProperty, FrameVideo video, Pipeline pipeline)
        {
            Material material = new Material(shader);

            if (oldMaterial != null)
            {
                if (oldMaterial.HasProperty("_BaseColor"))
                    material.SetColor("_BaseColor", oldMaterial.GetColor("_BaseColor"));
                else if (oldMaterial.HasProperty("_Color"))
                    material.SetColor("_BaseColor", oldMaterial.GetColor("_Color"));

                if (!string.IsNullOrEmpty(frameProperty) && oldMaterial.HasProperty(frameProperty))
                {
                    material.SetTextureScale("_BaseMap", oldMaterial.GetTextureScale(frameProperty));
                    material.SetTextureOffset("_BaseMap", oldMaterial.GetTextureOffset(frameProperty));
                }
            }

            bool hasAlpha = FrameVideoFormatChoice.TryBaked(video, out FrameVideoBlockFormat baked) && baked.hasAlpha;
            SetUpSurface(material, pipeline, hasAlpha);
            return material;
        }

        /// <summary>
        /// Sets <paramref name="material"/> to draw opaque or to blend by alpha. The built-in shader takes its blend state from properties.
        /// The graphs take a surface type, which the pipeline's own material code turns into blend state, keywords, passes and render queue.
        /// That code runs for opaque materials too, as the pipelines expect of a material made from script.
        /// </summary>
        static void SetUpSurface(Material material, Pipeline pipeline, bool isTransparent)
        {
            switch (pipeline)
            {
                case Pipeline.Universal:
                    // The URP graphs allow material overrides. _Blend 0 is Alpha.
                    material.SetFloat("_Surface", isTransparent ? 1 : 0);
                    material.SetFloat("_Blend", 0);
                    InvokePipelineEditor("UnityEditor.BaseShaderGUI, Unity.RenderPipelines.Universal.Editor", "UpdateMaterialSurfaceOptions", isTransparent, material, true);
                    return;

                case Pipeline.HighDefinition:
                    // _BlendMode 0 is Alpha.
                    material.SetFloat("_SurfaceType", isTransparent ? 1 : 0);
                    material.SetFloat("_BlendMode", 0);
                    InvokePipelineEditor("UnityEditor.Rendering.HighDefinition.HDShaderUtils, Unity.RenderPipelines.HighDefinition.Editor", "ResetMaterialKeywords", isTransparent, material);
                    return;

                default:
                    if (!isTransparent)
                        return;
                    material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                    material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                    material.SetFloat("_ZWrite", 0);
                    material.SetOverrideTag("RenderType", "Transparent");
                    material.renderQueue = (int)RenderQueue.Transparent;
                    return;
            }
        }

        /// <summary>
        /// Calls a static method of a pipeline's editor code, which the package can't reference: it must compile in projects without that pipeline.
        /// When the method isn't there, as in another version of the pipeline, a material that should blend warns that it may not.
        /// </summary>
        static void InvokePipelineEditor(string typeName, string methodName, bool isTransparent, params object[] arguments)
        {
            Type type = Type.GetType(typeName);
            MethodInfo method = type?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == arguments.Length);
            if (method == null)
            {
                if (isTransparent)
                    Debug.LogWarning($"{typeName.Split(',')[0]}.{methodName} wasn't found, so the motion material may draw opaque. Set its Surface Type to Transparent.");
                return;
            }

            method.Invoke(null, arguments);
        }
    }
}
