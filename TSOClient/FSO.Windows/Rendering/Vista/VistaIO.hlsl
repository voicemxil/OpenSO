// OpenSO <-> Vista V3 adapter passes (cs_5_0). vista3.hlsl is kept verbatim from
// Prism-Reconstruction-Lab; everything engine-specific lives here.
//
// InputCS  (render res): engine scene color (gamma-encoded RGBA8) -> linear RGBA16F;
//                        engine velocity MRT -> Vista motion (RG16F) + reverse-Z depth (R32F),
//                        both resampled onto the color grid (they differ under supersampling).
// OutputCS (display res): Vista's linear output -> gamma-encoded RGBA8 for the engine's chain.

cbuffer VistaIOConstants : register(b0)
{
    int2 Size;           // dispatch grid: color grid for InputCS, display grid for OutputCS
    float2 InvSize;
    float DepthScale;    // world units for velocity.b == 1
    float NearZ;         // must match the NearZ/FarZ given to vista3.hlsl
    float FarZ;
    float Pad0;
};

Texture2D<float4> SrcColor    : register(t0);
Texture2D<float4> SrcVelocity : register(t1);
SamplerState PointClamp       : register(s0);

float3 SrgbToLinear(float3 c)
{
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, 0.0), 2.4);
    return float3(c.r <= 0.04045 ? lo.r : hi.r, c.g <= 0.04045 ? lo.g : hi.g, c.b <= 0.04045 ? lo.b : hi.b);
}

float3 LinearToSrgb(float3 c)
{
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 0.0), 1.0 / 2.4) - 0.055;
    return float3(c.r <= 0.0031308 ? lo.r : hi.r, c.g <= 0.0031308 ? lo.g : hi.g, c.b <= 0.0031308 ? lo.b : hi.b);
}

#ifdef VISTA_IO_INPUT
RWTexture2D<float4> OutColor  : register(u0);
RWTexture2D<float2> OutMotion : register(u1);
RWTexture2D<float>  OutDepth  : register(u2);

[numthreads(8, 8, 1)]
void InputCS(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= uint2(Size))) return;
    float4 c = SrcColor[id.xy];
    OutColor[id.xy] = float4(SrgbToLinear(saturate(c.rgb)), 1.0);

    // velocity is sampled by UV: it is render-res while color is native under supersampling
    float4 v = SrcVelocity.SampleLevel(PointClamp, (float2(id.xy) + 0.5) * InvSize, 0);
    // rg: current - previous, UV units (Vista's MotionPixels = -Display turns it into previous - current px)
    OutMotion[id.xy] = v.rg;
    // b: linear view distance / DepthScale -> reverse-Z device depth, the inverse of vista3.hlsl's
    // LinearDepth(d) = NearZ * FarZ / (NearZ + d * (FarZ - NearZ)).
    // The sky writes b = 1 exactly and unwritten pixels hold 0; both become d = 0, i.e. FarZ, which sits
    // far beyond DepthScale. Geometry saturates at b = 1 only at its own far plane (the next fp16 value
    // below 1 is 0.99951), so distant terrain against the sky keeps a real depth gap and Vista can see
    // the sky being uncovered behind it instead of smearing terrain colour over it.
    float d = 0.0;
    if (v.b > 1e-6 && v.b < 0.9999)
    {
        float z = v.b * DepthScale;
        d = saturate((NearZ * FarZ / max(z, NearZ) - NearZ) / (FarZ - NearZ));
    }
    OutDepth[id.xy] = d;
}
#endif

#ifdef VISTA_IO_OUTPUT
Texture2D<float4> VistaResult  : register(t2);
RWTexture2D<unorm float4> OutLdr : register(u0);

[numthreads(8, 8, 1)]
void OutputCS(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= uint2(Size))) return;
    OutLdr[id.xy] = float4(LinearToSrgb(saturate(VistaResult[id.xy].rgb)), 1.0);
}
#endif
