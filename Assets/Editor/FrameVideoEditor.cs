using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The <see cref="FrameVideo"/> inspector. It works like Unity's importers: edits to the bake settings wait for Apply,
    /// which re-bakes, or Revert. It also shows the playback settings, the read-only bake result,
    /// whether the bake is up to date with its source and settings, and a Bake button.
    /// </summary>
    [CustomEditor(typeof(FrameVideo))]
    class FrameVideoEditor : Editor
    {
        /// <summary>The settings that change the stream file, the ones <see cref="FrameVideoBaker.CombineBakeHash"/> reads.</summary>
        static readonly string[] BakeSettingNames = { "maxSize", "frameRate", "format", "blackThreshold" };

        /// <summary>The settings a surface reads as it plays, which apply at once.</summary>
        static readonly string[] PlaybackSettingNames = { "filterMode", "wrap" };

        static readonly string[] ResultNames = { "width", "height", "contentWidth", "contentHeight", "frameCount", "framesPerSecond", "textureFormat", "streamId" };

        /// <summary>
        /// The unapplied bake settings of each frame video an inspector shows, by instance ID.
        /// They outlive the inspector, so an inspector rebuilt while its frame video stays selected keeps them.
        /// </summary>
        static readonly Dictionary<int, PendingSettings> PendingSettingsByVideo = new Dictionary<int, PendingSettings>();

        static bool IsReloading;

        PendingSettings pending;
        SerializedObject pendingObject;

        /// <summary>The instance ID of the frame video <see cref="pending"/> belongs to, which stays known after the frame video is deleted.</summary>
        int pendingVideoId;

        /// <summary>The hash of the source files, or null when the source is missing.</summary>
        string sourceHash;

        bool isImageFolder;

        /// <summary>A hidden copy of a frame video that holds bake settings edited in the inspector and not applied yet.</summary>
        sealed class PendingSettings
        {
            public FrameVideo copy;

            /// <summary>True once the user edited the copy. Until then, the copy follows the frame video.</summary>
            public bool isEdited;
        }

        [InitializeOnLoadMethod]
        static void WatchReloads()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () => IsReloading = true;
        }

        void OnEnable()
        {
            PreparePendingSettings();
            RefreshSourceHash();
            EditorApplication.projectChanged += OnProjectChanged;
        }

        void OnDisable()
        {
            EditorApplication.projectChanged -= OnProjectChanged;

            if (pending == null)
                return;

            bool keepsEdits = !IsReloading && target != null && Selection.Contains(target);
            if (keepsEdits)
                return;

            bool asksToApply = !IsReloading && target != null && hasPendingChanges && !EditorApplication.isPlayingOrWillChangePlaymode;
            if (asksToApply)
            {
                string message = $"Unapplied bake settings for '{AssetDatabase.GetAssetPath(target)}'.";
                if (EditorUtility.DisplayDialog("Unapplied frame video settings", message, "Apply", "Revert"))
                    Apply();
            }

            PendingSettingsByVideo.Remove(pendingVideoId);
            DestroyImmediate(pending.copy);
            pending = null;
        }

        public override void OnInspectorGUI()
        {
            FrameVideo video = (FrameVideo)target;

            // Another inspector of the same frame video closed and destroyed the shared copy.
            bool hasPending = pending != null && pending.copy != null;
            if (!hasPending)
                PreparePendingSettings();

            serializedObject.Update();
            if (!pending.isEdited)
                Revert();

            pendingObject.Update();

            EditorGUILayout.LabelField("Bake Settings", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();

            for (int i = 0; i < BakeSettingNames.Length; i++)
            {
                EditorGUILayout.PropertyField(pendingObject.FindProperty(BakeSettingNames[i]));
            }

            if (EditorGUI.EndChangeCheck())
            {
                pendingObject.ApplyModifiedPropertiesWithoutUndo();
                pending.isEdited = true;
            }

            bool hasChanges = hasPendingChanges;

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();

                using (new EditorGUI.DisabledScope(!hasChanges))
                {
                    if (GUILayout.Button("Revert", GUILayout.Width(70)))
                        Revert();

                    if (GUILayout.Button("Apply", GUILayout.Width(70)))
                    {
                        Apply();
                        GUIUtility.ExitGUI();
                    }
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Playback Settings", EditorStyles.boldLabel);

            for (int i = 0; i < PlaybackSettingNames.Length; i++)
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty(PlaybackSettingNames[i]));
            }

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Bake Result", EditorStyles.boldLabel);

            using (new EditorGUI.DisabledScope(true))
            {
                for (int i = 0; i < ResultNames.Length; i++)
                {
                    EditorGUILayout.PropertyField(serializedObject.FindProperty(ResultNames[i]));
                }

                string sourcePath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
                EditorGUILayout.ObjectField("Source", AssetDatabase.LoadMainAssetAtPath(sourcePath), typeof(Object), false);
            }

            EditorGUILayout.Space();
            DrawBakeStatus(video, hasChanges);

            // Apply bakes with the edited settings. Bake re-bakes with the applied ones, so it waits until the edits are applied or reverted.
            using (new EditorGUI.DisabledScope(hasChanges))
            {
                if (GUILayout.Button("Bake"))
                {
                    FrameVideoBaker.Bake(video);
                    RefreshSourceHash();
                    GUIUtility.ExitGUI();
                }
            }
        }

        /// <summary>True when the edited bake settings differ from the frame video's.</summary>
        bool hasPendingChanges
        {
            get
            {
                bool isEdited = pending != null && pending.isEdited;
                if (!isEdited)
                    return false;

                serializedObject.Update();
                pendingObject.Update();

                for (int i = 0; i < BakeSettingNames.Length; i++)
                {
                    bool isSame = SerializedProperty.DataEquals(pendingObject.FindProperty(BakeSettingNames[i]), serializedObject.FindProperty(BakeSettingNames[i]));
                    if (!isSame)
                        return true;
                }

                return false;
            }
        }

        void PreparePendingSettings()
        {
            pendingVideoId = target.GetInstanceID();
            bool hasLivePending = PendingSettingsByVideo.TryGetValue(pendingVideoId, out pending) && pending.copy != null;

            if (!hasLivePending)
            {
                FrameVideo copy = Instantiate((FrameVideo)target);
                copy.hideFlags = HideFlags.HideAndDontSave;
                pending = new PendingSettings { copy = copy };
                PendingSettingsByVideo[pendingVideoId] = pending;
            }

            pendingObject = new SerializedObject(pending.copy);
        }

        /// <summary>
        /// Copies the edited bake settings into the frame video, as one undo step, and re-bakes it.
        /// </summary>
        void Apply()
        {
            serializedObject.Update();
            pendingObject.Update();

            for (int i = 0; i < BakeSettingNames.Length; i++)
            {
                serializedObject.CopyFromSerializedProperty(pendingObject.FindProperty(BakeSettingNames[i]));
            }

            serializedObject.ApplyModifiedProperties();
            pending.isEdited = false;

            FrameVideoBaker.Bake((FrameVideo)target);
            RefreshSourceHash();
        }

        /// <summary>
        /// Drops the edited bake settings: the edit copy takes the frame video's settings again.
        /// </summary>
        void Revert()
        {
            pendingObject.Update();

            for (int i = 0; i < BakeSettingNames.Length; i++)
            {
                pendingObject.CopyFromSerializedProperty(serializedObject.FindProperty(BakeSettingNames[i]));
            }

            pendingObject.ApplyModifiedPropertiesWithoutUndo();
            pending.isEdited = false;
        }

        void DrawBakeStatus(FrameVideo video, bool hasChanges)
        {
            FrameVideo settings = pending.copy;

            if (sourceHash == null)
            {
                EditorGUILayout.HelpBox("The source, a video file or a folder of images, is missing.", MessageType.Warning);
                return;
            }

            bool needsFrameRate = isImageFolder && settings.frameRate <= 0;
            if (needsFrameRate)
            {
                EditorGUILayout.HelpBox("Set a frame rate above 0: an image folder has no frame rate of its own.", MessageType.Error);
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

            bool isUpToDate = FrameVideoBaker.CombineBakeHash(settings, sourceHash) == video.bakeHash;
            if (isUpToDate)
                EditorGUILayout.HelpBox("Up to date.", MessageType.Info);
            else if (hasChanges)
                EditorGUILayout.HelpBox("Stale: Apply to bake with the edited settings.", MessageType.Warning);
            else
                EditorGUILayout.HelpBox("Stale: the source or the bake settings changed since the last bake.", MessageType.Warning);
        }

        void RefreshSourceHash()
        {
            FrameVideo video = (FrameVideo)target;
            string sourcePath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
            List<string> sourceFiles = FrameVideoBaker.ListSourceFiles(sourcePath);

            isImageFolder = AssetDatabase.IsValidFolder(sourcePath);
            sourceHash = null;

            if (sourceFiles != null)
                sourceHash = FrameVideoBaker.ComputeSourceHash(sourceFiles);
        }

        void OnProjectChanged()
        {
            // A source changed on disk, or a bake finished: the status reads the source again.
            if (target == null)
                return;

            RefreshSourceHash();
            Repaint();
        }
    }
}
