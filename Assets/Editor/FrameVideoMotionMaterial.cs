using UnityEngine;
using UnityEngine.Rendering;

namespace Brian.FrameVideo
{
    /// <summary>Makes the material the surface inspector offers for a video baked with motion.</summary>
    static class FrameVideoMotionMaterial
    {
        /// <summary>The shader of a motion material on a mesh.</summary>
        public const string ShaderName = "Frame Video/Unlit Motion";

        /// <summary>
        /// A new material with <paramref name="shader"/> that looks like <paramref name="oldMaterial"/> where it can: the color from _BaseColor or _Color,
        /// and the tiling and offset of <paramref name="frameProperty"/>. A video with alpha blends with it; others draw opaque.
        /// <paramref name="oldMaterial"/> isn't changed.
        /// </summary>
        public static Material Make(Shader shader, Material oldMaterial, string frameProperty, FrameVideo video)
        {
            Material material = new Material(shader);

            if (oldMaterial != null)
            {
                if (oldMaterial.HasProperty("_BaseColor"))
                    material.SetColor("_BaseColor", oldMaterial.GetColor("_BaseColor"));
                else if (oldMaterial.HasProperty("_Color"))
                    material.SetColor("_BaseColor", oldMaterial.GetColor("_Color"));

                if (!string.IsNullOrEmpty(frameProperty) && oldMaterial.HasProperty(frameProperty))
                {
                    material.SetTextureScale("_BaseMap", oldMaterial.GetTextureScale(frameProperty));
                    material.SetTextureOffset("_BaseMap", oldMaterial.GetTextureOffset(frameProperty));
                }
            }

            bool hasAlpha = video != null && video.isBaked && video.textureFormat == TextureFormat.BC7;
            if (hasAlpha)
            {
                material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0);
                material.SetOverrideTag("RenderType", "Transparent");
                material.renderQueue = (int)RenderQueue.Transparent;
            }

            return material;
        }
    }
}
