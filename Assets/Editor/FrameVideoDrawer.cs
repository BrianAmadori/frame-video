using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Draws a <see cref="FrameVideo"/> field, such as <see cref="FrameVideoSurface.video"/>, as an object field that also takes
    /// a dropped video file or image folder, and assigns the frame video that comes from it. A dropped video file is set to import as a frame video,
    /// which bakes it, when it isn't yet. An image folder is encoded into a video first, through the encode wizard, when no frame video comes from it yet.
    /// </summary>
    [CustomPropertyDrawer(typeof(FrameVideo))]
    class FrameVideoDrawer : PropertyDrawer
    {
        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            // The drop is handled first: the object field would turn a video clip or a folder away as the wrong type.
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

                // The bake shows a progress bar, so it runs after this GUI pass, on the same objects and field.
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
