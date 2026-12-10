#ifndef FRAME_VIDEO_SAMPLE_MOTION_SHADER_GRAPH_INCLUDED
#define FRAME_VIDEO_SAMPLE_MOTION_SHADER_GRAPH_INCLUDED

// Shader Graph's Custom Function node: set Type to File, Source to this file and Name to FrameVideoSampleMotion.
// Inputs: Frame, Next and Motion (Texture2D), UV (Vector2, the frame's uv after its tiling and offset), Params and Scale (Vector4).
// Output: Color (Vector4).
// Expose four Blackboard properties with these references, which the surface sets: _FrameVideoNext (Texture2D), _FrameVideoMotion (Texture2D),
// _FrameVideoMotionParams (Vector4) and _FrameVideoMotionScale (Vector4, default 1, 1, 0, 0), and wire them to the node with the frame texture.

#include "FrameVideoSampleMotion.hlsl"

void FrameVideoSampleMotion_float(UnityTexture2D Frame, UnityTexture2D Next, UnityTexture2D Motion, float2 UV, float4 Params, float4 Scale, out float4 Color)
{
    Color = FrameVideoSampleMotion(Frame.tex, Frame.samplerstate, Next.tex, Next.samplerstate, Motion.tex, Motion.samplerstate, UV, Params, Scale);
}

void FrameVideoSampleMotion_half(UnityTexture2D Frame, UnityTexture2D Next, UnityTexture2D Motion, half2 UV, half4 Params, half4 Scale, out half4 Color)
{
    Color = (half4)FrameVideoSampleMotion(Frame.tex, Frame.samplerstate, Next.tex, Next.samplerstate, Motion.tex, Motion.samplerstate, UV, Params, Scale);
}

#endif
