using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Project Settings > Frame Video: the project-wide settings that ship with builds, in <see cref="FrameVideoSettings"/>.
    /// The page edits the defaults until the first change, which creates the asset at <see cref="AssetPath"/>.
    /// The per-machine settings, such as the ffmpeg path, stay in Preferences > Frame Video.
    /// </summary>
    static class FrameVideoSettingsProvider
    {
        /// <summary>Where the first edit creates the settings asset.</summary>
        internal const string AssetPath = "Assets/Resources/" + FrameVideoSettings.ResourceName + ".asset";

        static readonly GUIContent MaxAutoFileLabel = new GUIContent("Max Auto File Size (MB)");
        static readonly GUIContent CacheBudgetLabel = new GUIContent("Cache Budget (MB)");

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

            EditorGUILayout.LabelField("Which videos play from memory. A video's Load Type picks Auto, Streaming or Compressed In Memory, "
                + "and a surface's Compressed In Memory overrides it. These limits apply to Auto videos. They ship with builds.", EditorStyles.wordWrappedLabel);
            EditorGUILayout.Space();

            EditorGUI.BeginChangeCheck();
            SerializedProperty maxAutoFile = serialized.FindProperty(nameof(FrameVideoSettings.maxAutoFileMegabytes));
            EditorGUILayout.PropertyField(maxAutoFile, new GUIContent(MaxAutoFileLabel.text, maxAutoFile.tooltip));
            SerializedProperty cacheBudget = serialized.FindProperty(nameof(FrameVideoSettings.cacheBudgetMegabytes));
            EditorGUILayout.PropertyField(cacheBudget, new GUIContent(CacheBudgetLabel.text, cacheBudget.tooltip));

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

            EditorGUILayout.Space();
            string where = EditorUtility.IsPersistent(settings) ? AssetDatabase.GetAssetPath(settings) : AssetPath + ", on the first change";
            EditorGUILayout.LabelField($"Saved in {where}.", EditorStyles.miniLabel);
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
