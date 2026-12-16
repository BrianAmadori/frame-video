using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The inspector of a video file that <see cref="FrameVideoImporter"/> imports: the bake and playback settings with Unity's Revert and Apply,
    /// where Apply imports the video again and re-bakes it, then the read-only bake result, and why the video isn't baked when it isn't.
    /// Load Type sits with the playback settings but lives in <see cref="FrameVideoSettings"/>: it saves at once, with no Apply, and never re-bakes.
    /// </summary>
    [CustomEditor(typeof(FrameVideoImporter))]
    class FrameVideoImporterEditor : ScriptedImporterEditor
    {
        static readonly string[] BakeSettingNames =
        {
            nameof(FrameVideoImporter.maxSize), nameof(FrameVideoImporter.frameRate), nameof(FrameVideoImporter.format), nameof(FrameVideoImporter.blackThreshold),
        };

        /// <summary>The label of <see cref="FrameVideoImporter.frameRate"/>, which names the source's own rate beside it.</summary>
        static readonly GUIContent FrameRateLabel = new GUIContent();

        static readonly string[] PlaybackSettingNames = { nameof(FrameVideoImporter.filterMode), nameof(FrameVideoImporter.wrap) };

        static readonly GUIContent LoadTypeLabel = new GUIContent("Load Type", FrameVideoSettings.LoadTypeTooltip);

        static readonly string[] AdvancedSettingNames = { nameof(FrameVideoImporter.losslessPass) };

        /// <summary>The label of <see cref="FrameVideoImporter.compressionStrength"/>, whose tooltip comes from its field.</summary>
        static readonly GUIContent CompressionStrengthLabel = new GUIContent("Compression Strength");

        /// <summary>The key of the Advanced foldout's open state, which lasts for the editor session.</summary>
        const string AdvancedFoldoutKey = "FrameVideo.ImporterEditor.Advanced";

        static readonly string[] ResultNames =
        {
            nameof(FrameVideo.width), nameof(FrameVideo.height), nameof(FrameVideo.contentWidth), nameof(FrameVideo.contentHeight),
            nameof(FrameVideo.frameCount), nameof(FrameVideo.framesPerSecond), nameof(FrameVideo.textureFormat), nameof(FrameVideo.losslessPassResult),
            nameof(FrameVideo.motionResult),
        };

        /// <summary>The bake results drawn after the size on disk.</summary>
        static readonly string[] LastResultNames = { nameof(FrameVideo.streamId) };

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
            // Apply is the user asking for a bake, so the videos bake on every import from now on, even over the bake-on-import limit.
            serializedObject.FindProperty(nameof(FrameVideoImporter.bakeApproved)).boolValue = true;
            serializedObject.ApplyModifiedPropertiesWithoutUndo();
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
            DrawBakeSettings();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Motion", EditorStyles.boldLabel);
            DrawMotionSettings();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Playback Settings", EditorStyles.boldLabel);
            DrawProperties(PlaybackSettingNames);
            DrawLoadType();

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

        /// <summary>The settings below Interpolate Motion, drawn only while it is on.</summary>
        static readonly string[] MotionSettingNames =
        {
            nameof(FrameVideoImporter.motionBias), nameof(FrameVideoImporter.motionSearchRange), nameof(FrameVideoImporter.motionBlockSize),
        };

        /// <summary>The label of <see cref="FrameVideoImporter.storedFrameInterval"/>, which names the rate the file stores beside it.</summary>
        static readonly GUIContent StoredFrameIntervalLabel = new GUIContent();

        /// <summary>Draws Interpolate Motion, and while it is on, the motion settings and the stored-frame interval with the rate it stores.</summary>
        void DrawMotionSettings()
        {
            SerializedProperty interpolate = serializedObject.FindProperty(nameof(FrameVideoImporter.interpolateMotion));
            EditorGUILayout.PropertyField(interpolate);
            if (!interpolate.boolValue && !interpolate.hasMultipleDifferentValues)
                return;

            using (new EditorGUI.IndentLevelScope())
            {
                DrawProperties(MotionSettingNames);

                SerializedProperty interval = serializedObject.FindProperty(nameof(FrameVideoImporter.storedFrameInterval));
                StoredFrameIntervalLabel.text = StoredFrameIntervalText(targets.Length == 1 ? assetTarget as FrameVideo : null, serializedObject, interval.intValue);
                StoredFrameIntervalLabel.tooltip = interval.tooltip;
                EditorGUILayout.PropertyField(interval, StoredFrameIntervalLabel);
            }
        }

        /// <summary>
        /// Returns the label of Stored-Frame Interval: "Stored-Frame Interval (stores 15 fps)" when the decode rate is known, from Frame Rate or the source's own rate,
        /// or "Stored-Frame Interval" when it isn't.
        /// </summary>
        internal static string StoredFrameIntervalText(FrameVideo video, SerializedObject settings, int interval)
        {
            SerializedProperty frameRate = settings.FindProperty(nameof(FrameVideoImporter.frameRate));
            float decodeRate = frameRate.hasMultipleDifferentValues ? 0 : frameRate.floatValue;
            if (decodeRate <= 0 && video != null)
                decodeRate = !string.IsNullOrEmpty(video.encodedFromGuid) && video.encodeFrameRate > 0 ? video.encodeFrameRate : video.sourceFramesPerSecond;

            if (decodeRate <= 0 || interval <= 0)
                return "Stored-Frame Interval";

            return $"Stored-Frame Interval (stores {(decodeRate / interval).ToString("0.##", CultureInfo.InvariantCulture)} fps)";
        }

        /// <summary>Draws the compression strength, disabled for a video baked or set to bake in a format the RDO pass doesn't rewrite, which ignores it.</summary>
        void DrawCompressionStrength()
        {
            SerializedProperty format = serializedObject.FindProperty(nameof(FrameVideoImporter.format));
            bool isIgnored = false;
            if (!format.hasMultipleDifferentValues)
            {
                // An Auto video's format depends on its source, so it is known once the video is baked.
                FrameVideoFormat chosen = (FrameVideoFormat)format.enumValueIndex;
                if (chosen != FrameVideoFormat.Auto)
                    isIgnored = !SupportsRdo(FrameVideoFormatChoice.Pick(chosen, false));
                else if (FrameVideoFormatChoice.TryBaked(assetTarget as FrameVideo, out FrameVideoBlockFormat baked))
                    isIgnored = !SupportsRdo(baked);
            }

            using (new EditorGUI.DisabledScope(isIgnored))
            {
                SerializedProperty strength = serializedObject.FindProperty(nameof(FrameVideoImporter.compressionStrength));
                CompressionStrengthLabel.tooltip = strength.tooltip;
                EditorGUILayout.PropertyField(strength, CompressionStrengthLabel);
            }
        }

        /// <summary>True when a bake in <paramref name="format"/> runs an RDO pass, so the format reads the compression strength.</summary>
        internal static bool SupportsRdo(FrameVideoBlockFormat format)
        {
            return format.supportsBc1Rdo || format.supportsBc7Rdo;
        }

        /// <summary>Draws the bake settings, with the source's own frame rate in the label of Frame Rate.</summary>
        void DrawBakeSettings()
        {
            for (int i = 0; i < BakeSettingNames.Length; i++)
            {
                SerializedProperty property = serializedObject.FindProperty(BakeSettingNames[i]);
                if (BakeSettingNames[i] != nameof(FrameVideoImporter.frameRate))
                {
                    EditorGUILayout.PropertyField(property);
                    continue;
                }

                FrameRateLabel.text = FrameRateText(targets.Length == 1 ? assetTarget as FrameVideo : null);
                FrameRateLabel.tooltip = property.tooltip;
                EditorGUILayout.PropertyField(property, FrameRateLabel);
            }
        }

        /// <summary>
        /// Returns the label of Frame Rate: "Frame Rate (source 29.97)" with the source's own rate, which is the images' rate for a video encoded from images,
        /// or "Frame Rate" when the rate isn't known, as for several videos at once or one imported before the rate was recorded.
        /// </summary>
        internal static string FrameRateText(FrameVideo video)
        {
            if (video == null)
                return "Frame Rate";

            float sourceRate = video.sourceFramesPerSecond;
            if (!string.IsNullOrEmpty(video.encodedFromGuid) && video.encodeFrameRate > 0)
                sourceRate = video.encodeFrameRate;

            if (sourceRate <= 0)
                return "Frame Rate";

            return $"Frame Rate (source {sourceRate.ToString("0.###", CultureInfo.InvariantCulture)})";
        }

        /// <summary>
        /// Returns the stream file's size on disk, such as "1.2 MB", or "Not baked". A video baked before the size was recorded shows its stream file's size.
        /// </summary>
        internal static string SizeOnDiskText(FrameVideo video)
        {
            if (!video.isBaked)
                return "Not baked";

            long bytes = video.streamBytes;
            if (bytes <= 0)
            {
                string streamPath = video.streamPath;
                if (streamPath == null || !File.Exists(streamPath))
                    return "Not baked";

                bytes = new FileInfo(streamPath).Length;
            }

            return EditorUtility.FormatBytes(bytes);
        }

        /// <summary>
        /// Draws the videos' Load Type from <see cref="FrameVideoSettings"/>, outside the importer's settings, so a change saves the settings asset
        /// at once and leaves the importer as it is: no Apply, no import and no bake.
        /// </summary>
        void DrawLoadType()
        {
            FrameVideoSettings settings = FrameVideoSettings.Current;
            string[] guids = new string[targets.Length];
            for (int i = 0; i < targets.Length; i++)
                guids[i] = AssetDatabase.AssetPathToGUID(((AssetImporter)targets[i]).assetPath);

            FrameVideoLoadType shown = settings.LoadTypeOf(guids[0]);
            bool isMixed = false;
            for (int i = 1; i < guids.Length; i++)
                isMixed |= settings.LoadTypeOf(guids[i]) != shown;

            EditorGUI.showMixedValue = isMixed;
            EditorGUI.BeginChangeCheck();
            FrameVideoLoadType chosen = (FrameVideoLoadType)EditorGUILayout.EnumPopup(LoadTypeLabel, shown);
            EditorGUI.showMixedValue = false;

            if (EditorGUI.EndChangeCheck())
                FrameVideoSettingsProvider.SetLoadType(FrameVideoSettingsProvider.CurrentAsset(), guids, chosen);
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

                EditorGUILayout.LabelField(new GUIContent("Size on Disk", result.FindProperty(nameof(FrameVideo.streamBytes)).tooltip), new GUIContent(SizeOnDiskText(video)));

                for (int i = 0; i < LastResultNames.Length; i++)
                {
                    EditorGUILayout.PropertyField(result.FindProperty(LastResultNames[i]));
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

            if (FrameVideoImporter.IsHeldByBakeOnImportLimit(assetPath))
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
