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
        Rect shownContentUv;
        float playTime;

        /// <summary>The <see cref="video"/> the surface last showed by itself.</summary>
        FrameVideo appliedVideo;

        /// <summary>The <see cref="time"/> the surface last showed by itself.</summary>
        float appliedTime;

        /// <summary>True while a frame from a <see cref="Show"/> call stands, until <see cref="video"/> or <see cref="time"/> change.</summary>
        bool isShowingExternalFrame;

        bool isSelfPlaying => Application.isPlaying && playOnEnable;

        bool isExternalFrameStanding => isShowingExternalFrame && video == appliedVideo && time == appliedTime;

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
        /// The frame stands until the next call, or until the surface's own <see cref="video"/> or <see cref="time"/> change.
        /// While it stands, the surface stops playing by itself.
        /// A null or unbaked video shows nothing. A disabled surface ignores the call.
        /// </summary>
        public void Show(FrameVideo video, float time)
        {
            ShowFrame(video, time);
            isShowingExternalFrame = true;
        }

        void OnEnable()
        {
            playTime = 0;
            isShowingExternalFrame = false;
            ShowFields(currentTime);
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
            bool isPlayingThisFrame = isSelfPlaying && !isExternalFrameStanding;
            if (!isPlayingThisFrame)
                return;

            // Time advances before the frame shows, as an Animator's does. OnEnable already showed time 0.
            playTime += Time.deltaTime;
            ShowFields(playTime);
        }

        void LateUpdate()
        {
            // Shows a time that code wrote, after any Animator has written its keys this frame.
            if (!isSelfPlaying)
                ShowFields(time);
        }

        void OnDidApplyAnimationProperties()
        {
            // Unity sends this message after an Animator or the Animation window writes the surface's animated fields.
            ShowFields(currentTime);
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
            if (this != null)
                ShowFields(currentTime);
        }

        void Reset()
        {
            bool needsImage = GetComponentInParent<Canvas>() != null && !TryGetComponent(out Graphic _);
            if (needsImage)
                Undo.AddComponent<FrameVideoImage>(gameObject);
        }
#endif

        /// <summary>
        /// Shows the serialized <see cref="video"/> at <paramref name="shownTime"/>,
        /// unless a frame from a <see cref="Show"/> call still stands.
        /// </summary>
        void ShowFields(float shownTime)
        {
            if (isExternalFrameStanding)
                return;

            isShowingExternalFrame = false;
            appliedVideo = video;
            appliedTime = time;
            ShowFrame(video, shownTime);
        }

        void ShowFrame(FrameVideo frameVideo, float shownTime)
        {
            if (!CanShow())
                return;

            bool isPlayable = frameVideo != null && frameVideo.isBaked;
            if (!isPlayable)
            {
                ShowNothing();
                return;
            }

            int frame = frameVideo.FrameAt(shownTime);
            bool isShown = frameVideo == shownVideo && frame == shownFrame && frameVideo.bakeHash == shownBakeHash;

            if (!isShown)
            {
                if (reader == null)
                    reader = new FrameVideoReader();

                byte[] pixels = reader.Take(frameVideo, frame);
                if (pixels == null)
                {
                    ShowNothing();
                    return;
                }

                FrameVideoStreamHeader header = reader.header;
                PrepareTexture(header, frameVideo);
                texture.LoadRawTextureData(pixels);
                texture.Apply(false);

                shownVideo = frameVideo;
                shownFrame = frame;
                shownBakeHash = frameVideo.bakeHash;
                shownContentUv = new Rect(0, 0, FrameVideoPadding.ContentUvSize(header.contentWidth, header.width), FrameVideoPadding.ContentUvSize(header.contentHeight, header.height));
            }

            // Pushed on every call, so a filter mode change or an image added after the frame showed takes effect.
            texture.filterMode = frameVideo.filterMode;

            if (TryGetComponent(out FrameVideoImage image))
                image.SetTexture(texture, shownContentUv);
        }

        /// <summary>
        /// True when the surface may read files and create its texture: it is active and enabled, and it isn't part of an asset.
        /// </summary>
        bool CanShow()
        {
            // A surface that never becomes active gets no OnDisable, so anything it allocated would leak.
            if (!isActiveAndEnabled)
                return false;

#if UNITY_EDITOR
            if (EditorUtility.IsPersistent(this))
                return false;
#endif

            return true;
        }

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
