using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Draws a <see cref="FrameVideo"/> field that also takes a dropped video file or image folder, and assigns its frame video.
    /// </summary>
    /// <remarks>
    /// Sets the importer of a dropped video file to Frame Video, which bakes it, unless it is baked already.
    /// Opens the encode wizard for an image folder without a frame video.
    /// </remarks>
    [CustomPropertyDrawer(typeof(FrameVideo))]
    class FrameVideoDrawer : PropertyDrawer
    {
        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            // Handle the drop first, because the object field rejects clips and folders.
            AcceptSourceDrop(position, property);
            EditorGUI.ObjectField(position, property, typeof(FrameVideo), label);
        }

        static void AcceptSourceDrop(Rect position, SerializedProperty property)
        {
            Event current = Event.current;
            bool isDragOverField = (current.type == EventType.DragUpdated || current.type == EventType.DragPerform) && position.Contains(current.mousePosition);
            bool acceptsDrop = isDragOverField && GUI.enabled;
            if (!acceptsDrop)
                return;

            string sourcePath = FrameVideoSources.FindSource(DragAndDrop.objectReferences);
            if (sourcePath == null)
                return;

            DragAndDrop.visualMode = DragAndDropVisualMode.Link;

            if (current.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();

                // Assign after this GUI pass, because the bake shows a progress bar.
                Object[] targets = property.serializedObject.targetObjects;
                string propertyPath = property.propertyPath;
                EditorApplication.delayCall += () => AssignFromSource(targets, propertyPath, sourcePath);
            }

            current.Use();
        }

        static void AssignFromSource(Object[] targets, string propertyPath, string sourcePath)
        {
            FrameVideoSources.FindOrCreate(sourcePath, video => Assign(targets, propertyPath, video));
        }

        static void Assign(Object[] targets, string propertyPath, FrameVideo video)
        {
            Object[] liveTargets = Array.FindAll(targets, target => target != null);
            if (liveTargets.Length == 0)
                return;

            SerializedObject serializedObject = new SerializedObject(liveTargets);
            SerializedProperty property = serializedObject.FindProperty(propertyPath);
            if (property == null)
                return;

            property.objectReferenceValue = video;
            serializedObject.ApplyModifiedProperties();
        }
    }
}
