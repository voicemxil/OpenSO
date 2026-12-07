#include "LightingCommon.fx"
#include "VelocityCommon.fxh"

float4x4 World;
float4x4 ViewProjection;

// Previous-frame transforms, used only by the velocity techniques (see VelocityCommon.fxh).
float4x4 PreviousWorld;
float4x4 PreviousViewProjection;

// Texture LOD bias, negative while TAA renders below native resolution and 0 otherwise.
// At 0 every fetch below is exactly the stock one.
float MipBias;

float ObjectID;
float2 UVScale;
float4 AmbientLight;
float SideMask;

texture MeshTex;
sampler TexSampler = sampler_state {
	texture = <MeshTex>;
	MinFilter = Linear;
	MagFilter = Linear;
	MipFilter = Linear;
	AddressU = Clamp;
	AddressV = Clamp;
};

texture AnisoTex;
sampler AnisoSampler = sampler_state {
	texture = <AnisoTex>;
	MipFilter = Anisotropic;
	MagFilter = Anisotropic;
	MinFilter = Anisotropic;
	AddressU = Clamp;
	AddressV = Clamp;
	MaxAnisotropy = 8;
};

texture MaskTex;
sampler MaskSampler = sampler_state {
	texture = <MaskTex>;
	MinFilter = Linear;
	MagFilter = Linear;
	MipFilter = Linear;
	AddressU = Clamp;
	AddressV = Clamp;
};

struct VertexIn
{
	float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
	float3 normal : TEXCOORD1;
};

struct VertexOut
{
	float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
	float4 modelPos : TEXCOORD1;
	float3 normal : TEXCOORD2;
};

VertexOut rcVertex(float4 position, float2 texCoord, float3 normal, float4x4 world) {
	VertexOut result;

	result.texCoord = texCoord * UVScale;

	float4 wPos = mul(position, world);
	float4 finalPos = mul(wPos, ViewProjection);
	result.position = finalPos;
	result.modelPos = wPos;
	result.normal = mul(normal, (float3x3)world);

	return result;
}

VertexOut vsRC(VertexIn v) {
	return rcVertex(v.position, v.texCoord, v.normal, World);
}

float4 rcTex(VertexOut v) {
	return tex2Dbias(TexSampler, float4(v.texCoord, 0, MipBias));
}

float4 psRC(VertexOut v) : COLOR0
{
	float4 color = gammaMul(rcTex(v), lightProcess(v.modelPos));
	if (color.a < 0.01) discard;
	return color;
}

// pctAmbient: fraction of the light here that is non-directional (the velocity technique hands it to AO).
float4 rcDirColor(VertexOut v, out float pctAmbient)
{
	float4 color = gammaMul(rcTex(v), lightProcessDirectionAmbient(v.modelPos, normalize(v.normal), int(Level), pctAmbient));
	if (color.a < 0.01) discard;
	return color;
}

float4 psDirRC(VertexOut v) : COLOR0
{
	float pctAmbient;
	return rcDirColor(v, pctAmbient);
}

float4 psDummy(VertexOut v) : COLOR0
{
	return float4(1,1,1,1);
}

float4 psDepthClear(VertexOut v, out float depth : DEPTH0) : COLOR0
{
	depth = 1;
	return float4(1,1,1,1);
}

float4 psLMapRC(VertexOut v) : COLOR0
{
	return float4(1,1,1,1) * (1 - (v.modelPos.y / (3 * 2.95)) / 5);
}

float4 psDisabledRC(VertexOut v) : COLOR0
{
	float4 color = gammaMul(tex2D(TexSampler, v.texCoord), lightProcess(v.modelPos));
	float gray = dot(color.xyz, float3(0.2989, 0.5870, 0.1140));
	color = float4(gray, gray, gray, color.a);
	return color;
}

struct WallVertexIn
{
	float4 position : SV_Position0;
	float4 color : COLOR0;
	float3 texCoord : TEXCOORD0;
};

struct WallVertexOut
{
	float4 position : SV_Position0;
	float4 color : COLOR0;
	float3 texCoord : TEXCOORD0;
	float4 modelPos : TEXCOORD1;
};

SamplerState g_samPoint
{
	Filter = POINT;
	AddressU = Wrap;
	AddressV = Wrap;
};

WallVertexOut vsWallRC(WallVertexIn v) {
	WallVertexOut result;

	result.texCoord = v.texCoord;

	float4 wPos = mul(v.position, World);

	/*if (v.texCoord.y > CurrentLevel + 0.1) {
		//can be subject to cutaway
		if (CutawayTex.SampleLevel(g_samPoint, wPos.xz * WorldToLightFactor.xz + CutawayOffset, 0).a > 0.5f) wPos.y -= 2.45f;
	}*/

	float4 finalPos = mul(wPos, ViewProjection);
	result.color = v.color;
	result.position = finalPos;
	result.modelPos = wPos;

	return result;
}

float4 psWallRC(WallVertexOut v) : COLOR0
{
	float4 mPos = v.modelPos;
	mPos.y = v.texCoord.y*2.95*3;
	float2 texC = v.texCoord.xy;
	texC.x = frac(texC.x);
	texC.y = frac(((v.texCoord.y % 1)-1/240)/-1.04);
#if SIMPLE
	float4 color = gammaMul(v.color * tex2D(TexSampler, texC), lightInterp(mPos, v.texCoord.z)); // version for no mipmaps
#else
	float4 color = gammaMul(v.color * tex2Dgrad(AnisoSampler, texC, ddx(v.texCoord.xy) * exp2(MipBias), ddy(v.texCoord.xy) * exp2(MipBias)), lightInterp(mPos, v.texCoord.z));
#endif
	if (SideMask != 0) {
		//our mask is actually a texture of a top right wall.
		//skew the texcoord appropriately.

		texC.x = frac(texC.x);
		texC.y = frac((frac(v.texCoord.y)*0.970)*(-(1-0.1185))+(1-texC.x)*0.1185*SideMask - 0.117);
	}
	float4 maskC = tex2D(MaskSampler, texC);
	color.a *= maskC.a;
	if (color.a < 0.1) discard;
	return color;
}

WallVertexOut vsWallLMap(WallVertexIn v) {
	WallVertexOut result;

	float4 position = v.position;
	float2 tc = v.texCoord.xy;
	//we don't care about the terrain elevation of walls in this mode, only their level...
	//first we want to remove cutaways. this is easy - ceiling the y component of the texcoord
	tc.y = ceil(tc.y - 0.001);
	position.z = tc.y; //this makes a wall's height equal to its level. of course, two 
	result.texCoord = float3(tc, v.texCoord.z);

	float4 wPos = mul(position, World);
	float4 finalPos = mul(wPos, ViewProjection);
	result.color = v.color;
	result.position = finalPos;
	result.modelPos = wPos;

	return result;
}

float4 psWallLMap(WallVertexOut v) : COLOR0
{
	float3 texC = v.texCoord;
	if (texC.y - 0.001 < Level) discard; //ignore under current level
	//fade out as we get further away from the floor.
	//of course, lightmaps for upper levels
	float4 color = float4(1, 1, 1, 1) * (1 - (texC.y - Level) / 5); 

	//still want to mask, of course...
	texC.x = frac(texC.x);
	texC.y = frac(((v.texCoord.y % 1) - 1 / 240) / -1.04);

	if (SideMask != 0) {
		//our mask is actually a texture of a top right wall.
		//skew the texcoord appropriately.

		texC.x = frac(texC.x);
		texC.y = frac((frac(v.texCoord.y)*0.970)*(-(1 - 0.1185)) + (1 - texC.x)*0.1185*SideMask - 0.117);
	}
	float4 maskC = tex2D(MaskSampler, texC.xy);
	color.a *= maskC.a;
	if (color.a < 0.02) discard;
	return color;
}

technique Draw
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRC();
		PixelShader = compile ps_4_0_level_9_3 psRC();
#else
		VertexShader = compile vs_3_0 vsRC();
		PixelShader = compile ps_3_0 psRC();
#endif;
	}

	pass PassDirectional
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRC();
		PixelShader = compile ps_4_0_level_9_3 psDirRC();
#else
		VertexShader = compile vs_3_0 vsRC();
		PixelShader = compile ps_3_0 psDirRC();
#endif;
	}
}

// ---------------------------------------------------------------------------- DrawWithVelocity
// Same as Draw, plus velocity and normal outputs (see VelocityCommon.fxh). Pass layout matches Draw
// so the PassOffset/DirPassOffset selection still works.
struct VertexOutV
{
	VertexOut base;
	float4 currClip : TEXCOORD3;
	float4 prevClip : TEXCOORD4;
};

VertexOutV rcVertexV(float4 position, float2 texCoord, float3 normal, float4x4 world, float4x4 prevWorld)
{
	VertexOutV r;
	r.base = rcVertex(position, texCoord, normal, world);
	r.currClip = r.base.position;
	r.prevClip = mul(mul(position, prevWorld), PreviousViewProjection);
	return r;
}

VertexOutV vsRCV(VertexIn v)
{
	return rcVertexV(v.position, v.texCoord, v.normal, World, PreviousWorld);
}

VelocityPSOutput psRCV(VertexOutV v)
{
	VelocityPSOutput o;
	o.color = psRC(v.base);
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = float4(normalize(v.base.normal), 1);
	return o;
}

VelocityPSOutput psDirRCV(VertexOutV v)
{
	VelocityPSOutput o;
	float pctAmbient;
	o.color = rcDirColor(v.base, pctAmbient);
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = AmbientNormal(v.base.normal, pctAmbient);
	return o;
}

technique DrawWithVelocity
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCV();
		PixelShader = compile ps_4_0_level_9_3 psRCV();
#else
		VertexShader = compile vs_3_0 vsRCV();
		PixelShader = compile ps_3_0 psRCV();
#endif;
	}

	pass PassDirectional
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCV();
		PixelShader = compile ps_4_0_level_9_3 psDirRCV();
#else
		VertexShader = compile vs_3_0 vsRCV();
		PixelShader = compile ps_3_0 psDirRCV();
#endif;
	}
}

// ---------------------------------------------------------------------------- Instanced draws
// Per-instance World (and PreviousWorld for the velocity variant) arrives as stream-1 vertex data,
// one full matrix row per TEXCOORD, row-major exactly as written by DGRPRenderer.DrawInstanced.
struct VertexInInstanced
{
	float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
	float3 normal : TEXCOORD1;
	float4 instRow0 : TEXCOORD2;
	float4 instRow1 : TEXCOORD3;
	float4 instRow2 : TEXCOORD4;
	float4 instRow3 : TEXCOORD5;
};

VertexOut vsRCInstanced(VertexInInstanced v)
{
	float4x4 instWorld = float4x4(v.instRow0, v.instRow1, v.instRow2, v.instRow3);
	return rcVertex(v.position, v.texCoord, v.normal, instWorld);
}

technique DrawInstanced
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCInstanced();
		PixelShader = compile ps_4_0_level_9_3 psRC();
#else
		VertexShader = compile vs_3_0 vsRCInstanced();
		PixelShader = compile ps_3_0 psRC();
#endif;
	}

	pass PassDirectional
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCInstanced();
		PixelShader = compile ps_4_0_level_9_3 psDirRC();
#else
		VertexShader = compile vs_3_0 vsRCInstanced();
		PixelShader = compile ps_3_0 psDirRC();
#endif;
	}
}

struct VertexInInstancedV
{
	float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
	float3 normal : TEXCOORD1;
	float4 instRow0 : TEXCOORD2;
	float4 instRow1 : TEXCOORD3;
	float4 instRow2 : TEXCOORD4;
	float4 instRow3 : TEXCOORD5;
	float4 prevRow0 : TEXCOORD6;
	float4 prevRow1 : TEXCOORD7;
	float4 prevRow2 : TEXCOORD8;
	float4 prevRow3 : TEXCOORD9;
};

VertexOutV vsRCInstancedV(VertexInInstancedV v)
{
	float4x4 instWorld = float4x4(v.instRow0, v.instRow1, v.instRow2, v.instRow3);
	float4x4 instPrevWorld = float4x4(v.prevRow0, v.prevRow1, v.prevRow2, v.prevRow3);
	return rcVertexV(v.position, v.texCoord, v.normal, instWorld, instPrevWorld);
}

technique DrawInstancedWithVelocity
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCInstancedV();
		PixelShader = compile ps_4_0_level_9_3 psRCV();
#else
		VertexShader = compile vs_3_0 vsRCInstancedV();
		PixelShader = compile ps_3_0 psRCV();
#endif;
	}

	pass PassDirectional
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCInstancedV();
		PixelShader = compile ps_4_0_level_9_3 psDirRCV();
#else
		VertexShader = compile vs_3_0 vsRCInstancedV();
		PixelShader = compile ps_3_0 psDirRCV();
#endif;
	}
}

technique DepthClear
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRC();
		PixelShader = compile ps_4_0_level_9_3 psDummy();
#else
		VertexShader = compile vs_3_0 vsRC();
		PixelShader = compile ps_3_0 psDummy();
#endif;
	}

	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRC();
		PixelShader = compile ps_4_0_level_9_3 psDepthClear();
#else
		VertexShader = compile vs_3_0 vsRC();
		PixelShader = compile ps_3_0 psDepthClear();
#endif;
	}
}

technique DisabledDraw
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRC();
		PixelShader = compile ps_4_0_level_9_3 psDisabledRC();
#else
		VertexShader = compile vs_3_0 vsRC();
		PixelShader = compile ps_3_0 psDisabledRC();
#endif;
	}
}

// Greyed-out objects drawn while the velocity targets are bound.
VelocityPSOutput psDisabledRCV(VertexOutV v)
{
	VelocityPSOutput o;
	float4 color = psDisabledRC(v.base);
	o.color = color;
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = float4(normalize(v.base.normal), 1);
	return o;
}

technique DisabledDrawWithVelocity
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCV();
		PixelShader = compile ps_4_0_level_9_3 psDisabledRCV();
#else
		VertexShader = compile vs_3_0 vsRCV();
		PixelShader = compile ps_3_0 psDisabledRCV();
#endif;
	}
}

technique WallDraw
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsWallRC();
		PixelShader = compile ps_4_0_level_9_3 psWallRC();
#else
		VertexShader = compile vs_3_0 vsWallRC();
		PixelShader = compile ps_3_0 psWallRC();
#endif;
	}
}

technique WallLMap
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsWallLMap();
		PixelShader = compile ps_4_0_level_9_3 psWallLMap();
#else
		VertexShader = compile vs_3_0 vsWallLMap();
		PixelShader = compile ps_3_0 psWallLMap();
#endif;
	}
}

// ---------------------------------------------------------------------------- Wall velocity
// vsWallRC/psWallRC plus velocity and normal outputs. Walls are static, so PreviousWorld is not used:
// velocity is camera-only (ViewProjection vs PreviousViewProjection).
struct WallVertexOutV
{
    WallVertexOut base;
    float4 currClip : TEXCOORD2;
    float4 prevClip : TEXCOORD3;
};

WallVertexOutV vsWallRCV(WallVertexIn v)
{
    WallVertexOutV result;
    result.base = vsWallRC(v);
    result.currClip = result.base.position;
    result.prevClip = mul(result.base.modelPos, PreviousViewProjection);
    return result;
}

VelocityPSOutput psWallRCV(WallVertexOutV v)
{
    VelocityPSOutput o;
    o.color = psWallRC(v.base);
    o.velocity = VelocityOut(v.currClip, v.prevClip);
    // Walls are planar, so a derivative-reconstructed face normal is safe here.
    o.normal = float4(normalize(cross(ddy(v.base.modelPos.xyz), ddx(v.base.modelPos.xyz))), 1);
    return o;
}

technique WallDrawWithVelocity
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0_level_9_3 vsWallRCV();
        PixelShader = compile ps_4_0_level_9_3 psWallRCV();
#else
        VertexShader = compile vs_3_0 vsWallRCV();
        PixelShader = compile ps_3_0 psWallRCV();
#endif;
    }
}

technique LMapDraw
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRC();
		PixelShader = compile ps_4_0_level_9_3 psLMapRC();
#else
		VertexShader = compile vs_3_0 vsRC();
		PixelShader = compile ps_3_0 psLMapRC();
#endif;
	}
}

// ---------------------------------------------------------------------------- Prepass
// See VelocityCommon.fxh. Pass layout of Prepass / PrepassInstanced matches Draw / DrawInstanced.
PrepassPSOutput psRCPrepass(VertexOutV v)
{
	PrepassPSOutput o;
	float4 color = psRC(v.base); // alpha test only
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = float4(normalize(v.base.normal), 1);
	return o;
}

PrepassPSOutput psDirRCPrepass(VertexOutV v)
{
	PrepassPSOutput o;
	float pctAmbient;
	float4 color = rcDirColor(v.base, pctAmbient); // alpha test and ambient fraction
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = AmbientNormal(v.base.normal, pctAmbient);
	return o;
}

// Greyed-out objects have no alpha test.
PrepassPSOutput psDisabledRCPrepass(VertexOutV v)
{
	PrepassPSOutput o;
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = float4(normalize(v.base.normal), 1);
	return o;
}

PrepassPSOutput psWallRCPrepass(WallVertexOutV v)
{
	PrepassPSOutput o;
	float4 color = psWallRC(v.base); // alpha test only
	o.velocity = VelocityOut(v.currClip, v.prevClip);
	o.normal = float4(normalize(cross(ddy(v.base.modelPos.xyz), ddx(v.base.modelPos.xyz))), 1);
	return o;
}

technique Prepass
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCV();
		PixelShader = compile ps_4_0_level_9_3 psRCPrepass();
#else
		VertexShader = compile vs_3_0 vsRCV();
		PixelShader = compile ps_3_0 psRCPrepass();
#endif;
	}
	pass PassDirectional
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCV();
		PixelShader = compile ps_4_0_level_9_3 psDirRCPrepass();
#else
		VertexShader = compile vs_3_0 vsRCV();
		PixelShader = compile ps_3_0 psDirRCPrepass();
#endif;
	}
}

technique PrepassInstanced
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCInstancedV();
		PixelShader = compile ps_4_0_level_9_3 psRCPrepass();
#else
		VertexShader = compile vs_3_0 vsRCInstancedV();
		PixelShader = compile ps_3_0 psRCPrepass();
#endif;
	}
	pass PassDirectional
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCInstancedV();
		PixelShader = compile ps_4_0_level_9_3 psDirRCPrepass();
#else
		VertexShader = compile vs_3_0 vsRCInstancedV();
		PixelShader = compile ps_3_0 psDirRCPrepass();
#endif;
	}
}

technique PrepassDisabled
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsRCV();
		PixelShader = compile ps_4_0_level_9_3 psDisabledRCPrepass();
#else
		VertexShader = compile vs_3_0 vsRCV();
		PixelShader = compile ps_3_0 psDisabledRCPrepass();
#endif;
	}
}

technique PrepassWall
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0_level_9_3 vsWallRCV();
		PixelShader = compile ps_4_0_level_9_3 psWallRCPrepass();
#else
		VertexShader = compile vs_3_0 vsWallRCV();
		PixelShader = compile ps_3_0 psWallRCPrepass();
#endif;
	}
}
