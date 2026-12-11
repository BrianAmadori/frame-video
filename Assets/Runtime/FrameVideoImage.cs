using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Draws a <see cref="FrameVideoSurface"/>'s frames in a UI canvas, tinted by the graphic's color.
    /// The surface hands it the frame texture, which is never serialized.
    /// It draws nothing until it has a frame.
    /// For a video baked with motion, it draws with the Frame Video/UI Motion shader by itself, through a material it makes at runtime and never saves,
    /// which blends toward the next stored frame. An image given its own material keeps it, and shows the stored frames.
    /// </summary>
    [AddComponentMenu("UI/Frame Video Image")]
    [RequireComponent(typeof(CanvasRenderer))]
    public class FrameVideoImage : MaskableGraphic
    {
        /// <summary>The name of the shader a motion video draws with.</summary>
        public const string MotionShaderName = "Frame Video/UI Motion";

        /// <summary>
        /// The motion shader's path under the package's Resources folder. A build always includes Resources, so the shader loads there
        /// even when no scene or material references it, as for an image added at runtime.
        /// </summary>
        const string MotionShaderResource = "FrameVideoUIMotion";

        /// <summary>The motion shader once loaded, shared by every image, or null before the first look.</summary>
        static Shader loadedMotionShader;

        /// <summary>True once a look for the motion shader found nothing, so later images don't look again.</summary>
        static bool isMotionShaderMissing;

        Texture frameTexture;
        Rect frameUv;
        Material motionMaterial;
        bool usesMotion;
        Texture nextTexture;
        Texture motionTexture;
        Vector4 motionParams;
        Vector4 motionScale;

        /// <inheritdoc />
        public override Texture mainTexture => frameTexture;

        /// <summary>
        /// Shows <paramref name="texture"/>, cropped to <paramref name="uv"/>. A null texture draws nothing.
        /// </summary>
        /// <param name="texture">The frame texture, or null to draw nothing.</param>
        /// <param name="uv">The part of the texture to show, which crops the padding a bake adds to reach a multiple of 4.</param>
        public void SetTexture(Texture texture, Rect uv)
        {
            bool isNewTexture = texture != frameTexture;
            bool isNewGeometry = isNewTexture || uv != frameUv;

            frameTexture = texture;
            frameUv = uv;

            if (isNewTexture)
                SetMaterialDirty();

            if (isNewGeometry)
                SetVerticesDirty();
        }

        /// <summary>
        /// Draws with the motion shader, blending from the frame toward <paramref name="next"/> along <paramref name="motion"/>'s vectors.
        /// The surface calls it on every frame it shows from a video baked with motion.
        /// </summary>
        /// <param name="next">The next stored frame's texture.</param>
        /// <param name="motion">The motion field's texture.</param>
        /// <param name="parameters">(t, 0, 0, 0), t being how far playback is toward the next frame.</param>
        /// <param name="scale">(frame uv to field uv x, y, pixels to frame uv x, y).</param>
        public void SetMotion(Texture next, Texture motion, Vector4 parameters, Vector4 scale)
        {
            nextTexture = next;
            motionTexture = motion;
            motionParams = parameters;
            motionScale = scale;

            if (!usesMotion)
            {
                usesMotion = true;
                SetMaterialDirty();
            }

            ApplyMotion();
        }

        /// <summary>Goes back to the default UI material, for a video without motion.</summary>
        public void ClearMotion()
        {
            if (!usesMotion)
                return;

            usesMotion = false;
            SetMaterialDirty();
        }

        /// <summary>True while the image draws with its runtime motion material, for tests.</summary>
        internal bool isDrawingMotion => usesMotion && m_Material == null && MotionMaterial() != null;

        /// <inheritdoc />
        public override Material defaultMaterial => usesMotion && MotionMaterial() != null ? motionMaterial : base.defaultMaterial;

        /// <inheritdoc />
        protected override void UpdateMaterial()
        {
            base.UpdateMaterial();
            ApplyMotion();
        }

        Material MotionMaterial()
        {
            if (motionMaterial != null)
                return motionMaterial;

            if (loadedMotionShader == null && !isMotionShaderMissing)
            {
                loadedMotionShader = Resources.Load<Shader>(MotionShaderResource);
                isMotionShaderMissing = loadedMotionShader == null;
            }

            Shader shader = loadedMotionShader;
            if (shader == null)
                return null;

            motionMaterial = new Material(shader) { name = MotionShaderName, hideFlags = HideFlags.HideAndDontSave };
            return motionMaterial;
        }

        /// <summary>
        /// Sets the motion values on the runtime material and on the material the canvas draws with, which a mask replaces with a stencil copy.
        /// </summary>
        void ApplyMotion()
        {
            if (!usesMotion || m_Material != null || MotionMaterial() == null)
                return;

            SetMotionValues(motionMaterial);

            Material drawn = TryGetComponent(out CanvasRenderer drawing) && drawing.materialCount > 0 ? drawing.GetMaterial(0) : null;
            if (drawn != null && drawn != motionMaterial)
                SetMotionValues(drawn);
        }

        void SetMotionValues(Material target)
        {
            target.SetTexture(FrameVideoFrameTextures.NextId, nextTexture);
            target.SetTexture(FrameVideoFrameTextures.MotionId, motionTexture);
            target.SetVector(FrameVideoFrameTextures.ParamsId, motionParams);
            target.SetVector(FrameVideoFrameTextures.ScaleId, motionScale);
        }

        /// <summary>
        /// Destroys the runtime motion material. Unity disables the image before a script reload, which skips OnDestroy, so the material
        /// goes here, and the image makes a new one when it draws again.
        /// </summary>
        protected override void OnDisable()
        {
            base.OnDisable();

            if (motionMaterial == null)
                return;

            if (Application.isPlaying)
                Destroy(motionMaterial);
            else
                DestroyImmediate(motionMaterial);

            motionMaterial = null;
        }

        /// <inheritdoc />
        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();

            // Without a frame, draw nothing rather than Unity's white fallback texture.
            if (frameTexture == null)
                return;

            Rect rect = GetPixelAdjustedRect();
            Color32 vertexColor = color;

            vh.AddVert(new Vector3(rect.xMin, rect.yMin), vertexColor, new Vector2(frameUv.xMin, frameUv.yMin));
            vh.AddVert(new Vector3(rect.xMin, rect.yMax), vertexColor, new Vector2(frameUv.xMin, frameUv.yMax));
            vh.AddVert(new Vector3(rect.xMax, rect.yMax), vertexColor, new Vector2(frameUv.xMax, frameUv.yMax));
            vh.AddVert(new Vector3(rect.xMax, rect.yMin), vertexColor, new Vector2(frameUv.xMax, frameUv.yMin));

            vh.AddTriangle(0, 1, 2);
            vh.AddTriangle(2, 3, 0);
        }
    }
}
