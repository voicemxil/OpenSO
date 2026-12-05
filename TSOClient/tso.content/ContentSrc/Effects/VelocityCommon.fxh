// Shared by every effect that has velocity-writing techniques (an #include, not a standalone effect).
//
// The velocity techniques are the stock shaders plus two extra outputs. Each velocity pixel shader calls
// the stock pixel shader for COLOR0, so the picture is the same whether or not a temporal effect (TAA,
// motion blur, AO) asked for the extra targets. C# picks the velocity technique only when one did.
//
//   COLOR1 (velocity): rg = screen-space motion in UV units, b = linear view distance, a = 1 (written)
//   COLOR2 (normal):   rgb = world normal, a = 0 for "no geometry", else 0.5 + 0.5 * ambient light fraction

// Current-frame TAA jitter (NDC). It is baked into the current view-projection, so it is subtracted
// here to keep velocity jitter-free. The previous view-projection is supplied un-jittered.
float2 JitterNDC;

struct VelocityPSOutput
{
    float4 color    : COLOR0;
    float4 velocity : COLOR1;
    float4 normal   : COLOR2;
};

float2 ComputeVelocity(float4 curr, float4 prev)
{
    float currW = max(curr.w, 1e-4);
    float prevW = max(prev.w, 1e-4);
    float2 currNDC = curr.xy / currW - JitterNDC;
    float2 prevNDC = prev.xy / prevW;
    float2 v = (currNDC - prevNDC) * float2(0.5, -0.5);
    return clamp(v, -0.5, 0.5); // the fp16 buffer holds +/-0.5 losslessly
}

// Normalized linear view distance: clip.w / far plane (BasicCamera.FarPlane = 800).
float PackDepth(float4 clip) { return saturate(clip.w / 800.0); }

float4 VelocityOut(float4 currClip, float4 prevClip)
{
    return float4(ComputeVelocity(currClip, prevClip), PackDepth(currClip), 1);
}
