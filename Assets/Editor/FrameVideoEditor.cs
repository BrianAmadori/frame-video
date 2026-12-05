using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The <see cref="FrameVideo"/> inspector: the bake settings, the read-only bake result,
    /// whether the bake is up to date with its source and settings, and a Bake button.
    /// </summary>
    [CustomEditor(typeof(FrameVideo))]
    class FrameVideoEditor : Editor
    {
        static readonly string[] SettingNames = { "maxSize", "frameRate", "format", "filterMode", "blackThreshold", "wrap" };
        static readonly string[] ResultNames = { "width", "height", "contentWidth", "contentHeight", "frameCount", "framesPerSecond", "textureFormat", "streamId" };

        /// <summary>The hash of the source images when the inspector opened or last baked, or null when the source folder is missing.</summary>
        string sourceHash;

        void OnEnable()
        {
            RefreshSourceHash();
        }

        public override void OnInspectorGUI()
        {
            FrameVideo video = (FrameVideo)target;

            serializedObject.Update();

            for (int i = 0; i < SettingNames.Length; i++)
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty(SettingNames[i]));
            }

            serializedObject.ApplyModifiedProperties();

            using (new EditorGUI.DisabledScope(true))
            {
                for (int i = 0; i < ResultNames.Length; i++)
                {
                    EditorGUILayout.PropertyField(serializedObject.FindProperty(ResultNames[i]));
                }

                string sourcePath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
                EditorGUILayout.ObjectField("Source", AssetDatabase.LoadAssetAtPath<DefaultAsset>(sourcePath), typeof(DefaultAsset), false);
            }

            EditorGUILayout.Space();
            DrawBakeStatus(video);

            if (GUILayout.Button("Bake"))
            {
                FrameVideoBaker.Bake(video);
                RefreshSourceHash();
                GUIUtility.ExitGUI();
            }
        }

        void DrawBakeStatus(FrameVideo video)
        {
            if (video.frameRate <= 0)
            {
                EditorGUILayout.HelpBox("Set a frame rate above 0: an image folder has no frame rate of its own.", MessageType.Error);
                return;
            }

            if (sourceHash == null)
            {
                EditorGUILayout.HelpBox("The source folder is missing.", MessageType.Warning);
                return;
            }

            if (!video.isBaked)
            {
                EditorGUILayout.HelpBox("Not baked.", MessageType.Info);
                return;
            }

            if (!File.Exists(video.streamPath))
            {
                EditorGUILayout.HelpBox("Stale: the stream file beside the asset is missing.", MessageType.Warning);
                return;
            }

            bool isUpToDate = FrameVideoBaker.CombineBakeHash(video, sourceHash) == video.bakeHash;
            if (isUpToDate)
                EditorGUILayout.HelpBox("Up to date.", MessageType.Info);
            else
                EditorGUILayout.HelpBox("Stale: the source images or the bake settings changed since the last bake.", MessageType.Warning);
        }

        void RefreshSourceHash()
        {
            FrameVideo video = (FrameVideo)target;
            string folder = AssetDatabase.GUIDToAssetPath(video.sourceGuid);

            if (!AssetDatabase.IsValidFolder(folder))
            {
                sourceHash = null;
                return;
            }

            sourceHash = FrameVideoBaker.ComputeSourceHash(FrameVideoBaker.ListImages(folder));
        }
    }
}
