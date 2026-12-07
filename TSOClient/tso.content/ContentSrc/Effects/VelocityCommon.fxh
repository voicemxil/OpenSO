// Shared by every effect that has velocity-writing techniques (an #include, not a standalone effect).
//
// The velocity techniques are the stock shaders plus two extra outputs. Each velocity pixel shader calls
// the stock pixel shader for COLOR0, so the picture is the same whether or not a temporal effect (TAA,
// motion blur, AO) asked for the extra targets. C# picks the velocity technique only when one did.
//
//   COLOR1 (velocity): rg = screen-space motion in UV units, b = linear view distance, a = 1 (written)
//   COLOR2 (normal):   a = 1 for geometry, 0 for none. rgb = world normal scaled by
//                      0.5 + 0.5 * ambient light fraction (see AmbientNormal).
//
// Every extra output has alpha 1 (overwrite) or 0 (leave alone). The draws use ordinary alpha blending
// on all targets, each with its own alpha, so those are the only two values that survive it intact.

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
// OpenSO: geometry never packs to 1.0, which is reserved for the sky. Up to 0.75 (600 units) this is
// exact; past it a soft tail approaches 0.99, so the city backdrop beyond 800 units stays ordered and
// reads as nearer than the sky. Packed at exactly 1, its trees were indistinguishable from sky, and
// temporal AA could not reject them where the sky became visible behind a moving tree line.
float PackDepth(float4 clip)
{
    float x = max(clip.w, 0.0) / 800.0;
    return x <= 0.75 ? x : 0.75 + 0.24 * (1.0 - exp(-(x - 0.75) / 0.24));
}

// The fraction of a surface's light that is non-directional rides in the normal's length, so the AO
// composite can avoid darkening sun- or lamp-lit surfaces. 1 = fully ambient.
float4 AmbientNormal(float3 normal, float ambientFraction)
{
    return float4(normalize(normal) * (0.5 + 0.5 * ambientFraction), 1);
}

float4 VelocityOut(float4 currClip, float4 prevClip)
{
    return float4(ComputeVelocity(currClip, prevClip), PackDepth(currClip), 1);
}

// ---- Prepass ----
// The prepass draws the scene once, single-sampled, into velocity (COLOR0) and normal (COLOR1) before
// the colour pass, which then uses the stock shaders alone. Prepass pixel shaders call the stock pixel
// shader only for its alpha test.
struct PrepassPSOutput
{
    float4 velocity : COLOR0;
    float4 normal   : COLOR1;
};
