#ifndef FRAME_VIDEO_SAMPLE_MOTION_SHADER_GRAPH_INCLUDED
#define FRAME_VIDEO_SAMPLE_MOTION_SHADER_GRAPH_INCLUDED

// Add Frame Video Motion.shadersubgraph to your URP or HDRP graph, instead of using this file.

// Don't add these four properties to the graph's Blackboard, or the shader would declare them twice.
TEXTURE2D(_FrameVideoNext);
SAMPLER(sampler_FrameVideoNext);
TEXTURE2D(_FrameVideoMotion);
SAMPLER(sampler_FrameVideoMotion);
// They can't be sub-graph properties, because the surface can't set the inputs of a node.
float4 _FrameVideoMotionParams;
float4 _FrameVideoMotionScale;

// Frame: the frame texture property, with Use Tiling And Offset on, so the surface can crop the bake's padding.
// UV: the mesh's uv, before the frame's tiling and offset.
// Color: the frame alone at t = 0. Otherwise, both frames warped along the motion field and blended by t.
void FrameVideoMotion_float(UnityTexture2D Frame, float2 UV, out float4 Color)
{
    float2 uv = UV * Frame.scaleTranslate.xy + Frame.scaleTranslate.zw;
    float t = _FrameVideoMotionParams.x;
    // Keep this the same as the math in FrameVideoSampleMotion.hlsl.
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
