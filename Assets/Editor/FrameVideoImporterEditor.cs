using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The inspector of a video file that <see cref="FrameVideoImporter"/> imports: the bake and playback settings with Unity's Revert and Apply,
    /// where Apply imports the video again and re-bakes it, then the read-only bake result, and why the video isn't baked when it isn't.
    /// </summary>
    [CustomEditor(typeof(FrameVideoImporter))]
    class FrameVideoImporterEditor : ScriptedImporterEditor
    {
        static readonly string[] BakeSettingNames =
        {
            nameof(FrameVideoImporter.maxSize), nameof(FrameVideoImporter.frameRate), nameof(FrameVideoImporter.format), nameof(FrameVideoImporter.blackThreshold),
        };

        static readonly string[] PlaybackSettingNames = { nameof(FrameVideoImporter.filterMode), nameof(FrameVideoImporter.wrap) };

        static readonly string[] AdvancedSettingNames = { nameof(FrameVideoImporter.losslessPass) };

        /// <summary>The label of <see cref="FrameVideoImporter.compressionStrength"/>, whose tooltip comes from its field.</summary>
        static readonly GUIContent CompressionStrengthLabel = new GUIContent("Compression Strength");

        /// <summary>The key of the Advanced foldout's open state, which lasts for the editor session.</summary>
        const string AdvancedFoldoutKey = "FrameVideo.ImporterEditor.Advanced";

        static readonly string[] ResultNames =
        {
            nameof(FrameVideo.width), nameof(FrameVideo.height), nameof(FrameVideo.contentWidth), nameof(FrameVideo.contentHeight),
            nameof(FrameVideo.frameCount), nameof(FrameVideo.framesPerSecond), nameof(FrameVideo.textureFormat), nameof(FrameVideo.losslessPassResult),
            nameof(FrameVideo.streamId),
        };

        /// <summary>The imported frame video's serialized fields, for the read-only bake result. Rebuilt when an import replaces the frame video.</summary>
        SerializedObject result;

        public override bool showImportedObject => false;

        public override void OnDisable()
        {
            result?.Dispose();
            result = null;
            base.OnDisable();
        }

        protected override void Apply()
        {
            base.Apply();

            // Apply imports the videos again with the new settings, a bake the user asked for, so it bakes even after a cancel paused baking.
            for (int i = 0; i < targets.Length; i++)
            {
                AssetImporter importer = (AssetImporter)targets[i];
                FrameVideoImports.ForceNextBake(AssetDatabase.AssetPathToGUID(importer.assetPath));
            }
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            EditorGUILayout.LabelField("Bake Settings", EditorStyles.boldLabel);
            DrawProperties(BakeSettingNames);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Playback Settings", EditorStyles.boldLabel);
            DrawProperties(PlaybackSettingNames);

            EditorGUILayout.Space();
            bool isAdvancedOpen = EditorGUILayout.Foldout(SessionState.GetBool(AdvancedFoldoutKey, false), "Advanced", true);
            SessionState.SetBool(AdvancedFoldoutKey, isAdvancedOpen);
            if (isAdvancedOpen)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    DrawProperties(AdvancedSettingNames);
                    DrawCompressionStrength();
                }
            }

            serializedObject.ApplyModifiedProperties();
            ApplyRevertGUI();

            FrameVideo video = assetTarget as FrameVideo;
            if (video == null)
                return;

            EditorGUILayout.Space();
            DrawResult(video);

            EditorGUILayout.Space();
            DrawBakeStatus(video);

            bool canReview = video.isBaked && AssetDatabase.IsValidFolder(AssetDatabase.GUIDToAssetPath(video.encodedFromGuid));
            if (canReview && GUILayout.Button("Review Against Source Images"))
                FrameVideoEncodeReviewWindow.Open(video);
        }

        /// <summary>Draws the compression strength, disabled for a video baked or set to bake as BC7, which ignores it.</summary>
        void DrawCompressionStrength()
        {
            SerializedProperty format = serializedObject.FindProperty(nameof(FrameVideoImporter.format));
            bool isBc7 = false;
            if (!format.hasMultipleDifferentValues)
            {
                FrameVideoFormat chosen = (FrameVideoFormat)format.enumValueIndex;
                FrameVideo video = assetTarget as FrameVideo;
                bool isBakedAsBc7 = video != null && video.isBaked && video.textureFormat == TextureFormat.BC7;
                isBc7 = chosen == FrameVideoFormat.BC7 || chosen == FrameVideoFormat.Auto && isBakedAsBc7;
            }

            using (new EditorGUI.DisabledScope(isBc7))
            {
                SerializedProperty strength = serializedObject.FindProperty(nameof(FrameVideoImporter.compressionStrength));
                CompressionStrengthLabel.tooltip = strength.tooltip;
                EditorGUILayout.PropertyField(strength, CompressionStrengthLabel);
            }
        }

        void DrawProperties(string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty(names[i]));
            }
        }

        void DrawResult(FrameVideo video)
        {
            if (result == null || result.targetObject != video)
            {
                result?.Dispose();
                result = new SerializedObject(video);
            }

            result.Update();
            EditorGUILayout.LabelField("Bake Result", EditorStyles.boldLabel);

            using (new EditorGUI.DisabledScope(true))
            {
                for (int i = 0; i < ResultNames.Length; i++)
                {
                    EditorGUILayout.PropertyField(result.FindProperty(ResultNames[i]));
                }

                if (!string.IsNullOrEmpty(video.encodedFromGuid))
                {
                    string imageFolder = AssetDatabase.GUIDToAssetPath(video.encodedFromGuid);
                    EditorGUILayout.ObjectField("Encoded From", AssetDatabase.LoadMainAssetAtPath(imageFolder), typeof(Object), false);
                    EditorGUILayout.IntField("Encode Quality (CRF)", video.encodeQuality);
                    EditorGUILayout.FloatField("Images' Frame Rate", video.encodeFrameRate);
                }
            }
        }

        void DrawBakeStatus(FrameVideo video)
        {
            if (video.isBaked)
                return;

            string assetPath = AssetDatabase.GetAssetPath(video);

            if (!FrameVideoFfmpeg.TryFind(out string _, out string _, out FrameVideoFfmpeg.Location _))
            {
                EditorGUILayout.HelpBox("Not baked: ffmpeg wasn't found. Install it, or set its path in Preferences > Frame Video. "
                                        + "Once ffmpeg is found, the editor offers to bake every frame video that isn't baked.", MessageType.Warning);

                if (GUILayout.Button("Install ffmpeg..."))
                    EditorApplication.delayCall += () => FrameVideoFfmpeg.FindOrAskToInstall(out string _, out string _);

                return;
            }

            if (FrameVideoImporter.IsOverBakeOnImportLimit(assetPath))
            {
                long fileBytes = new System.IO.FileInfo(FrameVideoSources.PhysicalPath(assetPath)).Length;
                EditorGUILayout.HelpBox($"Not baked: the file is {EditorUtility.FormatBytes(fileBytes)}, over the bake-on-import limit of "
                                        + $"{FrameVideoImports.bakeOnImportLimitMegabytes} MB in Preferences > Frame Video. Click Bake.", MessageType.Info);
            }
            else if (FrameVideoImports.isBakingPaused)
            {
                EditorGUILayout.HelpBox("Not baked: a bake was canceled in this editor session, so imports don't bake until you ask. Click Bake.", MessageType.Warning);
            }
            else
            {
                EditorGUILayout.HelpBox("Not baked: its last import didn't bake it, as when ffmpeg was missing then, or the bake failed and the console said why. "
                                        + "Click Bake.", MessageType.Warning);
            }

            // Bake imports the video with the applied settings, so it waits until the edits are applied or reverted.
            using (new EditorGUI.DisabledScope(HasModified()))
            {
                if (GUILayout.Button("Bake"))
                    EditorApplication.delayCall += () => FrameVideoImports.ImportAndBake(assetPath, offersFfmpegInstall: true);
            }
        }
    }
}
