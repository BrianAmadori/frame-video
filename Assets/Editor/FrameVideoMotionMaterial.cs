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
    /// <summary>Creates a material that shows a video baked with motion, with the motion shader of the project's pipeline.</summary>
    static class FrameVideoMotionMaterial
    {
        /// <summary>The render pipeline of a project, which decides its motion shader.</summary>
        internal enum Pipeline
        {
            BuiltIn,
            Universal,
            HighDefinition,

            /// <summary>A pipeline that the package has no graph for. It gets the built-in shader, which may not draw there.</summary>
            Other
        }

        /// <summary>The shader of a motion material on a mesh in the built-in pipeline.</summary>
        public const string ShaderName = "Frame Video/Unlit Motion";

        public const string PackageName = "com.brian.framevideo";

        /// <summary>The GUID of the Frame Video Motion sub-graph, Runtime/Shaders/Frame Video Motion.shadersubgraph.</summary>
        public const string SubGraphGuid = "9d9ac336371a79440a1e6f52c97ed311";

        /// <summary>The GUID of the sub-graph's Custom Function file, Runtime/Shaders/FrameVideoSampleMotionShaderGraph.hlsl.</summary>
        public const string ShaderGraphIncludeGuid = "7fcd00f37d4f4f219bb6558b1516379f";

        /// <summary>The GUID of the URP sample's Unlit Motion graph, Samples~/URP/Unlit Motion.shadergraph. Importing the sample keeps it.</summary>
        public const string UniversalUnlitGuid = "807b5fe048bf46329000975e0177d15b";

        /// <summary>The GUID of the HDRP sample's Unlit Motion graph, Samples~/HDRP/Unlit Motion.shadergraph. Importing the sample keeps it.</summary>
        public const string HighDefinitionUnlitGuid = "9e82013b2d044910965ef5b39cec8bcf";

        public const string UniversalSample = "URP Motion Shaders";
        public const string HighDefinitionSample = "HDRP Motion Shaders";

        const string UniversalAssetType = "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset";
        const string HighDefinitionAssetType = "UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset";

        /// <summary>Returns the pipeline of a render pipeline asset's full type name. Null or empty is the built-in pipeline.</summary>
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

        /// <summary>The pipeline that the project draws with now, from the quality level or graphics settings.</summary>
        internal static Pipeline CurrentPipeline => PipelineOf(GraphicsSettings.currentRenderPipeline?.GetType().FullName);

        /// <summary>Returns the name of the package sample with <paramref name="pipeline"/>'s graphs, or null without one.</summary>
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

        /// <summary>Returns the GUID of <paramref name="pipeline"/>'s Unlit Motion graph, or null without one.</summary>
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

        /// <summary>Returns the mesh motion shader of <paramref name="pipeline"/>, or null when its sample isn't imported.</summary>
        /// <remarks>
        /// URP and HDRP get the Unlit Motion graph of their sample, wherever it is in the project. The others get Frame Video/Unlit Motion.
        /// </remarks>
        internal static Shader ShaderFor(Pipeline pipeline)
        {
            string guid = UnlitGraphGuid(pipeline);
            if (guid == null)
                return Shader.Find(ShaderName);

            string path = AssetDatabase.GUIDToAssetPath(guid);
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<Shader>(path);
        }

        /// <summary>
        /// Returns true when <paramref name="shader"/> has the _FrameVideoMotion property, or is a graph that uses
        /// the Frame Video Motion sub-graph or its Custom Function file.
        /// </summary>
        internal static bool ShowsMotion(Shader shader)
        {
            if (shader == null)
                return false;
            if (shader.FindPropertyIndex("_FrameVideoMotion") >= 0)
                return true;

            // Keep the result until the project changes, because an inspector can need it on every repaint.
            ForgetWhenTheProjectChanges();
            if (graphShowsMotion.TryGetValue(shader, out bool shows))
                return shows;

            // Check the dependencies, because a graph's motion properties are shader globals.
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

        /// <summary>Returns the package sample named <paramref name="sampleName"/>, or null when Package Manager doesn't list it.</summary>
        /// <remarks>
        /// Package Manager doesn't list the samples in the package's own project, where the package is the Assets folder.
        /// Keeps the result until the project changes.
        /// </remarks>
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

        /// <summary>Creates a material with <paramref name="shader"/> that keeps the look of <paramref name="oldMaterial"/>.</summary>
        /// <remarks>
        /// Copies its color, and the tiling and offset of its <paramref name="frameProperty"/>.
        /// Blends by alpha when <paramref name="video"/> has alpha. <paramref name="oldMaterial"/> can be null, and doesn't change.
        /// </remarks>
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

        /// <summary>Sets <paramref name="material"/> to draw opaque or to blend by alpha.</summary>
        /// <remarks>
        /// The graphs only have a surface type, so the pipeline's own editor code must set the blend state, keywords, passes and render queue.
        /// Materials created from script need that code even when they are opaque.
        /// </remarks>
        static void SetUpSurface(Material material, Pipeline pipeline, bool isTransparent)
        {
            switch (pipeline)
            {
                case Pipeline.Universal:
                    // We can set this because the URP graphs allow material overrides.
                    material.SetFloat("_Surface", isTransparent ? 1 : 0);
                    // _Blend 0 is Alpha.
                    material.SetFloat("_Blend", 0);
                    InvokePipelineEditor("UnityEditor.BaseShaderGUI, Unity.RenderPipelines.Universal.Editor", "UpdateMaterialSurfaceOptions", isTransparent, material, true);
                    return;

                case Pipeline.HighDefinition:
                    material.SetFloat("_SurfaceType", isTransparent ? 1 : 0);
                    // _BlendMode 0 is Alpha.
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
        /// Calls a static method of a pipeline's editor code through reflection, because the package must compile without that pipeline.
        /// </summary>
        /// <remarks>
        /// When the method doesn't exist, as in another version of the pipeline, warns that a blending material may draw opaque.
        /// </remarks>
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
