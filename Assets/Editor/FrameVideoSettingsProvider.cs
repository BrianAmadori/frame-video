using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>Draws Project Settings > Frame Video, which edits the <see cref="FrameVideoSettings"/> that ship with builds.</summary>
    /// <remarks>
    /// Shows the defaults until the first change, which creates the asset at <see cref="AssetPath"/>.
    /// The settings of one machine, such as the ffmpeg path, are in Preferences > Frame Video.
    /// </remarks>
    static class FrameVideoSettingsProvider
    {
        /// <summary>Where the first edit creates the settings asset.</summary>
        internal const string AssetPath = "Assets/Resources/" + FrameVideoSettings.ResourceName + ".asset";

        static readonly GUIContent MaxAutoFileLabel = new GUIContent("Max In-Memory Video Size (MB)");
        static readonly GUIContent CacheBudgetLabel = new GUIContent("Memory Budget (MB)");

        [SettingsProvider]
        static SettingsProvider Create()
        {
            return new SettingsProvider("Project/Frame Video", SettingsScope.Project)
            {
                guiHandler = _ => Draw(),
                keywords = new[] { "frame video", "cache", "memory", "budget", "load", "stream" },
            };
        }

        [InitializeOnLoadMethod]
        static void ApplyAfterScriptReload()
        {
            // Delay it, because Resources.Load can't run while the editor loads the domain.
            EditorApplication.delayCall += () => FrameVideoSettings.Current.Apply();
        }

        static void Draw()
        {
            FrameVideoSettings settings = FrameVideoSettings.Current;
            SerializedObject serialized = new SerializedObject(settings);

            EditorGUILayout.LabelField("Auto Load Type Settings", EditorStyles.boldLabel);

            // Widen the label column, because the default cuts off the longest label.
            float labelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Max(labelWidth, EditorStyles.label.CalcSize(MaxAutoFileLabel).x + 8);

            EditorGUI.BeginChangeCheck();
            SerializedProperty maxAutoFile = serialized.FindProperty(nameof(FrameVideoSettings.maxAutoFileMegabytes));
            EditorGUILayout.PropertyField(maxAutoFile, new GUIContent(MaxAutoFileLabel.text, maxAutoFile.tooltip));
            SerializedProperty cacheBudget = serialized.FindProperty(nameof(FrameVideoSettings.cacheBudgetMegabytes));
            EditorGUILayout.PropertyField(cacheBudget, new GUIContent(CacheBudgetLabel.text, cacheBudget.tooltip));
            EditorGUIUtility.labelWidth = labelWidth;

            if (EditorGUI.EndChangeCheck())
            {
                if (EditorUtility.IsPersistent(settings))
                {
                    serialized.ApplyModifiedProperties();
                }
                else
                {
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    CreateAsset(settings);
                }

                settings.Apply();
            }
        }

        /// <summary>Sets the Load Type of the video files with these <paramref name="guids"/>, without importing them again.</summary>
        /// <remarks>When <paramref name="settings"/> is an asset, records an undo step and saves it.</remarks>
        internal static void SetLoadType(FrameVideoSettings settings, string[] guids, FrameVideoLoadType loadType)
        {
            bool isAsset = EditorUtility.IsPersistent(settings);
            if (isAsset)
                Undo.RecordObject(settings, "Change Load Type");

            bool isChanged = false;
            foreach (string guid in guids)
                isChanged |= settings.SetLoadType(guid, loadType);

            if (!isChanged || !isAsset)
                return;

            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssetIfDirty(settings);
        }

        /// <summary>Returns the current settings as an asset, which it creates when there is none.</summary>
        internal static FrameVideoSettings CurrentAsset()
        {
            FrameVideoSettings settings = FrameVideoSettings.Current;
            if (!EditorUtility.IsPersistent(settings))
                CreateAsset(settings);

            return settings;
        }

        /// <summary>Saves the default instance as the project's settings asset, and makes it the current settings.</summary>
        static void CreateAsset(FrameVideoSettings settings)
        {
            if (!AssetDatabase.IsValidFolder("Assets/Resources"))
                AssetDatabase.CreateFolder("Assets", "Resources");

            settings.hideFlags = HideFlags.None;
            AssetDatabase.CreateAsset(settings, AssetPath);
            AssetDatabase.SaveAssets();
            FrameVideoSettings.SetCurrent(settings);
        }
    }
}
