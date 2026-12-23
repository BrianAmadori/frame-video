#ifndef FRAME_VIDEO_SAMPLE_MOTION_INCLUDED
#define FRAME_VIDEO_SAMPLE_MOTION_INCLUDED

// For any shader that shows a video baked with Interpolate Motion.
//
// Declare these four properties. A FrameVideoSurface sets them through a property block on its renderer:
//   _FrameVideoNext         the next stored frame, sampled like the frame texture.
//   _FrameVideoMotion       the motion field: one texel per motion block, linear, bilinear, clamped.
//                           rg = vector + 128 in pixels, b = 1 to warp or 0 to crossfade.
//   _FrameVideoMotionParams x = t, how far playback is toward the next frame, 0 to below 1. t = 0 shows the frame alone.
//   _FrameVideoMotionScale  xy = frame uv to field uv, zw = pixels to frame uv.
// A FrameVideoImage sets them only on the material that it creates at runtime, not on yours.
//
// Call FrameVideoSampleMotion instead of sampling the frame. Pass the uv after the frame's _ST transform, which crops the bake's padding.
// It warps both frames along the motion field and blends them by t, with the same math as the bake.

// Returns how far a pixel moves from the frame to the next, in frame uv.
float2 FrameVideoMotionOffset(float4 field, float4 scale)
{
    float2 motionPixels = (field.rg * 255.0 - 128.0) * field.b;
    return motionPixels * scale.zw;
}

// For Shader Graph and SRP shaders. OpenGL ES 2 has no texture objects.
#if !defined(SHADER_API_GLES)
float4 FrameVideoSampleMotion(Texture2D frame, SamplerState frameSampler, Texture2D next, SamplerState nextSampler,
    Texture2D motion, SamplerState motionSampler, float2 uv, float4 motionParams, float4 motionScale)
{
    float t = motionParams.x;
    float2 offset = FrameVideoMotionOffset(motion.Sample(motionSampler, uv * motionScale.xy), motionScale);
    float4 fromFrame = frame.Sample(frameSampler, uv - offset * t);
    float4 fromNext = next.Sample(nextSampler, uv + offset * (1.0 - t));
    return lerp(fromFrame, fromNext, t);
}
#endif

// For built-in and UI shaders, which declare textures as sampler2D.
float4 FrameVideoSampleMotion(sampler2D frame, sampler2D next, sampler2D motion, float2 uv, float4 motionParams, float4 motionScale)
{
    float t = motionParams.x;
    float2 offset = FrameVideoMotionOffset(tex2D(motion, uv * motionScale.xy), motionScale);
    float4 fromFrame = tex2D(frame, uv - offset * t);
    float4 fromNext = tex2D(next, uv + offset * (1.0 - t));
    return lerp(fromFrame, fromNext, t);
}

#endif
