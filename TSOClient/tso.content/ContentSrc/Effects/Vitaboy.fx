#include "LightingCommon.fx"
#include "VelocityCommon.fxh"

float4x4 World;
float4x4 View;
float4x4 Projection;

// Velocity-technique matrices. The previous-frame bones live in the SAME array as the current ones
// (SkelBindings below, entries PREV_BONES..): 100 matrices exceed the level_9 256-vec4 constant limit, so
// all techniques compile at plain vs_4_0/ps_4_0 on DX (the device already requires HiDef).
float4x4 ViewProjection;
float4x4 PreviousViewProjection;
float4x4 PreviousWorld;

float ObjectID;
float4 AmbientLight;
// OpenSO: [0, 50) = current pose, [50, 100) = previous pose (velocity techniques only; Avatar.DrawGeometry
// uploads both). ONE array on purpose: with two relatively-indexed arrays, the OpenGL (MojoShader) build
// packs them in the opposite order to the slots MGFX uploads them to, so the GL Sim was drawn with the
// previous pose and its bone-animation velocity came out reversed (the Mac-only Sim smear).
#define PREV_BONES 50
float4x4 SkelBindings[100];
bool SoftwareDepth;
bool depthOutMode;

// OpenSO: negative LOD bias under temporal AA at render scale < 1 (PPXDepthEngine.TAAMipBias, 0 otherwise),
// like the world's shaders. Avatar textures now carry mips, so a Sim is no longer sampled at full-size
// texels on a few pixels: that aliased under the jitter, and in motion the resolve smeared it.
float MipBias;
#define SAMPLE_MESH(uv) tex2Dbias(TexSampler, float4((uv), 0, MipBias))

Texture MeshTex;
sampler TexSampler = sampler_state {
	texture = <MeshTex> ;
	MinFilter = Linear;
	MagFilter = Linear;
	MipFilter = Linear;
	AddressU = Wrap;
	AddressV = Wrap;
};

texture depthMap : Diffuse;
sampler depthMapSampler = sampler_state {
    texture = <depthMap>;
    AddressU = CLAMP; AddressV = CLAMP; AddressW = CLAMP;
    MIPFILTER = POINT; MINFILTER = POINT; MAGFILTER = POINT;
};

struct VitaVertexIn
{
    float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
	float3 bvPosition : TEXCOORD1;
	float3 params : TEXCOORD2;
    float3 normal : NORMAL0;
};

struct FSOMVertexIn
{
	float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
	float3 normal : TEXCOORD1;
};

struct VitaVertexOut
{
    float4 position : SV_Position0;
	float2 texCoord : TEXCOORD0;
    float4 screenPos : TEXCOORD1;
	float3 normal : TEXCOORD2;
	float4 modelPos : TEXCOORD3;
};

//head object parameters
float HOToonSpecThresh;
float3 HOToonSpecColor;
float3 HOCameraPosition;

float4 packObjID(float d) {
    float4 enc = float4(1.0, 255.0, 65025.0, 0.0) * d;
    enc = frac(enc);
    enc -= enc.yzww * float4(1.0 / 255.0, 1.0 / 255.0, 1.0 / 255.0, 0.0);
    enc.a = 1;

    return enc; //float4(byteFloor(d%1.0), byteFloor((d*256.0) % 1.0), byteFloor((d*65536.0) % 1.0), 1); //most sig in r, least in b
}

float unpackDepth(float4 d) {
    return dot(d, float4(1.0, 1 / 255.0, 1 / 65025.0, 0)); //d.r + (d.g / 256.0) + (d.b / 65536.0);
}

// Skinned position in model space; base 0 = current pose, PREV_BONES = previous frame's.
// A macro, not a function: passing a bone array by value is not something to trust the compiler with.
#define SKIN_POSITION(v, base) ((1.0-v.params.z) * mul(v.position, SkelBindings[(base) + int(v.params.x)]) + v.params.z * mul(float4(v.bvPosition, 1.0), SkelBindings[(base) + int(v.params.y)]))

VitaVertexOut vsVitaboyCore(VitaVertexIn v, float4x4 viewProj) {
    VitaVertexOut result;
    float4 position = SKIN_POSITION(v, 0);
    result.texCoord = v.texCoord;

	float3 normal = mul(v.normal, (float3x3)SkelBindings[int(v.params.x)]);

	float4 wPos = mul(position, World);
    float4 finalPos = mul(wPos, viewProj);
    result.position = finalPos;
	result.modelPos = wPos;
	result.normal = mul(normal, (float3x3)World);
    result.screenPos = float4(finalPos.xy*float2(0.5, -0.5) + float2(0.5, 0.5), finalPos.zw);

    return result;
}

VitaVertexOut vsVitaboy(VitaVertexIn v) {
    return vsVitaboyCore(v, mul(View, Projection));
}


VitaVertexOut vsHeadObject(FSOMVertexIn v) {
	VitaVertexOut result;
	//float4 position = mul(v.position, HOWorld) + float4(mul(float4(0, 0, 0, 1), SkelBindings[int(HOBone)]).xyz, 0);
	result.texCoord = v.texCoord;

	float4 wPos = mul(v.position, World);
	float4 finalPos = mul(wPos, mul(View, Projection));
	result.position = finalPos;
	result.modelPos = wPos;
	result.normal = mul(v.normal, (float3x3)(World));
	result.screenPos = float4(finalPos.xy*float2(0.5, -0.5) + float2(0.5, 0.5), finalPos.zw);

	return result;
}

float4 aaTex(VitaVertexOut v) {
#if SIMPLE
	return SAMPLE_MESH(v.texCoord);
#else
	float2 texDDX = ddx(v.texCoord);
	float2 texDDY = ddy(v.texCoord);
	float4 color = float4(0, 0, 0, 0);

	for (int x = -1; x < 2; x++)
	{
		for (int y = -1; y < 2; y++)
		{
			float2 texCoord = v.texCoord + (texDDX * x / 3) + (texDDY * y / 3);
			color += SAMPLE_MESH(texCoord);
		}
	}
	color /= 9;
	return color;
#endif
}


float4 psVitaboy(VitaVertexOut v) : COLOR0
{
    float depth = v.screenPos.z / v.screenPos.w;
    if (depthOutMode == true) {
        return packObjID(depth);
    }
    else {
#if SIMPLE
        //SOFTWARE DEPTH
        if (SoftwareDepth == true && depthOutMode == false && unpackDepth(tex2D(depthMapSampler, v.screenPos.xy)) < depth) discard;
#endif
		float4 color = aaTex(v)*AmbientLight; 
		color.rgb *= pow((dot(normalize(v.normal), float3(0, 1, 0)) + 1) / 2, 0.5)*0.5 + 0.5f;
        return color;
    }
}



float4 psVitaboyNoSSAA(VitaVertexOut v) : COLOR0
{
	float depth = v.screenPos.z / v.screenPos.w;
	if (depthOutMode == true) {
		return packObjID(depth);
	}
	else {
#if SIMPLE
		//SOFTWARE DEPTH
		if (SoftwareDepth == true && depthOutMode == false && unpackDepth(tex2D(depthMapSampler, v.screenPos.xy)) < depth) discard;
#endif
		float4 color = SAMPLE_MESH(v.texCoord) * AmbientLight;
		color.rgb *= pow((dot(normalize(v.normal), float3(0, 1, 0)) + 1) / 2, 0.5)*0.5 + 0.5f;
		return color;
	}
}

float4 psVitaboyAdv(VitaVertexOut v) : COLOR0
{
	float depth = v.screenPos.z / v.screenPos.w;
	if (depthOutMode == true) {
		return packObjID(depth);
	}
	else {
#if SIMPLE
		//SOFTWARE DEPTH
		if (SoftwareDepth == true && depthOutMode == false && unpackDepth(tex2D(depthMapSampler, v.screenPos.xy)) < depth) discard;
#endif
		float4 color = gammaMul(aaTex(v), lightProcess(v.modelPos) * AmbientLight);
		color.rgb *= pow((dot(normalize(v.normal), float3(0, 1, 0)) + 1) / 2, 0.5)*0.5 + 0.5f;
		return color;
	}
}

// pctAmbient: fraction of the light here that is non-directional (the velocity technique hands it to AO).
float4 vitaboyDirColor(VitaVertexOut v, out float pctAmbient)
{
	pctAmbient = 1;
	float depth = v.screenPos.z / v.screenPos.w;
	if (depthOutMode == true) {
		return packObjID(depth);
	}
	else {
	#if SIMPLE
		//SOFTWARE DEPTH
		if (SoftwareDepth == true && depthOutMode == false && unpackDepth(tex2D(depthMapSampler, v.screenPos.xy)) < depth) discard;
	#endif
		float4 color = gammaMul(aaTex(v), lightProcessDirectionAmbient(v.modelPos, normalize(v.normal), int(Level), pctAmbient) * AmbientLight);
		return color;
	}
}

float4 psVitaboyDir(VitaVertexOut v) : COLOR0
{
	float pctAmbient;
	return vitaboyDirColor(v, pctAmbient);
}

float4 psObjID(VitaVertexOut v) : COLOR0
{
    return packObjID(ObjectID);
}

float4 psHeadObject(VitaVertexOut v) : COLOR0
{
	float depth = v.screenPos.z / v.screenPos.w;
	if (depthOutMode == true) {
		return packObjID(depth);
	}
	else {
	#if SIMPLE
		//SOFTWARE DEPTH
		if (SoftwareDepth == true && depthOutMode == false && unpackDepth(tex2D(depthMapSampler, v.screenPos.xy)) < depth) discard;
	#endif
		float4 color = SAMPLE_MESH(v.texCoord)*AmbientLight;
		//specular component

		float4 inPosition = v.modelPos;
		float3 normal = normalize(v.normal);
		float level = Level;

		float2 orig = inPosition.x;
		inPosition.xyz *= WorldToLightFactor;
		inPosition.xz += LightOffset;

		inPosition.xz += 1 / MapLayout * floor(float2(level % MapLayout.x, level / MapLayout.x));
		float4 direction = tex2D(advDirectionSampler, inPosition.xz);
		float3 light = normalize(direction.xyz);

		float3 r = normalize(2 * dot(light, normal) * normal - light);
		float3 ve = normalize(v.modelPos.xyz - HOCameraPosition);

		float dotProduct = dot(r, ve);
		color.rgb += (saturate((dotProduct-HOToonSpecThresh)*50) + dotProduct * 0.15) * HOToonSpecColor;
		return color;
	}
}

technique NoSSAA
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboy();
        PixelShader = compile ps_4_0 psVitaboyNoSSAA();
#else
        VertexShader = compile vs_3_0 vsVitaboy();
        PixelShader = compile ps_3_0 psVitaboyNoSSAA();
#endif;
    }
}

technique ObjIDMode
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboy();
        PixelShader = compile ps_4_0 psObjID();
#else
        VertexShader = compile vs_3_0 vsVitaboy();
        PixelShader = compile ps_3_0 psObjID();
#endif;
    }
}


technique AdvancedLighting
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0 vsVitaboy();
		PixelShader = compile ps_4_0 psVitaboyAdv();
#else
		VertexShader = compile vs_3_0 vsVitaboy();
		PixelShader = compile ps_3_0 psVitaboyAdv();
#endif;
	}
}

technique SSAA
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0 vsVitaboy();
		PixelShader = compile ps_4_0 psVitaboy();
#else
		VertexShader = compile vs_3_0 vsVitaboy();
		PixelShader = compile ps_3_0 psVitaboy();
#endif;
	}
}

//additional technique for basic shadowing

float FloorHeight;
float2 LightPosition;

struct ShadVertexIn
{
	float4 position : SV_Position0;
	float bone : TEXCOORD0;
};

struct ShadVertexOut
{
	float4 position : SV_Position0;
	float factor : TEXCOORD0;
	float4 ellipseVec : TEXCOORD1;
	float4 ellipseBasePos : TEXCOORD2;
	float4 screenPos : TEXCOORD3;
};

ShadVertexOut vsShadow(ShadVertexIn v) {
	ShadVertexOut result;
	float4 position = mul(float4(0,0,0,1), SkelBindings[int(v.bone)]);
	result.factor = max(1-abs(position.y-0.030)*0.75, 0);
	position.y = 0.01;

	float4 wPos = mul(position, World);
	float2 eCtr = wPos.xz;

	//calculate the ellipse dimensions
	float eSize = 0.45;
	float myHeight = 1.875;
	float lightHeight = 9;
	float2 elVec = (eCtr - LightPosition);
	float height = length(elVec) * myHeight / (lightHeight - myHeight);
	if (result.factor == 0) height = 0;
	elVec = normalize(elVec);
	float2 largeDim = (eSize + height) * elVec;
	float2 smallDim = float2(largeDim.y, -largeDim.x);
	smallDim = normalize(smallDim);
	smallDim *= eSize;
	//end ellipse calculations

	result.ellipseBasePos.xy = eCtr; //center of ellipse
	//wPos.y = FloorHeight;
	wPos += float4(v.position.xyz, 0)*(eSize + height*2);
	float4 finalPos = mul(wPos, mul(View, Projection));
	result.ellipseBasePos.zw = wPos.xz; //world position of fragment
	result.position = finalPos;

	result.ellipseVec.xy = smallDim;
	result.ellipseVec.zw = largeDim;

	result.screenPos = float4(finalPos.xy*float2(0.5, -0.5) + float2(0.5, 0.5), finalPos.zw);

	return result;
}

float EllipseMultiplier(float2 ellipseVec1, float2 ellipseVec2, float2 ellipsePos, float2 basePos) {
	//ellipse vec 2 is the long one ;)

	float2 relPos = basePos - ellipsePos;
	float smallLength = length(ellipseVec1);
	float sL2 = smallLength*smallLength;
	float largeLength = length(ellipseVec2);

	float smallDot = dot(relPos, ellipseVec1) / sL2;
	float largeDot = dot(relPos, ellipseVec2) / largeLength;

	if (largeDot < 0) {
		largeDot /= smallLength;
	}
	else {
		largeDot /= largeLength;
	}

	return 1 - clamp(length(float2(smallDot, largeDot)), 0, 1);
}


float4 psShadow(ShadVertexOut v) : COLOR0
{
	if (v.factor == 0) discard;
	float depth = v.screenPos.z / v.screenPos.w;

	if (SoftwareDepth == true && depthOutMode == false && unpackDepth(tex2D(depthMapSampler, v.screenPos.xy)) < depth) discard;


	float light = clamp(1.0 - distance(v.ellipseBasePos.zw, LightPosition) / 30, 0.0, 1.0);
	light = pow(light, 2);

	float shadowStrength = EllipseMultiplier(v.ellipseVec.xy, v.ellipseVec.zw, v.ellipseBasePos.xy, v.ellipseBasePos.zw)*0.4f*v.factor;
	if (shadowStrength == 0) discard;
	//if (depth > -100) shadowStrength = 1;
	return float4(0,0,0,shadowStrength*light);
}

technique ShadowTech
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0 vsShadow();
		PixelShader = compile ps_4_0 psShadow();
#else
		VertexShader = compile vs_3_0 vsShadow();
		PixelShader = compile ps_3_0 psShadow();
#endif;
	}
}

technique AdvancedLightingDirection
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0 vsVitaboy();
		PixelShader = compile ps_4_0 psVitaboyDir();
#else
		VertexShader = compile vs_3_0 vsVitaboy();
		PixelShader = compile ps_3_0 psVitaboyDir();
#endif;
	}
}


technique HeadObject
{
	pass Pass1
	{
#if SM4
		VertexShader = compile vs_4_0 vsHeadObject();
		PixelShader = compile ps_4_0 psHeadObject();
#else
		VertexShader = compile vs_3_0 vsHeadObject();
		PixelShader = compile ps_3_0 psHeadObject();
#endif;
	}
}

// ---------------------------------------------------------------------------- DrawWithVelocity
// Velocity-writing techniques: the stock shaders above plus velocity and normal outputs (see
// VelocityCommon.fxh). Must stay last and in this order — WorldEntities.DrawAvatars selects them by
// literal technique index (originals keep 0..6).
struct VitaVertexOutV
{
    VitaVertexOut base;
    float4 currClip : TEXCOORD4;
    float4 prevClip : TEXCOORD5;
};

VitaVertexOutV vsVitaboyV(VitaVertexIn v)
{
    VitaVertexOutV result;
    result.base = vsVitaboyCore(v, ViewProjection);
    result.currClip = result.base.position;
    // Previous-frame skinned position (SkelBindings[PREV_BONES..]), so bone animation contributes velocity.
    float4 prevWPos = mul(SKIN_POSITION(v, PREV_BONES), PreviousWorld);
    result.prevClip = mul(prevWPos, PreviousViewProjection);
    return result;
}

VelocityPSOutput vitaboyVelocityOut(VitaVertexOutV v, float4 color, float ambientFraction)
{
    // Fringe texels (alpha~0) must not stamp velocity or depth: the colour blend leaves them
    // invisible, but the velocity write is opaque.
    if (color.a < 0.01) discard;
    VelocityPSOutput o;
    o.color = color;
    o.velocity = VelocityOut(v.currClip, v.prevClip);
    o.normal = AmbientNormal(v.base.normal, ambientFraction);
    return o;
}

VelocityPSOutput psVitaboyV(VitaVertexOutV v)
{
    return vitaboyVelocityOut(v, psVitaboyAdv(v.base), 1);
}

VelocityPSOutput psVitaboyDirV(VitaVertexOutV v)
{
    float pctAmbient;
    float4 color = vitaboyDirColor(v.base, pctAmbient);
    return vitaboyVelocityOut(v, color, pctAmbient);
}

// With advanced lighting off the lightmap is not maintained, so this uses the flat stock shader.
VelocityPSOutput psVitaboyNoSSAAV(VitaVertexOutV v)
{
    return vitaboyVelocityOut(v, psVitaboyNoSSAA(v.base), 1);
}

technique DrawWithVelocity
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboyV();
        PixelShader = compile ps_4_0 psVitaboyV();
#else
        VertexShader = compile vs_3_0 vsVitaboyV();
        PixelShader = compile ps_3_0 psVitaboyV();
#endif;
    }
}

technique DrawWithVelocityDirection
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboyV();
        PixelShader = compile ps_4_0 psVitaboyDirV();
#else
        VertexShader = compile vs_3_0 vsVitaboyV();
        PixelShader = compile ps_3_0 psVitaboyDirV();
#endif;
    }
}

technique DrawWithVelocityFlat
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboyV();
        PixelShader = compile ps_4_0 psVitaboyNoSSAAV();
#else
        VertexShader = compile vs_3_0 vsVitaboyV();
        PixelShader = compile ps_3_0 psVitaboyNoSSAAV();
#endif;
    }
}

// ---------------------------------------------------------------------------- pass-safe extras
// Shadows and head objects draw while the velocity targets are bound (between avatars), so they need
// three outputs too. Appended last: the techniques above are selected by index, these two by name.

// The shadow only darkens colour. Alpha 0 on the other two outputs leaves velocity and normal as
// they were under the shadow's alpha blend.
VelocityPSOutput psShadowV(ShadVertexOut v)
{
    VelocityPSOutput o;
    float4 color = psShadow(v);
    o.color = color;
    o.velocity = float4(0, 0, 0, 0);
    o.normal = float4(0, 0, 0, 0);
    return o;
}

technique ShadowWithVelocity
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsShadow();
        PixelShader = compile ps_4_0 psShadowV();
#else
        VertexShader = compile vs_3_0 vsShadow();
        PixelShader = compile ps_3_0 psShadowV();
#endif;
    }
}

// Head objects get camera motion only: their own previous transform is not tracked.
VitaVertexOutV vsHeadObjectV(FSOMVertexIn v)
{
    VitaVertexOutV result;
    result.base = vsHeadObject(v);
    result.currClip = result.base.position;
    result.prevClip = mul(result.base.modelPos, PreviousViewProjection);
    return result;
}

VelocityPSOutput psHeadObjectV(VitaVertexOutV v)
{
    float4 color = psHeadObject(v.base);
    return vitaboyVelocityOut(v, color, 1);
}

technique HeadObjectWithVelocity
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsHeadObjectV();
        PixelShader = compile ps_4_0 psHeadObjectV();
#else
        VertexShader = compile vs_3_0 vsHeadObjectV();
        PixelShader = compile ps_3_0 psHeadObjectV();
#endif;
    }
}

// ---------------------------------------------------------------------------- Prepass
// See VelocityCommon.fxh. Selected by name.
PrepassPSOutput vitaboyPrepassOut(VitaVertexOutV v, float4 color, float ambientFraction)
{
    if (color.a < 0.01) discard;
    PrepassPSOutput o;
    o.velocity = VelocityOut(v.currClip, v.prevClip);
    o.normal = AmbientNormal(v.base.normal, ambientFraction);
    return o;
}

PrepassPSOutput psVitaboyPrepass(VitaVertexOutV v)
{
    float4 color = psVitaboyAdv(v.base);
    return vitaboyPrepassOut(v, color, 1);
}

PrepassPSOutput psVitaboyDirPrepass(VitaVertexOutV v)
{
    float pctAmbient;
    float4 color = vitaboyDirColor(v.base, pctAmbient);
    return vitaboyPrepassOut(v, color, pctAmbient);
}

PrepassPSOutput psVitaboyFlatPrepass(VitaVertexOutV v)
{
    float4 color = psVitaboyNoSSAA(v.base);
    return vitaboyPrepassOut(v, color, 1);
}

PrepassPSOutput psHeadObjectPrepass(VitaVertexOutV v)
{
    float4 color = psHeadObject(v.base);
    return vitaboyPrepassOut(v, color, 1);
}

technique Prepass
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboyV();
        PixelShader = compile ps_4_0 psVitaboyPrepass();
#else
        VertexShader = compile vs_3_0 vsVitaboyV();
        PixelShader = compile ps_3_0 psVitaboyPrepass();
#endif;
    }
}

technique PrepassDirection
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboyV();
        PixelShader = compile ps_4_0 psVitaboyDirPrepass();
#else
        VertexShader = compile vs_3_0 vsVitaboyV();
        PixelShader = compile ps_3_0 psVitaboyDirPrepass();
#endif;
    }
}

technique PrepassFlat
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsVitaboyV();
        PixelShader = compile ps_4_0 psVitaboyFlatPrepass();
#else
        VertexShader = compile vs_3_0 vsVitaboyV();
        PixelShader = compile ps_3_0 psVitaboyFlatPrepass();
#endif;
    }
}

technique PrepassHeadObject
{
    pass Pass1
    {
#if SM4
        VertexShader = compile vs_4_0 vsHeadObjectV();
        PixelShader = compile ps_4_0 psHeadObjectPrepass();
#else
        VertexShader = compile vs_3_0 vsHeadObjectV();
        PixelShader = compile ps_3_0 psHeadObjectPrepass();
#endif;
    }
}
