using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Draws a <see cref="FrameVideoSurface"/>'s frames in a UI canvas, tinted by the graphic's color.
    /// The surface hands it the frame texture, which is never serialized.
    /// It draws nothing until it has a frame.
    /// </summary>
    [AddComponentMenu("UI/Frame Video Image")]
    public class FrameVideoImage : MaskableGraphic
    {
        Texture frameTexture;
        Rect frameUv;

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
