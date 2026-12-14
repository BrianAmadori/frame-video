using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Project Settings > Frame Video: the project-wide settings that ship with builds, in <see cref="FrameVideoSettings"/>.
    /// The page edits the defaults until the first change, which creates the asset at <see cref="AssetPath"/>.
    /// A video's inspector sets that video's Load Type here too, through <see cref="SetLoadType"/>.
    /// The per-machine settings, such as the ffmpeg path, stay in Preferences > Frame Video.
    /// </summary>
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
            // Resources.Load can't run while the editor is still loading the domain.
            EditorApplication.delayCall += () => FrameVideoSettings.Current.Apply();
        }

        static void Draw()
        {
            FrameVideoSettings settings = FrameVideoSettings.Current;
            SerializedObject serialized = new SerializedObject(settings);

            EditorGUILayout.LabelField("Auto Load Type Settings", EditorStyles.boldLabel);

            // The default label column cuts off the longest label, so it widens to fit it.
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

        /// <summary>
        /// Sets the Load Type of the videos imported from <paramref name="guids"/> in <paramref name="settings"/>, and saves the asset when it is one.
        /// Their importers stay as they are, so the videos aren't imported or baked again.
        /// </summary>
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

        /// <summary>The current settings as an asset: the one in Resources, or the defaults saved as the asset at <see cref="AssetPath"/>.</summary>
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
