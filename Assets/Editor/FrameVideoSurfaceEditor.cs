using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>Draws the inspector of a <see cref="FrameVideoSurface"/>, and warns when the frames can't show right.</summary>
    /// <remarks>
    /// Shows the texture property only on an object with a renderer.
    /// Offers a motion material, or a <see cref="FrameVideoImage"/> in place of another UI graphic.
    /// </remarks>
    [CustomEditor(typeof(FrameVideoSurface))]
    class FrameVideoSurfaceEditor : Editor
    {
        static readonly GUIContent CompressedInMemoryLabel = new GUIContent("Compressed In Memory", FrameVideoSurface.CompressedInMemoryTooltip);

        static readonly GUIContent FramesReadLateLabel = new GUIContent("Frames Read Late", "Frames the surface waited for since it was enabled, because the read-ahead hadn't read them yet. The first frame and a jump count. Steady playback, forward or backward, shouldn't add to it. A frame that fails to read isn't counted: it's an error.");

        /// <summary>Keeps the count of frames read late current in play mode.</summary>
        public override bool RequiresConstantRepaint()
        {
            return Application.isPlaying;
        }

        public override void OnInspectorGUI()
        {
            FrameVideoSurface surface = (FrameVideoSurface)target;
            bool hasRenderer = surface.TryGetComponent(out Renderer renderer);

            serializedObject.Update();

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty("m_Script"));
            }

            if (hasRenderer)
                DrawPropertiesExcluding(serializedObject, "m_Script", nameof(FrameVideoSurface.compressedInMemory));
            else
                DrawPropertiesExcluding(serializedObject, "m_Script", nameof(FrameVideoSurface.compressedInMemory), nameof(FrameVideoSurface.textureProperty));

            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(FrameVideoSurface.compressedInMemory)), CompressedInMemoryLabel);

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.LabelField(FramesReadLateLabel, new GUIContent(surface.framesReadLate.ToString()));

            if (hasRenderer)
                WarnAboutRendererSetup(surface, renderer);

            bool hasOtherGraphic = surface.TryGetComponent(out Graphic graphic) && !(graphic is FrameVideoImage);
            if (!hasOtherGraphic)
                return;

            EditorGUILayout.HelpBox($"This object draws with a {graphic.GetType().Name}, so the surface's frames don't show. An object holds one UI graphic, and only a Frame Video Image shows the frames.", MessageType.Warning);

            if (GUILayout.Button("Replace with Frame Video Image"))
            {
                ReplaceWithFrameVideoImage(graphic);
                GUIUtility.ExitGUI();
            }
        }

        /// <summary>Warns when the renderer's setup can't show the frames right, and offers a motion material when the video needs one.</summary>
        static void WarnAboutRendererSetup(FrameVideoSurface surface, Renderer renderer)
        {
            Material[] materials = renderer.sharedMaterials;
            bool hasSlot = surface.materialIndex >= 0 && surface.materialIndex < materials.Length;
            if (!hasSlot)
            {
                EditorGUILayout.HelpBox($"The renderer has {materials.Length} material slots, so Material Index {surface.materialIndex} shows nothing.", MessageType.Warning);
                return;
            }

            Material material = materials[surface.materialIndex];
            string property = surface.textureProperty;
            if (material == null || string.IsNullOrEmpty(property))
                return;

            if (!material.HasProperty(property))
            {
                EditorGUILayout.HelpBox($"Material {material.name} has no {property} property, so the frames don't show. Set Texture Property to its main texture, such as _BaseMap in URP or _MainTex in built-in shaders.", MessageType.Warning);
                return;
            }

            OfferMotionMaterial(surface, renderer, material);

            Shader shader = material.shader;
            int propertyIndex = shader.FindPropertyIndex(property);
            bool hasNoScaleOffset = propertyIndex >= 0 && (shader.GetPropertyFlags(propertyIndex) & UnityEngine.Rendering.ShaderPropertyFlags.NoScaleOffset) != 0;
            FrameVideo video = surface.video;
            bool hasPadding = video != null && video.isBaked && (video.contentWidth < video.width || video.contentHeight < video.height);

            if (hasNoScaleOffset && hasPadding)
                EditorGUILayout.HelpBox($"{shader.name} marks {property} [NoScaleOffset], so the surface can't crop the bake's padding: {video.width - video.contentWidth} px on the right and {video.height - video.contentHeight} px at the top will show.", MessageType.Warning);

            if (!hasNoScaleOffset)
            {
                Vector2 tiling = material.GetTextureScale(property);
                Vector2 offset = material.GetTextureOffset(property);
                bool reachesPastFrame = ReachesPastFrame(tiling.x, offset.x) || ReachesPastFrame(tiling.y, offset.y);
                if (reachesPastFrame)
                    EditorGUILayout.HelpBox($"Material {material.name} maps {property} past the frame: tiling {tiling.x} x {tiling.y} with offset {offset.x} x {offset.y}. Frames are clamped textures, so the mesh shows stretched edge pixels or the bake's padding there. Keep the mapped range, offset to offset plus tiling, within 0 to 1 on each axis.", MessageType.Warning);
            }
        }

        /// <summary>
        /// Offers to create a motion material, or to import its sample, when <paramref name="material"/> ignores the video's motion.
        /// </summary>
        /// <remarks>Doesn't change <paramref name="material"/>, because other renderers may share it.</remarks>
        static void OfferMotionMaterial(FrameVideoSurface surface, Renderer renderer, Material material)
        {
            if (!NeedsMotionMaterial(surface.video, material))
                return;

            FrameVideo video = surface.video;
            string rate = video.framesPerSecond.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            FrameVideoMotionMaterial.Pipeline pipeline = FrameVideoMotionMaterial.CurrentPipeline;
            Shader motionShader = FrameVideoMotionMaterial.ShaderFor(pipeline);
            string sampleName = FrameVideoMotionMaterial.SampleName(pipeline);
            string offer = motionShader != null
                ? $"A material with the {motionShader.name} shader blends between the stored frames."
                : $"A material with the Unlit Motion graph of the package's {sampleName} sample blends between the stored frames, but the sample isn't imported.";
            EditorGUILayout.HelpBox($"{video.name} is baked with motion, but {material.shader.name} doesn't use it, so it plays stepped at {rate} fps. {offer}", MessageType.Info);

            if (motionShader == null && sampleName != null)
            {
                OfferSampleImport(sampleName);
                return;
            }

            if (GUILayout.Button("Create Motion Material"))
            {
                CreateMotionMaterial(surface, renderer, material);
                GUIUtility.ExitGUI();
            }
        }

        /// <summary>Offers to import the sample with the motion graphs, or says where to find them.</summary>
        static void OfferSampleImport(string sampleName)
        {
            UnityEditor.PackageManager.UI.Sample? sample = FrameVideoMotionMaterial.FindSample(sampleName);
            if (sample == null)
            {
                EditorGUILayout.HelpBox($"Package Manager doesn't list the {sampleName} sample here. Copy the graphs from the package's Samples~ folder.", MessageType.Warning);
                return;
            }

            if (GUILayout.Button($"Import {sampleName} Sample"))
            {
                sample.Value.Import(UnityEditor.PackageManager.UI.Sample.ImportOptions.HideImportWindow);
                GUIUtility.ExitGUI();
            }
        }

        /// <summary>Returns true when <paramref name="video"/> is baked with motion and <paramref name="material"/>'s shader can't show it.</summary>
        internal static bool NeedsMotionMaterial(FrameVideo video, Material material)
        {
            bool hasMotion = video != null && video.isBaked && video.motionInterval > 0;
            return hasMotion && material != null && !FrameVideoMotionMaterial.ShowsMotion(material.shader);
        }

        /// <summary>Creates a motion material for the project's pipeline and sets it on the surface's slot.</summary>
        /// <remarks>
        /// Saves it next to the renderer's scene or prefab, or in Assets. Returns null when it can't find the motion shader.
        /// Keeps the look of <paramref name="oldMaterial"/>, which doesn't change.
        /// One undo step reverts the slot and the texture property, but keeps the asset.
        /// </remarks>
        internal static Material CreateMotionMaterial(FrameVideoSurface surface, Renderer renderer, Material oldMaterial)
        {
            FrameVideoMotionMaterial.Pipeline pipeline = FrameVideoMotionMaterial.CurrentPipeline;
            Shader shader = FrameVideoMotionMaterial.ShaderFor(pipeline);
            if (shader == null)
            {
                string sampleName = FrameVideoMotionMaterial.SampleName(pipeline);
                string missing = sampleName != null ? $"Unlit Motion graph of the {sampleName} sample" : $"{FrameVideoMotionMaterial.ShaderName} shader";
                Debug.LogError($"The {missing} wasn't found, so no motion material was made.");
                return null;
            }

            Material material = FrameVideoMotionMaterial.Make(shader, oldMaterial, surface.textureProperty, surface.video, pipeline);
            string path = AssetDatabase.GenerateUniqueAssetPath($"{FolderOf(renderer)}/{surface.video.name} Motion.mat");
            AssetDatabase.CreateAsset(material, path);

            Undo.RecordObject(renderer, "Create Motion Material");
            Material[] materials = renderer.sharedMaterials;
            materials[surface.materialIndex] = material;
            renderer.sharedMaterials = materials;

            // Use _BaseMap, because the motion shaders use that name for the frame.
            if (surface.textureProperty != "_BaseMap")
            {
                Undo.RecordObject(surface, "Create Motion Material");
                surface.textureProperty = "_BaseMap";
            }

            EditorGUIUtility.PingObject(material);
            EditorApplication.QueuePlayerLoopUpdate();
            return material;
        }

        /// <summary>Returns the folder of the renderer's scene or prefab, or Assets when that isn't saved inside Assets.</summary>
        static string FolderOf(Renderer renderer)
        {
            string path = renderer.gameObject.scene.path;
            UnityEditor.SceneManagement.PrefabStage stage = UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(renderer.gameObject);
            if (stage != null)
                path = stage.assetPath;

            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets"))
                return "Assets";

            return System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        }

        /// <summary>Returns true when an axis maps the mesh's 0 to 1 UVs outside the frame.</summary>
        /// <remarks>The mapped range goes from offset to offset plus tiling, so a flipped axis (negative tiling) counts too.</remarks>
        internal static bool ReachesPastFrame(float tiling, float offset)
        {
            float start = Mathf.Min(offset, offset + tiling);
            float end = Mathf.Max(offset, offset + tiling);
            return start < 0 || end > 1;
        }

        /// <summary>
        /// Replaces <paramref name="graphic"/> with a <see cref="FrameVideoImage"/> of the same color, raycast target and maskable setting,
        /// as one undo step.
        /// </summary>
        static void ReplaceWithFrameVideoImage(Graphic graphic)
        {
            GameObject owner = graphic.gameObject;
            Color color = graphic.color;
            bool raycastTarget = graphic.raycastTarget;
            bool maskable = true;

            if (graphic is MaskableGraphic maskableGraphic)
                maskable = maskableGraphic.maskable;

            Undo.SetCurrentGroupName("Replace with Frame Video Image");
            int undoGroup = Undo.GetCurrentGroup();

            Undo.DestroyObjectImmediate(graphic);
            FrameVideoImage image = Undo.AddComponent<FrameVideoImage>(owner);
            image.color = color;
            image.raycastTarget = raycastTarget;
            image.maskable = maskable;

            Undo.CollapseUndoOperations(undoGroup);

            // Ask for an update, so the surface sets its frame on the new image.
            EditorApplication.QueuePlayerLoopUpdate();
        }
    }
}
