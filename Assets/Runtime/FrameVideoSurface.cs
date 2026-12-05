using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Playables;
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
    /// While a <see cref="FrameVideoTrack"/> drives the surface, the surface neither plays nor shows its own video.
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

        [Tooltip("How fast Play On Enable plays: 1 is normal speed, 2 twice as fast. A negative speed plays backward from the video's end, holding or looping at frame 0 by the video's Wrap.")]
        public float speed = 1;

        [Tooltip("The playback time in seconds the surface shows in edit mode, and in play mode while Play On Enable is off. Animatable.")]
        public float time;

        FrameVideoReader reader;
        Texture2D texture;
        FrameVideo shownVideo;
        string shownBakeHash;
        int shownFrame = -1;
        Rect shownContentUv;
        /// <summary>The video time Play On Enable shows. It starts at 0, or at the video's end for a negative speed.</summary>
        float playTime;

        /// <summary>The <see cref="video"/> the surface last showed by itself.</summary>
        FrameVideo appliedVideo;

        /// <summary>The <see cref="time"/> the surface last showed by itself.</summary>
        float appliedTime;

        /// <summary>True while a frame from a <see cref="Show"/> call stands, until <see cref="video"/> or <see cref="time"/> change.</summary>
        bool isShowingExternalFrame;

        /// <summary>The playable graphs of the Timeline tracks that drive the surface. A destroyed graph drops out on the next check.</summary>
        readonly List<PlayableGraph> drivingGraphs = new List<PlayableGraph>(1);

        /// <summary>True while a live Timeline graph drives the surface. Then only its <see cref="Show"/> calls show frames.</summary>
        bool isDriven
        {
            get
            {
                for (int i = drivingGraphs.Count - 1; i >= 0; i--)
                {
                    if (!drivingGraphs[i].IsValid())
                        drivingGraphs.RemoveAt(i);
                }

                return drivingGraphs.Count > 0;
            }
        }

        bool isSelfPlaying => Application.isPlaying && playOnEnable;

        bool isExternalFrameStanding => isShowingExternalFrame && video == appliedVideo && time == appliedTime;

        /// <summary>The video whose frame the surface shows, or null when it shows nothing.</summary>
        internal FrameVideo showingVideo => shownVideo;

        /// <summary>The index of the frame the surface shows, or -1 when it shows nothing.</summary>
        internal int showingFrame => shownFrame;

        /// <summary>
        /// The number of frames the surface had to wait for since it was enabled, because the read-ahead hadn't read them yet.
        /// The first frame and a jump always count. Playing steadily forward or backward shouldn't add to it.
        /// </summary>
        public int framesReadLate => reader != null ? reader.missCount : 0;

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

        /// <summary>
        /// Notes that a Timeline track in <paramref name="graph"/> drives the surface. Until that graph is destroyed,
        /// as when its director stops, the surface stops playing by itself and stops showing its own <see cref="video"/> and <see cref="time"/>,
        /// so a gap between clips keeps the last frame a clip showed. After that, the last frame stays until the surface's own fields change.
        /// </summary>
        internal void AddDriver(PlayableGraph graph)
        {
            if (!drivingGraphs.Contains(graph))
                drivingGraphs.Add(graph);
        }

        void OnEnable()
        {
            bool startsAtEnd = speed < 0 && video != null && video.isBaked;
            playTime = startsAtEnd ? video.length : 0;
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
            bool isPlayingThisFrame = isSelfPlaying && !isDriven && !isExternalFrameStanding;
            if (!isPlayingThisFrame)
                return;

            // Time advances before the frame shows, as an Animator's does. OnEnable already showed the start.
            playTime += Time.deltaTime * speed;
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
        /// unless a track drives the surface or a frame from a <see cref="Show"/> call still stands.
        /// </summary>
        void ShowFields(float shownTime)
        {
            if (isDriven || isExternalFrameStanding)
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
