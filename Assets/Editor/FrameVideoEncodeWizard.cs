using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>Asks for an image folder's encode settings, then encodes the folder into a video beside it and bakes it.</summary>
    /// <remarks>
    /// The settings are the frame rate, the quality and, for EXR images, the exposure.
    /// Once the video is baked, it opens <see cref="FrameVideoEncodeReviewWindow"/> to compare the frame video with the images.
    /// </remarks>
    class FrameVideoEncodeWizard : ScriptableWizard
    {
        [Tooltip("The frames per second the images play at.")]
        [Min(0.001f)]
        public float frameRate = 30;

        [Tooltip("The H.264 CRF: lower is better quality and a larger file. 12 looks the same as the images for most effects.")]
        [Range(0, FfmpegArguments.MaxQuality)]
        public int quality = FrameVideoImageEncoder.DefaultQuality;

        [Tooltip("Stops of light added before the EXR images become 8-bit color: +1 doubles the light, -1 halves it. "
                 + "Lower it until the brightest part keeps its detail. Light still above 1 clips to white.")]
        [Range(-FrameVideoImageEncoder.MaxExposure, FrameVideoImageEncoder.MaxExposure)]
        public float exposure;

        /// <summary>True when the folder holds EXR images, the only ones that the exposure applies to.</summary>
        bool isLinear;

        SerializedObject fields;
        string folderPath;
        Action<FrameVideo> onReady;

        /// <summary>Opens the wizard for the image folder at <paramref name="folderPath"/>.</summary>
        /// <param name="folderPath">The image folder's asset path.</param>
        /// <param name="onReady">Called with the frame video, baked or not, once the encode is done. Not called when the encode fails or the user cancels.</param>
        public static void Open(string folderPath, Action<FrameVideo> onReady)
        {
            FrameVideoEncodeWizard wizard = DisplayWizard<FrameVideoEncodeWizard>("Encode Images to Video", "Encode and Bake", "Cancel");
            wizard.folderPath = folderPath;
            wizard.onReady = onReady;
            wizard.quality = FrameVideoImageEncoder.preferredQuality;

            List<string> images = FrameVideoSources.ListImages(folderPath);
            wizard.isLinear = FrameVideoSources.ImageColorOf(images) == ImageColor.Linear;
            wizard.helpString = $"Frame videos bake from video files. This encodes the {images.Count} images of {folderPath} into one video beside the folder, "
                                + "then bakes it. The images stay until you move them to the trash after comparing.";

            if (wizard.isLinear)
                wizard.helpString += "\n\nEXR images hold light that can go past white. Exposure sets how much of it reaches 8-bit color, "
                                     + "and the review afterwards shows what clips.";
        }

        protected override bool DrawWizardGUI()
        {
            if (fields == null)
                fields = new SerializedObject(this);

            fields.Update();
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(fields.FindProperty(nameof(frameRate)));
            EditorGUILayout.PropertyField(fields.FindProperty(nameof(quality)));

            if (isLinear)
                EditorGUILayout.PropertyField(fields.FindProperty(nameof(exposure)));

            bool hasChanged = EditorGUI.EndChangeCheck();
            fields.ApplyModifiedProperties();
            return hasChanged;
        }

        void OnWizardCreate()
        {
            // Encode later, because progress bars can't run inside the wizard's GUI pass.
            string encodedFolder = folderPath;
            float encodedRate = frameRate;
            int encodedQuality = quality;
            float encodedExposure = isLinear ? exposure : 0;
            Action<FrameVideo> ready = onReady;

            EditorApplication.delayCall += () =>
            {
                FrameVideo result = FrameVideoImageEncoder.EncodeAndBake(encodedFolder, encodedRate, encodedQuality, encodedExposure, null);
                if (result == null)
                    return;

                if (result.isBaked)
                    FrameVideoEncodeReviewWindow.Open(result);

                ready?.Invoke(result);
            };
        }

        void OnWizardOtherButton()
        {
            Close();
        }

        void OnDestroy()
        {
            fields?.Dispose();
        }
    }
}
