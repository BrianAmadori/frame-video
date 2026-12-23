using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Draws a <see cref="FrameVideoSurface"/>'s frames in a UI canvas, tinted by the graphic's color.
    /// </summary>
    /// <remarks>
    /// Stays empty until it has a frame. The frame texture is never serialized.
    /// A video with motion draws with the Frame Video/UI Motion shader, through a material that is created at runtime and never saved.
    /// An image with its own material keeps it, and shows only the stored frames.
    /// </remarks>
    [AddComponentMenu("UI/Frame Video Image")]
    [RequireComponent(typeof(CanvasRenderer))]
    public class FrameVideoImage : MaskableGraphic
    {
        /// <summary>The name of the shader that draws a video with motion.</summary>
        public const string MotionShaderName = "Frame Video/UI Motion";

        /// <summary>
        /// The motion shader's path in the Resources folder, so a build includes it even when no material references it.
        /// </summary>
        const string MotionShaderResource = "FrameVideoUIMotion";

        /// <summary>The motion shader, shared by every image. Null until an image loads it.</summary>
        static Shader loadedMotionShader;

        /// <summary>True when the motion shader failed to load, so other images don't try again.</summary>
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
        /// Shows <paramref name="texture"/>, cropped to <paramref name="uv"/>.
        /// </summary>
        /// <param name="texture">The frame texture, or null to leave the image empty.</param>
        /// <param name="uv">The part of the texture to show, without the padding that a bake adds to reach a multiple of 4 pixels.</param>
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
        /// Draws with the motion shader, which blends toward <paramref name="next"/>. Call it again when a value changes.
        /// </summary>
        /// <param name="next">The next stored frame's texture.</param>
        /// <param name="motion">The motion field's texture.</param>
        /// <param name="parameters">(t, 0, 0, 0), where t is how far playback is toward the next frame, from 0 to below 1.</param>
        /// <param name="scale">x and y turn a frame uv into a field uv. z and w turn pixels into frame uv.</param>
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

        /// <summary>True while the image draws with its runtime motion material. For tests.</summary>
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
        /// Sets the motion values on the motion material, and on the stencil copy that a mask draws with.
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
        /// Destroys the motion material. The image creates a new one when it draws again.
        /// </summary>
        protected override void OnDisable()
        {
            base.OnDisable();

            // Destroy it here, because a script reload skips OnDestroy.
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

            // Draw nothing without a frame, or Unity shows its white fallback texture.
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
