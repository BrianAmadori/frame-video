using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The <see cref="FrameVideoSurface"/> inspector. It warns when another UI graphic on the object
    /// keeps the surface's frames from showing, and offers to replace that graphic with a <see cref="FrameVideoImage"/>.
    /// </summary>
    [CustomEditor(typeof(FrameVideoSurface))]
    class FrameVideoSurfaceEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            FrameVideoSurface surface = (FrameVideoSurface)target;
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
