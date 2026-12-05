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
    /// Shows a <see cref="FrameVideo"/> on its GameObject's <see cref="FrameVideoImage"/>, or on its renderer through a material property block.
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

        [Tooltip("How fast Play On Enable plays: 1 is normal speed, 2 twice as fast. A negative speed plays backward from the video's last frame, holding or looping at frame 0 by the video's Wrap.")]
        public float speed = 1;

        [Tooltip("The playback time in seconds the surface shows in edit mode, and in play mode while Play On Enable is off. Animatable.")]
        public float time;

        [Tooltip("On a renderer, the material's texture property that shows the frames. The surface sets it through a material property block, so no material asset changes. _BaseMap suits URP shaders, _MainTex built-in ones.")]
        public string textureProperty = "_BaseMap";

        [Tooltip("On a renderer with several materials, the index of the one that shows the frames. The others keep their own textures.")]
        [Min(0)]
        public int materialIndex;

        FrameVideoReader reader;
        Texture2D texture;
        FrameVideo shownVideo;
        string shownBakeHash;
        int shownFrame = -1;
        Rect shownContentUv;

        /// <summary>Play On Enable's playback time in seconds since its start, signed: speed times the time played.</summary>
        float playTime;

        /// <summary>
        /// True when Play On Enable started with a negative speed: it then shows the video mirrored by frame, as a reversed clip does,
        /// so the last frame lasts one full frame and a Loop video never starts on frame 0.
        /// </summary>
        bool playsBackward;

        /// <summary>True once Play On Enable has its start for the video it plays, which waits until the surface has a baked video.</summary>
        bool hasPlayStart;

        static readonly List<Material> SharedMaterials = new List<Material>();

        MaterialPropertyBlock propertyBlock;

        /// <summary>The renderer the surface last set a frame on, so showing nothing can take the override off again.</summary>
        Renderer shownRenderer;

        string propertyIdsName;
        int textureId;
        int scaleOffsetId;
        int shownMaterialIndex;
        string shownTextureName;
        int shownTextureId;
        int shownScaleOffsetId;

        /// <summary>
        /// What the renderer's material slot held before the surface's first write: whether it had a property block at all,
        /// and that block's texture and scale and offset, so showing nothing can put them back.
        /// </summary>
        bool slotHadBlock;
        bool slotHadTexture;
        Texture slotTexture;
        bool slotHadScaleOffset;
        Vector4 slotScaleOffset;

        /// <summary>The <see cref="video"/> the surface last showed by itself.</summary>
        FrameVideo appliedVideo;

        /// <summary>The <see cref="time"/> the surface last showed by itself.</summary>
        float appliedTime;

        /// <summary>True while a frame from a <see cref="Show"/> call stands, until <see cref="video"/> or <see cref="time"/> change.</summary>
        bool isShowingExternalFrame;

        /// <summary>
        /// The playable graphs of the Timeline tracks that drive the surface, once per track: two tracks of one timeline bound to the
        /// surface add the same graph twice. A destroyed graph drops out on the next check.
        /// </summary>
        readonly List<PlayableGraph> drivingGraphs = new List<PlayableGraph>(1);

        /// <summary>True between a track's first drive and the moment no track drives the surface any more.</summary>
        bool wasDriven;

        /// <summary>
        /// True while a live Timeline graph drives the surface. Then only its <see cref="Show"/> calls show frames.
        /// When the last one lets go or is destroyed, the track's frame stops standing, so the surface's own video takes over again.
        /// </summary>
        bool isDriven
        {
            get
            {
                for (int i = drivingGraphs.Count - 1; i >= 0; i--)
                {
                    if (!drivingGraphs[i].IsValid())
                        drivingGraphs.RemoveAt(i);
                }

                bool isDrivenNow = drivingGraphs.Count > 0;

                if (wasDriven && !isDrivenNow)
                {
                    wasDriven = false;
                    isShowingExternalFrame = false;
                }

                return isDrivenNow;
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
                    return selfPlayTime;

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
        /// Notes that a Timeline track in <paramref name="graph"/> drives the surface. Until the track lets go with
        /// <see cref="RemoveDriver"/>, or the graph is destroyed, the surface stops playing by itself and stops showing its own
        /// <see cref="video"/> and <see cref="time"/>, so a gap between clips keeps the last frame a clip showed.
        /// A frame of the surface's own video that shows when the track takes over is cleared, so it can't stay frozen
        /// before the track's first clip. In play mode the director evaluates before rendering, so it never flashes.
        /// </summary>
        internal void AddDriver(PlayableGraph graph)
        {
            drivingGraphs.Add(graph);
            wasDriven = true;

            if (!isShowingExternalFrame)
                ShowNothing();
        }

        /// <summary>
        /// Notes that one Timeline track in <paramref name="graph"/> no longer drives the surface, as when it is bound elsewhere.
        /// Another track in the same graph that still drives the surface keeps it driven.
        /// Once no track drives it, after this or once the driving graphs are destroyed, the surface plays or shows
        /// its own <see cref="video"/> and <see cref="time"/> again on its next update.
        /// </summary>
        internal void RemoveDriver(PlayableGraph graph)
        {
            drivingGraphs.Remove(graph);
        }

        void OnEnable()
        {
            hasPlayStart = false;
            playTime = 0;
            StartPlaying();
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

            PlayFor(Time.deltaTime);
        }

        /// <summary>
        /// Plays the surface's own video on by <paramref name="deltaTime"/> seconds at <see cref="speed"/>, and shows the frame.
        /// The first frame played shows the start. Later ones advance the time first, as an Animator does.
        /// </summary>
        internal void PlayFor(float deltaTime)
        {
            if (!StartPlaying())
                playTime += deltaTime * speed;

            ShowFields(selfPlayTime);
        }

        /// <summary>
        /// Starts Play On Enable once the surface has a baked video, at playback time 0, and fixes its direction from the speed's sign.
        /// Returns true when it started now.
        /// </summary>
        bool StartPlaying()
        {
            bool canStart = !hasPlayStart && video != null && video.isBaked;
            if (!canStart)
                return false;

            playTime = 0;
            playsBackward = speed < 0;
            hasPlayStart = true;
            return true;
        }

        /// <summary>
        /// The video time Play On Enable shows. Forward, the playback time itself. Backward, the frame mirrored from it,
        /// as <see cref="FrameVideoTiming.Reverse"/> maps a reversed clip: the last frame from 0 until one frame length in, then the one before.
        /// </summary>
        float selfPlayTime
        {
            get
            {
                bool isMirrored = playsBackward && video != null && video.isBaked;
                if (!isMirrored)
                    return playTime;

                return (float)FrameVideoTiming.Reverse(-playTime, video.framesPerSecond, video.frameCount);
            }
        }

        void LateUpdate()
        {
            // Shows a time that code wrote, after any Animator has written its keys this frame.
            if (!isSelfPlaying)
                ShowFields(time);
            else if (isDriven || isExternalFrameStanding)
                ShowHeldFrameOnNewTarget();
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
            bool needsImage = GetComponentInParent<Canvas>() != null && !TryGetComponent(out Graphic _) && !TryGetComponent(out Renderer _);
            if (needsImage)
                Undo.AddComponent<FrameVideoImage>(gameObject);

            // A built-in shader names its main texture _MainTex, not URP's _BaseMap.
            bool isBuiltInShader = TryGetComponent(out Renderer target) && target.sharedMaterial != null
                && !target.sharedMaterial.HasProperty(textureProperty) && target.sharedMaterial.HasProperty("_MainTex");
            if (isBuiltInShader)
                textureProperty = "_MainTex";
        }
#endif

        /// <summary>
        /// Shows the serialized <see cref="video"/> at <paramref name="shownTime"/>,
        /// unless a track drives the surface or a frame from a <see cref="Show"/> call still stands.
        /// A change of renderer target applies to that held frame too.
        /// </summary>
        void ShowFields(float shownTime)
        {
            if (isDriven || isExternalFrameStanding)
            {
                ShowHeldFrameOnNewTarget();
                return;
            }

            isShowingExternalFrame = false;
            appliedVideo = video;
            appliedTime = time;
            ShowFrame(video, shownTime);
        }

        /// <summary>
        /// Moves the frame a track or a <see cref="Show"/> call holds to a changed renderer target: another
        /// <see cref="textureProperty"/> or <see cref="materialIndex"/>, or a cleared property, which takes it off.
        /// The old target gets its own look back first. Nothing happens while the target is the one already showing the frame.
        /// </summary>
        void ShowHeldFrameOnNewTarget()
        {
            bool hasFrame = shownVideo != null && texture != null;
            if (!hasFrame || !CanShow() || !TryGetComponent(out Renderer targetRenderer))
                return;

            bool isTargetChanged = targetRenderer != shownRenderer || materialIndex != shownMaterialIndex || textureProperty != shownTextureName;
            if (isTargetChanged)
                ShowOnRenderer(targetRenderer);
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

            if (TryGetComponent(out Renderer targetRenderer))
                ShowOnRenderer(targetRenderer);
        }

        /// <summary>
        /// Sets the frame texture on <paramref name="target"/>'s <see cref="textureProperty"/>, on the material slot <see cref="materialIndex"/> only,
        /// through a material property block, and its scale and offset (the property's _ST vector) so the bake's padding is cropped.
        /// The material's own tiling and offset stay.
        /// </summary>
        void ShowOnRenderer(Renderer target)
        {
            // With no property to show on, the frame set on the old one comes off.
            if (string.IsNullOrEmpty(textureProperty))
            {
                RestoreRenderer();
                return;
            }

            Material material = SharedMaterialAt(target, materialIndex);
            bool hasSlot = materialIndex >= 0 && materialIndex < SharedMaterials.Count;
            if (!hasSlot)
            {
                RestoreRenderer();
                return;
            }

            if (propertyIdsName != textureProperty)
            {
                propertyIdsName = textureProperty;
                textureId = Shader.PropertyToID(textureProperty);
                scaleOffsetId = Shader.PropertyToID(textureProperty + "_ST");
            }

            if (propertyBlock == null)
                propertyBlock = new MaterialPropertyBlock();

            // A new renderer, slot or property name gets the frame; the one before gets its own look back.
            bool isNewTarget = target != shownRenderer || materialIndex != shownMaterialIndex || textureId != shownTextureId;
            if (isNewTarget)
            {
                RestoreRenderer();
                CaptureSlot(target);
            }

            Vector4 materialScaleOffset = MaterialScaleOffset(material, scaleOffsetId);
            Vector4 scaleOffset = new Vector4(
                materialScaleOffset.x * shownContentUv.width,
                materialScaleOffset.y * shownContentUv.height,
                materialScaleOffset.z * shownContentUv.width,
                materialScaleOffset.w * shownContentUv.height);

            // Read first, so per-slot values other scripts set on this slot stay. A slot's own block replaces the renderer-wide
            // block for that slot, and Unity doesn't merge the two, so renderer-wide values don't reach the slot while frames show.
            target.GetPropertyBlock(propertyBlock, materialIndex);
            propertyBlock.SetTexture(textureId, texture);
            propertyBlock.SetVector(scaleOffsetId, scaleOffset);
            target.SetPropertyBlock(propertyBlock, materialIndex);

            shownRenderer = target;
            shownMaterialIndex = materialIndex;
            shownTextureName = textureProperty;
            shownTextureId = textureId;
            shownScaleOffsetId = scaleOffsetId;
        }

        /// <summary>Records what the material slot's property block held before the surface's first write to it.</summary>
        void CaptureSlot(Renderer target)
        {
            target.GetPropertyBlock(propertyBlock, materialIndex);
            slotHadBlock = !propertyBlock.isEmpty;
            slotHadTexture = slotHadBlock && propertyBlock.HasTexture(textureId);
            slotTexture = slotHadTexture ? propertyBlock.GetTexture(textureId) : null;
            slotHadScaleOffset = slotHadBlock && propertyBlock.HasVector(scaleOffsetId);
            slotScaleOffset = slotHadScaleOffset ? propertyBlock.GetVector(scaleOffsetId) : default;
        }

        /// <summary>
        /// Takes the surface's override off the material slot it last set a frame on. A slot that had no property block before
        /// is cleared, so later edits to the material show. A slot that had one gets back what it held: its own texture and
        /// scale and offset, or the material's, or the shader's declared default texture.
        /// </summary>
        void RestoreRenderer()
        {
            Renderer target = shownRenderer;
            shownRenderer = null;

            if (target == null || propertyBlock == null)
                return;

            if (!slotHadBlock)
            {
                target.SetPropertyBlock(null, shownMaterialIndex);
                return;
            }

            Material material = SharedMaterialAt(target, shownMaterialIndex);

            Texture restoredTexture = slotHadTexture ? slotTexture : null;
            if (!slotHadTexture && material != null && material.HasProperty(shownTextureId))
                restoredTexture = material.GetTexture(shownTextureId);

            if (restoredTexture == null)
                restoredTexture = ShaderDefaultTexture(material, shownTextureName);

            Vector4 restoredScaleOffset = slotHadScaleOffset ? slotScaleOffset : MaterialScaleOffset(material, shownScaleOffsetId);

            target.GetPropertyBlock(propertyBlock, shownMaterialIndex);
            propertyBlock.SetTexture(shownTextureId, restoredTexture);
            propertyBlock.SetVector(shownScaleOffsetId, restoredScaleOffset);
            target.SetPropertyBlock(propertyBlock, shownMaterialIndex);
        }

        /// <summary>Returns the renderer's shared material at <paramref name="index"/>, or null. Fills <see cref="SharedMaterials"/>.</summary>
        static Material SharedMaterialAt(Renderer target, int index)
        {
            target.GetSharedMaterials(SharedMaterials);

            if (index < 0 || index >= SharedMaterials.Count)
                return null;

            return SharedMaterials[index];
        }

        /// <summary>The default texture the material's shader declares for <paramref name="propertyName"/>, such as white or black.</summary>
        static Texture ShaderDefaultTexture(Material material, string propertyName)
        {
            Shader shader = material != null ? material.shader : null;
            int propertyIndex = shader != null ? shader.FindPropertyIndex(propertyName) : -1;
            if (propertyIndex < 0)
                return Texture2D.whiteTexture;

            switch (shader.GetPropertyTextureDefaultName(propertyIndex))
            {
                case "black":
                    return Texture2D.blackTexture;
                case "gray":
                case "grey":
                    return Texture2D.grayTexture;
                case "linearGray":
                case "linearGrey":
                    return Texture2D.linearGrayTexture;
                case "bump":
                case "normal":
                    return Texture2D.normalTexture;
                case "red":
                    return Texture2D.redTexture;
                default:
                    return Texture2D.whiteTexture;
            }
        }

        static Vector4 MaterialScaleOffset(Material material, int scaleOffsetId)
        {
            if (material != null && material.HasProperty(scaleOffsetId))
                return material.GetVector(scaleOffsetId);

            return new Vector4(1, 1, 0, 0);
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

            RestoreRenderer();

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
