using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.UI;
#endif

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shows a <see cref="FrameVideo"/> on its GameObject's <see cref="FrameVideoImage"/>.
    /// Asking it to show a time shows the frame at that time at once, in edit mode too.
    /// While the time moves forward, it reads the next frames from disk ahead of need.
    /// </summary>
    /// <remarks>
    /// With <see cref="playOnEnable"/> on, the surface plays its video from the start each time it is enabled in play mode.
    /// With it off, an Animator or the Animation window keys <see cref="time"/>, and code or a track calls <see cref="Show"/>.
    /// </remarks>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("Frame Video/Frame Video Surface")]
    public class FrameVideoSurface : MonoBehaviour
    {
        [Tooltip("The frame video this surface shows.")]
        public FrameVideo video;

        [Tooltip("In play mode, play the video from its start each time the object is enabled. Turn it off to key Time instead.")]
        public bool playOnEnable = true;

        [Tooltip("The playback time in seconds the surface shows in edit mode, and in play mode while Play On Enable is off. Animatable.")]
        public float time;

        FrameVideoReader reader;
        Texture2D texture;
        FrameVideo shownVideo;
        string shownBakeHash;
        int shownFrame = -1;
        float playTime;

        bool isSelfPlaying => Application.isPlaying && playOnEnable;

        float currentTime
        {
            get
            {
                if (isSelfPlaying)
                    return playTime;

                return time;
            }
        }

        /// <summary>
        /// Shows the frame of <paramref name="video"/> at <paramref name="time"/> seconds, at once.
        /// It writes no serialized field, so driving a surface during a Timeline preview leaves nothing to restore.
        /// A null or unbaked video shows nothing.
        /// </summary>
        public void Show(FrameVideo video, float time)
        {
            bool isPlayable = video != null && video.isBaked;
            if (!isPlayable)
            {
                ShowNothing();
                return;
            }

            int frame = video.FrameAt(time);
            bool isShown = video == shownVideo && frame == shownFrame && video.bakeHash == shownBakeHash;
            if (isShown)
                return;

            if (reader == null)
                reader = new FrameVideoReader();

            byte[] pixels = reader.Take(video, frame);
            if (pixels == null)
            {
                ShowNothing();
                return;
            }

            FrameVideoStreamHeader header = reader.header;
            PrepareTexture(header, video);
            texture.LoadRawTextureData(pixels);
            texture.Apply(false);

            if (TryGetComponent(out FrameVideoImage image))
            {
                Rect contentUv = new Rect(0, 0, FrameVideoPadding.ContentUvSize(header.contentWidth, header.width), FrameVideoPadding.ContentUvSize(header.contentHeight, header.height));
                image.SetTexture(texture, contentUv);
            }

            shownVideo = video;
            shownFrame = frame;
            shownBakeHash = video.bakeHash;
        }

        void OnEnable()
        {
            playTime = 0;
            Show(video, currentTime);
        }

        void OnDisable()
        {
            Release();
        }

        void OnDestroy()
        {
            Release();
        }

        void Update()
        {
            if (!isSelfPlaying)
                return;

            Show(video, playTime);
            playTime += Time.deltaTime;
        }

        void LateUpdate()
        {
            // Shows a time that code wrote, after any Animator has written its keys this frame.
            if (!isSelfPlaying)
                Show(video, time);
        }

        void OnDidApplyAnimationProperties()
        {
            // Unity sends this message after an Animator or the Animation window writes the surface's animated fields.
            Show(video, currentTime);
        }

#if UNITY_EDITOR
        void OnValidate()
        {
            // OnValidate also runs during import and deserialization, where reading files and creating textures is unsafe.
            EditorApplication.delayCall -= ShowAfterValidate;
            EditorApplication.delayCall += ShowAfterValidate;
        }

        void ShowAfterValidate()
        {
            bool isShowing = this != null && isActiveAndEnabled;
            if (isShowing)
                Show(video, currentTime);
        }

        void Reset()
        {
            bool needsImage = GetComponentInParent<Canvas>() != null && !TryGetComponent(out Graphic _);
            if (needsImage)
                Undo.AddComponent<FrameVideoImage>(gameObject);
        }
#endif

        void PrepareTexture(FrameVideoStreamHeader header, FrameVideo video)
        {
            TextureFormat format = (TextureFormat)header.textureFormat;
            bool fits = texture != null && texture.width == header.width && texture.height == header.height && texture.format == format;

            if (!fits)
            {
                DestroyTexture();
                texture = new Texture2D(header.width, header.height, format, false, false);
                texture.name = video.name;
                texture.hideFlags = HideFlags.HideAndDontSave;
                texture.wrapMode = TextureWrapMode.Clamp;
            }

            texture.filterMode = video.filterMode;
        }

        void ShowNothing()
        {
            if (TryGetComponent(out FrameVideoImage image))
                image.SetTexture(null, default);

            shownVideo = null;
            shownBakeHash = null;
            shownFrame = -1;
        }

        void Release()
        {
            ShowNothing();
            DestroyTexture();

            if (reader != null)
            {
                reader.Dispose();
                reader = null;
            }
        }

        void DestroyTexture()
        {
            if (texture == null)
                return;

            if (Application.isPlaying)
                Destroy(texture);
            else
                DestroyImmediate(texture);

            texture = null;
        }
    }
}
