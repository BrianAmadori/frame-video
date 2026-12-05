using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The <see cref="FrameVideoSurface"/> inspector. It shows the texture property only on an object with a renderer,
    /// and warns when the renderer's material lacks it. It also warns when another UI graphic on the object
    /// keeps the surface's frames from showing, and offers to replace that graphic with a <see cref="FrameVideoImage"/>.
    /// </summary>
    [CustomEditor(typeof(FrameVideoSurface))]
    class FrameVideoSurfaceEditor : Editor
    {
        static readonly GUIContent FramesReadLateLabel = new GUIContent("Frames Read Late", "Frames the surface waited for since it was enabled, because the read-ahead hadn't read them yet. The first frame and a jump count. Steady playback, forward or backward, shouldn't add to it.");

        /// <summary>Keeps the frames-read-late count current while the game plays.</summary>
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
                DrawPropertiesExcluding(serializedObject, "m_Script");
            else
                DrawPropertiesExcluding(serializedObject, "m_Script", nameof(FrameVideoSurface.textureProperty));

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.LabelField(FramesReadLateLabel, new GUIContent(surface.framesReadLate.ToString()));

            if (hasRenderer)
                WarnOnMissingTextureProperty(surface, renderer);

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

        static void WarnOnMissingTextureProperty(FrameVideoSurface surface, Renderer renderer)
        {
            Material material = renderer.sharedMaterial;
            bool lacksProperty = material != null && !string.IsNullOrEmpty(surface.textureProperty) && !material.HasProperty(surface.textureProperty);
            if (lacksProperty)
                EditorGUILayout.HelpBox($"Material {material.name} has no {surface.textureProperty} property, so the frames don't show. Set Texture Property to its main texture, such as _BaseMap in URP or _MainTex in built-in shaders.", MessageType.Warning);
        }

        /// <summary>
        /// Swaps <paramref name="graphic"/> for a <see cref="FrameVideoImage"/> with the same color, raycast target and maskable setting,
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

            // The surface hands its frame to the new image on its next update.
            EditorApplication.QueuePlayerLoopUpdate();
        }
    }
}
