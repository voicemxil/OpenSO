// BillboardVelocity.fx — headline billboard (BasicEffect replacement) writing velocity + depth to MRT1.
// Conventions match SkyVelocity/Vitaboy: velocity.rg = UV-space delta, .b = linear depth
// saturate(clip.w / 800), .a = 1 (valid; MRT1 must be written opaque — PPXDepthEngine.VelocityColorBlend).

float4x4 MVP;     // current World * View * Projection (jittered — TAA sampling)
float4x4 PrevMVP; // previous frame's billboard transform x previous UN-jittered ViewProjection
float2   JitterNDC;

texture BillboardTex;
sampler BillboardSampler = sampler_state {
    texture = <BillboardTex>;
    AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = LINEAR; MINFILTER = LINEAR; MAGFILTER = LINEAR;
};

struct VSIn  { float4 position : SV_Position0; float2 texCoord : TEXCOORD0; };
struct VSOut {
    float4 position : SV_Position0;
    float2 texCoord : TEXCOORD0;
    float4 currClip : TEXCOORD1;
    float4 prevClip : TEXCOORD2;
};
// Three outputs to match the three targets bound during the velocity pass. Alpha 0 on the normal
// marks "no geometry", so AO skips billboards.
struct PSOut { float4 color : COLOR0; float4 velocity : COLOR1; float4 normal : COLOR2; };

VSOut BillboardVS(VSIn input)
{
    VSOut o = (VSOut)0;
    float4 p = mul(input.position, MVP);
    o.position = p;
    o.texCoord = input.texCoord;
    o.currClip = p;
    o.prevClip = mul(input.position, PrevMVP);
    return o;
}

float2 ComputeVelocity(float4 curr, float4 prev)
{
    float cw = max(curr.w, 1e-4);
    float pw = max(prev.w, 1e-4);
    float2 c = curr.xy / cw - JitterNDC;
    float2 p = prev.xy / pw;
    return clamp((c - p) * float2(0.5, -0.5), -0.5, 0.5); // wide clamp — a tight one saturates real motion (see Vitaboy.fx)
}

PSOut BillboardPS(VSOut input)
{
    PSOut o;
    float4 c = tex2D(BillboardSampler, input.texCoord);
    // Transparent texels must not stamp velocity/depth over the scene behind (same rule as Vitaboy).
    if (c.a < 0.01) discard;
    o.color = c;
    o.velocity = float4(ComputeVelocity(input.currClip, input.prevClip), saturate(input.currClip.w / 800.0), 1.0);
    o.normal = float4(0, 0, 0, 0);
    return o;
}

technique DrawBillboard
{
    pass MainPass
    {
#if SM4
        VertexShader = compile vs_4_0 BillboardVS();
        PixelShader  = compile ps_4_0 BillboardPS();
#else
        VertexShader = compile vs_3_0 BillboardVS();
        PixelShader  = compile ps_3_0 BillboardPS();
#endif
    }
}

// Prepass: velocity (COLOR0) and normal (COLOR1) only; the colour pass draws the stock billboard.
struct PrepassOut { float4 velocity : COLOR0; float4 normal : COLOR1; };

PrepassOut BillboardPrepassPS(VSOut input)
{
    PrepassOut o;
    float4 c = tex2D(BillboardSampler, input.texCoord);
    if (c.a < 0.01) discard;
    o.velocity = float4(ComputeVelocity(input.currClip, input.prevClip), saturate(input.currClip.w / 800.0), 1.0);
    o.normal = float4(0, 0, 0, 0); // no geometry: AO skips billboards
    return o;
}

technique DrawBillboardPrepass
{
    pass MainPass
    {
#if SM4
        VertexShader = compile vs_4_0 BillboardVS();
        PixelShader  = compile ps_4_0 BillboardPrepassPS();
#else
        VertexShader = compile vs_3_0 BillboardVS();
        PixelShader  = compile ps_3_0 BillboardPrepassPS();
#endif
    }
}
