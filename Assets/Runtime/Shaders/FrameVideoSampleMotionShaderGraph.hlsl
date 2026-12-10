#ifndef FRAME_VIDEO_SAMPLE_MOTION_SHADER_GRAPH_INCLUDED
#define FRAME_VIDEO_SAMPLE_MOTION_SHADER_GRAPH_INCLUDED

// The Custom Function of the Frame Video Motion sub-graph, for URP and HDRP Shader Graphs.
// Use the sub-graph, Runtime/Shaders/Frame Video Motion.shadersubgraph, rather than this file: drop it in a graph, connect the frame texture
// property to Frame, and use Color in place of sampling the frame.
//
// This file declares the four motion properties a FrameVideoSurface sets through its property block as shader globals, so a graph needs
// no Blackboard properties for them. Don't add _FrameVideoNext, _FrameVideoMotion, _FrameVideoMotionParams or _FrameVideoMotionScale
// to the graph's Blackboard: the shader would declare them twice and fail to compile.
// A sub-graph can't give the graph that uses it Blackboard properties: its own properties become the node's inputs,
// and an unconnected input is a constant, so the surface's values would never reach the shader.

TEXTURE2D(_FrameVideoNext);
SAMPLER(sampler_FrameVideoNext);
TEXTURE2D(_FrameVideoMotion);
SAMPLER(sampler_FrameVideoMotion);
float4 _FrameVideoMotionParams;
float4 _FrameVideoMotionScale;

// Frame: the frame texture property, with Use Tiling And Offset on, which the surface sets to crop the bake's padding.
// UV: the mesh's uv, before the frame's tiling and offset, which this applies.
// Color: the frame at t = 0, otherwise both frames warped toward each other along the motion field and blended by t,
// the math of Frame Video/Unlit Motion and of the bake's check. FrameVideoSampleMotion.hlsl says more.
void FrameVideoMotion_float(UnityTexture2D Frame, float2 UV, out float4 Color)
{
    float2 uv = UV * Frame.scaleTranslate.xy + Frame.scaleTranslate.zw;
    float t = _FrameVideoMotionParams.x;
    float4 field = SAMPLE_TEXTURE2D(_FrameVideoMotion, sampler_FrameVideoMotion, uv * _FrameVideoMotionScale.xy);
    float2 motionPixels = (field.rg * 255.0 - 128.0) * field.b;
    float2 offset = motionPixels * _FrameVideoMotionScale.zw;
    float4 fromFrame = SAMPLE_TEXTURE2D(Frame.tex, Frame.samplerstate, uv - offset * t);
    float4 fromNext = SAMPLE_TEXTURE2D(_FrameVideoNext, sampler_FrameVideoNext, uv + offset * (1.0 - t));
    Color = lerp(fromFrame, fromNext, t);
}

void FrameVideoMotion_half(UnityTexture2D Frame, half2 UV, out half4 Color)
{
    float4 color;
    FrameVideoMotion_float(Frame, UV, color);
    Color = (half4)color;
}

#endif
