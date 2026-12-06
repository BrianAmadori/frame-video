using System;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Asks for the frame rate and quality to encode an image folder at, then encodes it into a video beside the folder,
    /// bakes a frame video from it, and opens <see cref="FrameVideoEncodeReviewWindow"/> to compare the result with the images.
    /// </summary>
    class FrameVideoEncodeWizard : ScriptableWizard
    {
        [Tooltip("The frames per second the images play at.")]
        [Min(0.001f)]
        public float frameRate = 30;

        [Tooltip("The H.264 CRF: lower is better quality and a larger file. 12 looks the same as the images for most effects.")]
        [Range(0, FfmpegArguments.MaxQuality)]
        public int quality = FrameVideoImageEncoder.DefaultQuality;

        string folderPath;
        FrameVideo video;
        Action<FrameVideo> onReady;

        /// <summary>
        /// Opens the wizard for the image folder at <paramref name="folderPath"/>.
        /// </summary>
        /// <param name="folderPath">The image folder's asset path.</param>
        /// <param name="existing">A frame video that bakes from this folder today, which moves onto the encoded video, or null to make one.</param>
        /// <param name="onReady">Called with the frame video once the encode is done and the bake has run. Not called when the user cancels.</param>
        public static void Open(string folderPath, FrameVideo existing, Action<FrameVideo> onReady)
        {
            FrameVideoEncodeWizard wizard = DisplayWizard<FrameVideoEncodeWizard>("Encode Images to Video", "Encode and Bake", "Cancel");
            wizard.folderPath = folderPath;
            wizard.video = existing;
            wizard.onReady = onReady;
            wizard.quality = FrameVideoImageEncoder.preferredQuality;

            // An earlier encode's rate is the images' rate. A frame video that bakes from the folder itself plays the images at its bake rate.
            bool hasEncodeRate = existing != null && existing.encodeFrameRate > 0;
            bool hasFrameRate = existing != null && existing.frameRate > 0;
            if (hasEncodeRate)
                wizard.frameRate = existing.encodeFrameRate;
            else if (hasFrameRate)
                wizard.frameRate = existing.frameRate;

            int imageCount = FrameVideoSources.ListImages(folderPath).Count;
            wizard.helpString = $"Frame videos bake from video files. This encodes the {imageCount} images of {folderPath} into one video beside the folder, "
                                + "then bakes it. The images stay until you move them to the trash after comparing.";
        }

        void OnWizardCreate()
        {
            // The encode and the bake show progress bars, which can't run inside the wizard's GUI pass.
            string encodedFolder = folderPath;
            float encodedRate = frameRate;
            int encodedQuality = quality;
            FrameVideo target = video;
            Action<FrameVideo> ready = onReady;

            EditorApplication.delayCall += () =>
            {
                FrameVideo result = FrameVideoImageEncoder.EncodeAndBake(encodedFolder, encodedRate, encodedQuality, target);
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
    }
}
