// Shows a Frame Video baked with Interpolate Motion on a mesh, blending toward the next stored frame along the motion field.
// Unlit, with no pipeline include and no LightMode tag, so it draws in the built-in pipeline and in URP.
Shader "Frame Video/Unlit Motion"
{
    Properties
    {
        [MainTexture] _BaseMap ("Frame", 2D) = "white" {}
        [MainColor] _BaseColor ("Color", Color) = (1, 1, 1, 1)
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Source Blend", Float) = 1
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Destination Blend", Float) = 0
        [Enum(Off, 0, On, 1)] _ZWrite ("Depth Write", Float) = 1
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2

        // The surface sets these through a property block.
        [HideInInspector] _FrameVideoNext ("Next Frame", 2D) = "white" {}
        [HideInInspector] _FrameVideoMotion ("Motion Field", 2D) = "black" {}
        [HideInInspector] _FrameVideoMotionParams ("Motion Params", Vector) = (0, 0, 0, 0)
        [HideInInspector] _FrameVideoMotionScale ("Motion Scale", Vector) = (1, 1, 0, 0)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" "IgnoreProjector" = "True" }

        Blend [_SrcBlend] [_DstBlend]
        ZWrite [_ZWrite]
        Cull [_Cull]

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile_instancing

            #include "UnityCG.cginc"
            #include "FrameVideoSampleMotion.hlsl"

            sampler2D _BaseMap;
            float4 _BaseMap_ST;
            float4 _BaseColor;
            sampler2D _FrameVideoNext;
            sampler2D _FrameVideoMotion;
            float4 _FrameVideoMotionParams;
            float4 _FrameVideoMotionScale;

            struct Attributes
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.position = UnityObjectToClipPos(input.vertex);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                float4 color = FrameVideoSampleMotion(_BaseMap, _FrameVideoNext, _FrameVideoMotion, input.uv, _FrameVideoMotionParams, _FrameVideoMotionScale);
                return color * _BaseColor;
            }
            ENDCG
        }
    }
}
