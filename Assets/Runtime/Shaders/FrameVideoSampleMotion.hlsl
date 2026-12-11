#ifndef FRAME_VIDEO_SAMPLE_MOTION_INCLUDED
#define FRAME_VIDEO_SAMPLE_MOTION_INCLUDED

// Frame Video motion interpolation, for any shader that shows a video baked with Interpolate Motion.
//
// A FrameVideoSurface sets four properties beside the frame texture, through a property block on a renderer
// or on the material of a FrameVideoImage:
//   _FrameVideoNext         the next stored frame, sampled like the frame texture.
//   _FrameVideoMotion       the motion field, one texel per block, linear, bilinear, clamped: rg = vector + 128 in pixels,
//                           b = 1 where the block warps, 0 where it crossfades.
//   _FrameVideoMotionParams x = t, how far playback is from the frame toward the next, 0 to below 1. t = 0 shows the frame alone.
//   _FrameVideoMotionScale  xy = frame uv to field uv, zw = pixels to frame uv.
//
// Call FrameVideoSampleMotion with the frame's uv after its _ST transform, which crops the bake's padding, in place of sampling the frame.
// It warps both frames toward each other along the field and blends them by t, the math the bake checked each block against.

// The offset in frame uv that a sampled field texel moves a pixel by over the whole way from the frame to the next.
float2 FrameVideoMotionOffset(float4 field, float4 scale)
{
    float2 motionPixels = (field.rg * 255.0 - 128.0) * field.b;
    return motionPixels * scale.zw;
}

// With texture objects and samplers, as Shader Graph and SRP shaders declare them. OpenGL ES 2 has no texture objects.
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

// With sampler2D, as built-in and UI shaders declare their textures.
float4 FrameVideoSampleMotion(sampler2D frame, sampler2D next, sampler2D motion, float2 uv, float4 motionParams, float4 motionScale)
{
    float t = motionParams.x;
    float2 offset = FrameVideoMotionOffset(tex2D(motion, uv * motionScale.xy), motionScale);
    float4 fromFrame = tex2D(frame, uv - offset * t);
    float4 fromNext = tex2D(next, uv + offset * (1.0 - t));
    return lerp(fromFrame, fromNext, t);
}

#endif
