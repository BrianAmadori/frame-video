using System.Collections.Generic;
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
        /// <summary>The settings that change the stream file.</summary>
        static readonly string[] BakeSettingNames = { "maxSize", "frameRate", "format", "blackThreshold" };

        /// <summary>The settings a surface reads as it plays, which apply at once.</summary>
        static readonly string[] PlaybackSettingNames = { "filterMode", "wrap" };

        static readonly string[] ResultNames = { "width", "height", "contentWidth", "contentHeight", "frameCount", "framesPerSecond", "textureFormat", "streamId" };

        const string SessionKeyPrefix = "Brian.FrameVideo.PendingSettings.";

        /// <summary>
        /// The unapplied bake settings of each frame video an inspector shows, by asset GUID.
        /// They outlive the inspector, so an inspector rebuilt for the same frame video picks them up again.
        /// </summary>
        static readonly Dictionary<string, PendingSettings> PendingSettingsByGuid = new Dictionary<string, PendingSettings>();

        static bool IsReloading;

        PendingSettings pending;
        SerializedObject pendingObject;

        /// <summary>The hash of the source files, or null when the source is missing.</summary>
        string sourceHash;

        /// <summary>
        /// A hidden copy of a frame video that holds bake settings edited in an inspector and not applied yet.
        /// Its edits also live in <see cref="SessionState"/>, so they survive a script reload.
        /// </summary>
        sealed class PendingSettings
        {
            public string guid;
            public FrameVideo copy;

            /// <summary>True once the user edited the copy. Until then, the copy follows the frame video.</summary>
            public bool isEdited;

            /// <summary>The number of open inspectors showing these edits.</summary>
            public int inspectorCount;

            public string sessionKey => SessionKeyPrefix + guid;
        }

        [InitializeOnLoadMethod]
        static void WatchReloads()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () => IsReloading = true;
        }

        void OnEnable()
        {
            TakePendingSettings();
            RefreshSourceHash();
            EditorApplication.projectChanged += OnProjectChanged;
        }

        void OnDisable()
        {
            EditorApplication.projectChanged -= OnProjectChanged;
            ReleasePendingSettings();
        }

        public override void OnInspectorGUI()
        {
            FrameVideo video = (FrameVideo)target;

            // The copy is gone when another inspector of the same frame video settled its edits.
            bool hasPending = pending != null && pending.copy != null;
            if (!hasPending)
                TakePendingSettings();

            serializedObject.Update();
            if (!pending.isEdited)
                CopyBakeSettings(serializedObject, pendingObject);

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
                SessionState.SetString(pending.sessionKey, EditorJsonUtility.ToJson(pending.copy));
            }

            bool hasChanges = HasPendingChanges(pending, video);

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();

                using (new EditorGUI.DisabledScope(!hasChanges))
                {
                    if (GUILayout.Button("Revert", GUILayout.Width(70)))
                        Revert(pending, video);

                    if (GUILayout.Button("Apply", GUILayout.Width(70)))
                    {
                        Apply(pending, video);
                        RefreshSourceHash();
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

                if (!string.IsNullOrEmpty(video.encodedFromGuid))
                {
                    string imageFolder = AssetDatabase.GUIDToAssetPath(video.encodedFromGuid);
                    EditorGUILayout.ObjectField("Encoded From", AssetDatabase.LoadMainAssetAtPath(imageFolder), typeof(Object), false);
                    EditorGUILayout.IntField("Encode Quality (CRF)", video.encodeQuality);
                }
            }

            EditorGUILayout.Space();

            if (FrameVideoStreams.BakesFromImageFolder(video))
            {
                DrawImageFolderSource(video);
                return;
            }

            DrawBakeStatus(video, hasChanges);

            bool canReview = video.isBaked && AssetDatabase.IsValidFolder(AssetDatabase.GUIDToAssetPath(video.encodedFromGuid));
            if (canReview)
            {
                if (GUILayout.Button("Review Against Source Images"))
                    FrameVideoEncodeReviewWindow.Open(video);
            }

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

        /// <summary>
        /// Takes the pending settings of the shown frame video: the ones another inspector left, the ones a script reload kept,
        /// or a new copy that follows the frame video.
        /// </summary>
        void TakePendingSettings()
        {
            FrameVideo video = (FrameVideo)target;
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(video));
            bool hasLivePending = PendingSettingsByGuid.TryGetValue(guid, out pending) && pending.copy != null;

            if (!hasLivePending)
            {
                FrameVideo copy = Instantiate(video);
                copy.hideFlags = HideFlags.HideAndDontSave;
                pending = new PendingSettings { guid = guid, copy = copy };

                string keptEdits = SessionState.GetString(pending.sessionKey, "");
                if (!string.IsNullOrEmpty(keptEdits))
                {
                    EditorJsonUtility.FromJsonOverwrite(keptEdits, copy);
                    pending.isEdited = true;
                }

                PendingSettingsByGuid[guid] = pending;
            }

            pending.inspectorCount++;
            pendingObject = new SerializedObject(pending.copy);
        }

        /// <summary>
        /// Lets go of the pending settings. Once no inspector has taken them back by the next editor update,
        /// unapplied edits ask Apply or Revert, and the copy is destroyed.
        /// </summary>
        void ReleasePendingSettings()
        {
            if (pending == null)
                return;

            PendingSettings released = pending;
            FrameVideo video = (FrameVideo)target;
            pending = null;
            released.inspectorCount--;

            // A script reload drops every inspector at once and can't wait for the next update.
            // The edits stay in SessionState, and the next inspector of the frame video brings them back.
            if (IsReloading)
            {
                ForgetPendingSettings(released, false);
                return;
            }

            // An inspector rebuild, such as a locked inspector's, disables this editor and enables a new one before the next update.
            EditorApplication.delayCall += () => SettleAbandonedSettings(released, video);
        }

        static void SettleAbandonedSettings(PendingSettings released, FrameVideo video)
        {
            bool isTakenBack = released.inspectorCount > 0;
            if (isTakenBack)
                return;

            // Entering or leaving play mode rebuilds the inspectors later. The edits stay in SessionState for them.
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                ForgetPendingSettings(released, false);
                return;
            }

            bool asksToApply = video != null && released.copy != null && HasPendingChanges(released, video);
            if (asksToApply)
            {
                string message = $"Unapplied bake settings for '{AssetDatabase.GetAssetPath(video)}'.";
                if (EditorUtility.DisplayDialog("Unapplied frame video settings", message, "Apply", "Revert"))
                    Apply(released, video);
            }

            ForgetPendingSettings(released, true);
        }

        /// <summary>
        /// Destroys the copy and drops its table entry. With <paramref name="clearsSession"/>, also drops the edits kept for a script reload.
        /// </summary>
        static void ForgetPendingSettings(PendingSettings released, bool clearsSession)
        {
            bool isCurrent = PendingSettingsByGuid.TryGetValue(released.guid, out PendingSettings current) && current == released;
            if (isCurrent)
                PendingSettingsByGuid.Remove(released.guid);

            if (released.copy != null)
                DestroyImmediate(released.copy);

            if (clearsSession)
                SessionState.EraseString(released.sessionKey);
        }

        /// <summary>True when the edited bake settings differ from the frame video's.</summary>
        static bool HasPendingChanges(PendingSettings settings, FrameVideo video)
        {
            if (!settings.isEdited)
                return false;

            SerializedObject applied = new SerializedObject(video);
            SerializedObject edited = new SerializedObject(settings.copy);

            for (int i = 0; i < BakeSettingNames.Length; i++)
            {
                bool isSame = SerializedProperty.DataEquals(edited.FindProperty(BakeSettingNames[i]), applied.FindProperty(BakeSettingNames[i]));
                if (!isSame)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Copies the edited bake settings into the frame video and re-bakes it.
        /// The settings and the bake result change without undo, as an importer's do, so undo never pairs old settings with a new stream.
        /// </summary>
        static void Apply(PendingSettings settings, FrameVideo video)
        {
            SerializedObject applied = new SerializedObject(video);
            CopyBakeSettings(new SerializedObject(settings.copy), applied);

            settings.isEdited = false;
            SessionState.EraseString(settings.sessionKey);

            FrameVideoBaker.Bake(video);
        }

        /// <summary>
        /// Drops the edited bake settings: the edit copy takes the frame video's settings again.
        /// </summary>
        static void Revert(PendingSettings settings, FrameVideo video)
        {
            CopyBakeSettings(new SerializedObject(video), new SerializedObject(settings.copy));

            settings.isEdited = false;
            SessionState.EraseString(settings.sessionKey);
        }

        static void CopyBakeSettings(SerializedObject from, SerializedObject to)
        {
            from.Update();
            to.Update();

            for (int i = 0; i < BakeSettingNames.Length; i++)
            {
                to.CopyFromSerializedProperty(from.FindProperty(BakeSettingNames[i]));
            }

            to.ApplyModifiedPropertiesWithoutUndo();
        }

        /// <summary>
        /// Explains that a frame video made from an image folder by an older version of the package must be encoded to a video,
        /// and offers the encode.
        /// </summary>
        static void DrawImageFolderSource(FrameVideo video)
        {
            string folderPath = AssetDatabase.GUIDToAssetPath(video.sourceGuid);
            EditorGUILayout.HelpBox($"Its source is the image folder {folderPath}, and the bake reads only video files. "
                                    + "Encode the images into a video beside the folder: the frame video then bakes from it, "
                                    + "and you can compare the result with the images before moving them to the trash.", MessageType.Warning);

            if (GUILayout.Button("Encode Images to Video..."))
                FrameVideoEncodeWizard.Open(folderPath, video, null);
        }

        void DrawBakeStatus(FrameVideo video, bool hasChanges)
        {
            FrameVideo settings = pending.copy;

            if (sourceHash == null)
            {
                EditorGUILayout.HelpBox("The source video file is missing.", MessageType.Warning);
                return;
            }

            if (!video.isBaked)
            {
                EditorGUILayout.HelpBox("Not baked.", MessageType.Info);
                return;
            }

            if (FrameVideoStreams.IsMissingHere(video))
            {
                EditorGUILayout.HelpBox("Not baked on this machine: Library/FrameVideos has no stream file of its latest bake yet. Bake to make it.", MessageType.Warning);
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
