///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// XeGTAO.fx - a pixel-shader port of Intel's XeGTAO for OpenSO (MonoGame 3.8: no compute shaders, and the
// scene depth comes from the prepass's velocity target rather than a depth buffer).
//
// Ported from XeGTAO.hlsli / XeGTAO.h, https://github.com/GameTechDev/XeGTAO, under the MIT licence below.
//
// Copyright (C) 2016-2021, Intel Corporation
//
// SPDX-License-Identifier: MIT
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of
// the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
// THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
// TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.
//
// XeGTAO is based on GTAO/GTSO "Jimenez et al. / Practical Real-Time Strategies for Accurate Indirect Occlusion",
// https://www.activision.com/cdn/research/Practical_Real_Time_Strategies_for_Accurate_Indirect_Occlusion_NEW%20VERSION_COLOR.pdf
// Implementation: Filip Strugar, Steve Mccalla (Intel).
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
//
// Differences from the reference, all forced by the platform or by this game:
//  - Depth comes from the prepass velocity target: .b = view-space depth / FarPlane (clip.w / 800), fp32 while AO
//    is on. The prefilter multiplies it back to view-space units.
//  - The depth MIP chain is an atlas (MonoGame cannot render into a MIP level): level 0 at (0,0), level L >= 1 at
//    (AtlasBase.x, AtlasBase.y * (1 - 2^(1-L))), each AtlasBase * 2^-L in size. AtlasBase is the AO grid rounded up
//    to a multiple of 16 so every level is exactly half the previous one. Levels 1-4 are built in small separate
//    targets (a target cannot be read while it is drawn to) and copied in.
//  - No GatherRed and no integer maths (shader model 3 / MojoShader): edges are packed and unpacked with float
//    arithmetic into an 8-bit channel, and the 64x64 Hilbert-curve noise is precomputed on the CPU.
//  - Normals are reconstructed from depth (the reference's XE_GTAO_GENERATE_NORMALS_INPLACE path). The prepass
//    normals are smooth vertex normals; on this game's low-polygon meshes they disagree with the depth facets that
//    the horizon search walks, and that disagreement darkens one side of every facet. The reference warns that
//    in-place normals need 32-bit depth, which the velocity target is while AO is on.
//  - The denoiser runs one pixel per shader invocation instead of two per thread, with the same weights.
//  - Bent normals are not computed.
//  - The default constants (XE_GTAO_USE_DEFAULT_CONSTANTS) are baked in, except the radius and the final power,
//    which the game's AO radius and intensity settings drive.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////

#define XE_GTAO_PI                                  3.1415926535897932384626433832795
#define XE_GTAO_PI_HALF                             1.5707963267948966192313216916398
#define XE_GTAO_DEPTH_MIP_LEVELS                    5
#define XE_GTAO_DEFAULT_RADIUS_MULTIPLIER           1.457
#define XE_GTAO_DEFAULT_FALLOFF_RANGE               0.615
#define XE_GTAO_DEFAULT_SAMPLE_DISTRIBUTION_POWER   2.0
#define XE_GTAO_DEFAULT_DEPTH_MIP_SAMPLING_OFFSET   3.30
#define XE_GTAO_OCCLUSION_TERM_SCALE                1.5
// "High" quality preset (the reference default): 3 slices of 3 steps per side.
#define SLICE_COUNT                                 3
#define STEPS_PER_SLICE                             3

float2 ViewportSize;            // AO grid, pixels
float2 ViewportPixelSize;       // 1 / ViewportSize
float2 NDCToViewMul;            // view-space xy / z as an affine function of the screen uv (y down)
float2 NDCToViewAdd;
float2 NDCToViewMul_x_PixelSize;
float  FarPlane;                // velocity .b * FarPlane = view-space depth
float  EffectRadius;            // view-space radius (the game's AO radius setting)
float  FinalValuePower;         // reference default 2.2; scaled by the game's AO intensity setting
float  DenoiseBlurBeta;         // reference: 1.2
float2 NoiseScale;              // ViewportSize / 64, tiles the 64x64 noise
float2 NoiseOffset;             // R2 step for this frame's noise index (0 when the noise is static)
float2 AtlasBase;               // level-0 size in the atlas, the AO grid rounded up to a multiple of 16
float2 AtlasInvSize;            // 1 / atlas size
float2 PrefilterDstPx2;         // prefilter: 2 * the size of the level being written
float2 PrefilterSrcInvPx;       // prefilter: 1 / the size of the level being read

texture velocityTex;
sampler velocitySampler = sampler_state {
    texture = <velocityTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};
texture mipSrcTex;
sampler mipSrcSampler = sampler_state {
    texture = <mipSrcTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};
texture depthAtlasTex;
sampler depthAtlasSampler = sampler_state {
    texture = <depthAtlasTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};
texture noiseTex;
sampler noiseSampler = sampler_state {
    texture = <noiseTex>; AddressU = WRAP; AddressV = WRAP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};
// working AO term: .r = visibility / XE_GTAO_OCCLUSION_TERM_SCALE, .g = packed edges
texture aoTex;
sampler aoSampler = sampler_state {
    texture = <aoTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};
// final AO, read on the output grid (finer than the AO grid when upscaling): bilinear. A separate texture
// parameter from aoTex, so no shader ever reads one texture through two differently-filtered samplers (on GL the
// last sampler state applied to a texture wins).
texture aoFinalTex;
sampler aoFinalSampler = sampler_state {
    texture = <aoFinalTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = LINEAR; MAGFILTER = LINEAR;
};
texture normalTex;
sampler normalSampler = sampler_state {
    texture = <normalTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};
texture colorTex;
sampler colorSampler = sampler_state {
    texture = <colorTex>; AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = LINEAR; MAGFILTER = LINEAR;
};

struct VSIn  { float4 Position : SV_Position0; float2 Coord : TEXCOORD0; };
struct VSOut { float4 Position : SV_Position0; float2 Coord : TEXCOORD0; };

VSOut VS(VSIn input)
{
    VSOut o = (VSOut)0;
    o.Position = input.Position;
    o.Coord = input.Coord;
    o.Coord.y = 1 - o.Coord.y; // the post chain's fullscreen convention: Coord is a texture uv, v down
    return o;
}

// ------------------------------------------------------------------------------------------------ helpers

// Inputs are screen uv (y down) and view-space depth; output is view-space position (x right, y up, z forward),
// the reference's convention (NDCToViewMul.y is negative).
float3 XeGTAO_ComputeViewspacePosition(float2 screenPos, float viewspaceDepth)
{
    float3 ret;
    ret.xy = (NDCToViewMul * screenPos.xy + NDCToViewAdd) * viewspaceDepth;
    ret.z = viewspaceDepth;
    return ret;
}

float4 XeGTAO_CalculateEdges(float centerZ, float leftZ, float rightZ, float topZ, float bottomZ)
{
    float4 edgesLRTB = float4(leftZ, rightZ, topZ, bottomZ) - centerZ;
    float slopeLR = (edgesLRTB.y - edgesLRTB.x) * 0.5;
    float slopeTB = (edgesLRTB.w - edgesLRTB.z) * 0.5;
    float4 edgesLRTBSlopeAdjusted = edgesLRTB + float4(slopeLR, -slopeLR, slopeTB, -slopeTB);
    edgesLRTB = min(abs(edgesLRTB), abs(edgesLRTBSlopeAdjusted));
    return saturate(1.25 - edgesLRTB / (centerZ * 0.011));
}

// 2 bits per edge; the reference's float packing, unchanged
float XeGTAO_PackEdges(float4 edgesLRTB)
{
    edgesLRTB = round(saturate(edgesLRTB) * 2.9);
    return dot(edgesLRTB, float4(64.0 / 255.0, 16.0 / 255.0, 4.0 / 255.0, 1.0 / 255.0));
}

// The reference unpacks with integer shifts; this is the same thing in float arithmetic.
float4 XeGTAO_UnpackEdges(float packedVal)
{
    float v = floor(packedVal * 255.0 + 0.5);
    float4 e;
    e.x = floor(v / 64.0); v -= e.x * 64.0;
    e.y = floor(v / 16.0); v -= e.y * 16.0;
    e.z = floor(v / 4.0);  v -= e.z * 4.0;
    e.w = v;
    return saturate(e / 3.0);
}

float3 XeGTAO_CalculateNormal(float4 edgesLRTB, float3 pixCenterPos, float3 pixLPos, float3 pixRPos, float3 pixTPos, float3 pixBPos)
{
    float4 acceptedNormals = saturate(float4(edgesLRTB.x * edgesLRTB.z, edgesLRTB.z * edgesLRTB.y,
                                             edgesLRTB.y * edgesLRTB.w, edgesLRTB.w * edgesLRTB.x) + 0.01);
    pixLPos = normalize(pixLPos - pixCenterPos);
    pixRPos = normalize(pixRPos - pixCenterPos);
    pixTPos = normalize(pixTPos - pixCenterPos);
    pixBPos = normalize(pixBPos - pixCenterPos);
    float3 pixelNormal = acceptedNormals.x * cross(pixLPos, pixTPos)
                       + acceptedNormals.y * cross(pixTPos, pixRPos)
                       + acceptedNormals.z * cross(pixRPos, pixBPos)
                       + acceptedNormals.w * cross(pixBPos, pixLPos);
    return normalize(pixelNormal);
}

// input [-1, 1], output [0, PI]. The reference's bit-trick square root needs integer maths, so plain sqrt here.
float XeGTAO_FastACos(float inX)
{
    float x = abs(inX);
    float res = -0.156583 * x + XE_GTAO_PI_HALF;
    res *= sqrt(1.0 - x);
    return (inX >= 0) ? res : XE_GTAO_PI - res;
}

// Point read of one atlas level. `level` must be a whole number. The clamp keeps reads inside the part of the
// level that was written (the rest of its rectangle is padding or a neighbouring level).
float SampleDepthLevel(float2 uv, float level)
{
    float scale = exp2(-level);
    float2 size = ViewportSize * scale;
    float2 p = clamp(uv * size, 0.5, max(size - 0.5, 0.5));
    float2 offset = float2(AtlasBase.x * saturate(level), AtlasBase.y * max(0.0, 1.0 - exp2(1.0 - level)));
    return tex2Dlod(depthAtlasSampler, float4((offset + p) * AtlasInvSize, 0, 0)).r;
}

// ------------------------------------------------------------------------------------------------ depth prefilter

float XeGTAO_DepthMIPFilter(float depth0, float depth1, float depth2, float depth3)
{
    float maxDepth = max(max(depth0, depth1), max(depth2, depth3));
    const float depthRangeScaleFactor = 0.75; // found empirically :)
    float effectRadius = depthRangeScaleFactor * EffectRadius * XE_GTAO_DEFAULT_RADIUS_MULTIPLIER;
    float falloffRange = XE_GTAO_DEFAULT_FALLOFF_RANGE * effectRadius;
    float falloffFrom = effectRadius * (1.0 - XE_GTAO_DEFAULT_FALLOFF_RANGE);
    float falloffMul = -1.0 / falloffRange;
    float falloffAdd = falloffFrom / falloffRange + 1.0;
    float weight0 = saturate((maxDepth - depth0) * falloffMul + falloffAdd);
    float weight1 = saturate((maxDepth - depth1) * falloffMul + falloffAdd);
    float weight2 = saturate((maxDepth - depth2) * falloffMul + falloffAdd);
    float weight3 = saturate((maxDepth - depth3) * falloffMul + falloffAdd);
    float weightSum = weight0 + weight1 + weight2 + weight3;
    return (weight0 * depth0 + weight1 * depth1 + weight2 * depth2 + weight3 * depth3) / weightSum;
}

float VelocityDepth(float2 uv) { return tex2Dlod(velocitySampler, float4(uv, 0, 0)).b * FarPlane; }

// MIP 1, straight from the velocity target (level 0 is the velocity target's depth on the AO grid)
float4 PrefilterFromVelocity_PS(VSOut input) : COLOR0
{
    float2 c = input.Coord * PrefilterDstPx2;
    float d0 = VelocityDepth((c + float2(-0.5, -0.5)) * PrefilterSrcInvPx);
    float d1 = VelocityDepth((c + float2( 0.5, -0.5)) * PrefilterSrcInvPx);
    float d2 = VelocityDepth((c + float2(-0.5,  0.5)) * PrefilterSrcInvPx);
    float d3 = VelocityDepth((c + float2( 0.5,  0.5)) * PrefilterSrcInvPx);
    float d = XeGTAO_DepthMIPFilter(d0, d1, d2, d3);
    return float4(d, 0, 0, 1);
}

// MIP 2-4, each from the level above
float4 PrefilterMip_PS(VSOut input) : COLOR0
{
    float2 c = input.Coord * PrefilterDstPx2;
    float d0 = tex2Dlod(mipSrcSampler, float4((c + float2(-0.5, -0.5)) * PrefilterSrcInvPx, 0, 0)).r;
    float d1 = tex2Dlod(mipSrcSampler, float4((c + float2( 0.5, -0.5)) * PrefilterSrcInvPx, 0, 0)).r;
    float d2 = tex2Dlod(mipSrcSampler, float4((c + float2(-0.5,  0.5)) * PrefilterSrcInvPx, 0, 0)).r;
    float d3 = tex2Dlod(mipSrcSampler, float4((c + float2( 0.5,  0.5)) * PrefilterSrcInvPx, 0, 0)).r;
    float d = XeGTAO_DepthMIPFilter(d0, d1, d2, d3);
    return float4(d, 0, 0, 1);
}

// Atlas level 0 (drawn into a viewport the size of the AO grid)
float4 CopyVelocityDepth_PS(VSOut input) : COLOR0
{
    float d = VelocityDepth(input.Coord);
    return float4(d, 0, 0, 1);
}

// Atlas levels 1-4 (each drawn into its own viewport, the same size as the source)
float4 CopyMip_PS(VSOut input) : COLOR0
{
    float d = tex2Dlod(mipSrcSampler, float4(input.Coord, 0, 0)).r;
    return float4(d, 0, 0, 1);
}

// ------------------------------------------------------------------------------------------------ main pass

struct CenterInfo
{
    float  viewspaceZ;
    float4 edgesLRTB;
    float3 normal;
};

CenterInfo ReadCenter(float2 uv)
{
    CenterInfo ci;
    float viewspaceZ = SampleDepthLevel(uv, 0);
    float pixLZ = SampleDepthLevel(uv + float2(-1,  0) * ViewportPixelSize, 0);
    float pixRZ = SampleDepthLevel(uv + float2( 1,  0) * ViewportPixelSize, 0);
    float pixTZ = SampleDepthLevel(uv + float2( 0, -1) * ViewportPixelSize, 0);
    float pixBZ = SampleDepthLevel(uv + float2( 0,  1) * ViewportPixelSize, 0);

    float4 edgesLRTB = XeGTAO_CalculateEdges(viewspaceZ, pixLZ, pixRZ, pixTZ, pixBZ);

    float3 CENTER = XeGTAO_ComputeViewspacePosition(uv, viewspaceZ);
    float3 LEFT   = XeGTAO_ComputeViewspacePosition(uv + float2(-1,  0) * ViewportPixelSize, pixLZ);
    float3 RIGHT  = XeGTAO_ComputeViewspacePosition(uv + float2( 1,  0) * ViewportPixelSize, pixRZ);
    float3 TOP    = XeGTAO_ComputeViewspacePosition(uv + float2( 0, -1) * ViewportPixelSize, pixTZ);
    float3 BOTTOM = XeGTAO_ComputeViewspacePosition(uv + float2( 0,  1) * ViewportPixelSize, pixBZ);
    float3 n = XeGTAO_CalculateNormal(edgesLRTB, CENTER, LEFT, RIGHT, TOP, BOTTOM);
    // Face the viewer whatever the handedness of the projection: the horizon maths assumes it does.
    n = (dot(n, -CENTER) < 0) ? -n : n;

    ci.viewspaceZ = viewspaceZ;
    ci.edgesLRTB = edgesLRTB;
    ci.normal = n;
    return ci;
}

float4 MainPass_PS(VSOut input) : COLOR0
{
    float2 normalizedScreenPos = input.Coord;
    CenterInfo ci = ReadCenter(normalizedScreenPos);
    float3 viewspaceNormal = ci.normal;
    float packedEdges = XeGTAO_PackEdges(ci.edgesLRTB);

    float2 localNoise = frac(tex2Dlod(noiseSampler, float4(normalizedScreenPos * NoiseScale, 0, 0)).xy + NoiseOffset);

    // Move the centre slightly towards the camera to avoid depth imprecision artifacts (fp32 value)
    float viewspaceZ = ci.viewspaceZ * 0.99999;

    float3 pixCenterPos = XeGTAO_ComputeViewspacePosition(normalizedScreenPos, viewspaceZ);
    float3 viewVec = normalize(-pixCenterPos);

    float effectRadius = EffectRadius * XE_GTAO_DEFAULT_RADIUS_MULTIPLIER;
    float falloffRange = XE_GTAO_DEFAULT_FALLOFF_RANGE * effectRadius;
    float falloffFrom = effectRadius * (1.0 - XE_GTAO_DEFAULT_FALLOFF_RANGE);
    float falloffMul = -1.0 / falloffRange;
    float falloffAdd = falloffFrom / falloffRange + 1.0;

    float visibility = 0;

    float noiseSlice = localNoise.x;
    float noiseSample = localNoise.y;

    // if the offset is under approx pixel size, push it out to the minimum distance
    const float pixelTooCloseThreshold = 1.3;
    // approx view-space pixel size at the centre depth
    float2 pixelDirRBViewspaceSizeAtCenterZ = viewspaceZ.xx * NDCToViewMul_x_PixelSize;
    float screenspaceRadius = effectRadius / pixelDirRBViewspaceSizeAtCenterZ.x;

    // fade out for small screen radii
    visibility += saturate((10 - screenspaceRadius) / 100) * 0.5;

    // the min distance to start sampling from, so the centre pixel is never sampled
    float minS = pixelTooCloseThreshold / screenspaceRadius;

    [loop]
    for (int sliceI = 0; sliceI < SLICE_COUNT; sliceI++)
    {
        float slice = sliceI;
        float sliceK = (slice + noiseSlice) / SLICE_COUNT;
        float phi = sliceK * XE_GTAO_PI;
        float cosPhi = cos(phi);
        float sinPhi = sin(phi);
        float2 omega = float2(cosPhi, -sinPhi) * screenspaceRadius;

        float3 directionVec = float3(cosPhi, sinPhi, 0);
        float3 orthoDirectionVec = directionVec - (dot(directionVec, viewVec) * viewVec);
        float3 axisVec = normalize(cross(orthoDirectionVec, viewVec));
        float3 projectedNormalVec = viewspaceNormal - axisVec * dot(viewspaceNormal, axisVec);
        float signNorm = sign(dot(orthoDirectionVec, projectedNormalVec));
        float projectedNormalVecLength = length(projectedNormalVec);
        float cosNorm = saturate(dot(projectedNormalVec, viewVec) / projectedNormalVecLength);
        float n = signNorm * XeGTAO_FastACos(cosNorm);

        // lower weight target (under the horizon)
        float lowHorizonCos0 = cos(n + XE_GTAO_PI_HALF);
        float lowHorizonCos1 = cos(n - XE_GTAO_PI_HALF);
        float horizonCos0 = lowHorizonCos0;
        float horizonCos1 = lowHorizonCos1;

        [unroll]
        for (int stepI = 0; stepI < STEPS_PER_SLICE; stepI++)
        {
            float stepF = stepI;
            // R1 sequence
            float stepBaseNoise = (slice + stepF * STEPS_PER_SLICE) * 0.6180339887498948482;
            float stepNoise = frac(noiseSample + stepBaseNoise);
            float s = (stepF + stepNoise) / STEPS_PER_SLICE;
            s = s * s; // pow(s, XE_GTAO_DEFAULT_SAMPLE_DISTRIBUTION_POWER), which is 2
            s += minS;

            float2 sampleOffset = s * omega;
            float sampleOffsetLength = length(sampleOffset);
            // The reference picks the MIP with a point MIP filter; round to the nearest level the same way
            float mipLevel = round(clamp(log2(sampleOffsetLength) - XE_GTAO_DEFAULT_DEPTH_MIP_SAMPLING_OFFSET, 0, XE_GTAO_DEPTH_MIP_LEVELS - 1));

            // snap to pixel centre
            sampleOffset = round(sampleOffset) * ViewportPixelSize;

            float2 sampleScreenPos0 = normalizedScreenPos + sampleOffset;
            float SZ0 = SampleDepthLevel(sampleScreenPos0, mipLevel);
            float3 samplePos0 = XeGTAO_ComputeViewspacePosition(sampleScreenPos0, SZ0);

            float2 sampleScreenPos1 = normalizedScreenPos - sampleOffset;
            float SZ1 = SampleDepthLevel(sampleScreenPos1, mipLevel);
            float3 samplePos1 = XeGTAO_ComputeViewspacePosition(sampleScreenPos1, SZ1);

            float3 sampleDelta0 = samplePos0 - pixCenterPos;
            float3 sampleDelta1 = samplePos1 - pixCenterPos;
            float sampleDist0 = length(sampleDelta0);
            float sampleDist1 = length(sampleDelta1);

            float3 sampleHorizonVec0 = sampleDelta0 / sampleDist0;
            float3 sampleHorizonVec1 = sampleDelta1 / sampleDist1;

            // samples out of the radius are discarded, with the falloff range for a smooth transition
            float weight0 = saturate(sampleDist0 * falloffMul + falloffAdd);
            float weight1 = saturate(sampleDist1 * falloffMul + falloffAdd);

            float shc0 = dot(sampleHorizonVec0, viewVec);
            float shc1 = dot(sampleHorizonVec1, viewVec);

            shc0 = lerp(lowHorizonCos0, shc0, weight0);
            shc1 = lerp(lowHorizonCos1, shc1, weight1);

            horizonCos0 = max(horizonCos0, shc0);
            horizonCos1 = max(horizonCos1, shc1);
        }

        // the reference's fudge against slight overdarkening on high slopes
        projectedNormalVecLength = lerp(projectedNormalVecLength, 1, 0.05);

        float h0 = -XeGTAO_FastACos(horizonCos1);
        float h1 = XeGTAO_FastACos(horizonCos0);
        float sinN = sin(n);
        float iarc0 = (cosNorm + 2 * h0 * sinN - cos(2 * h0 - n)) / 4;
        float iarc1 = (cosNorm + 2 * h1 * sinN - cos(2 * h1 - n)) / 4;
        visibility += projectedNormalVecLength * (iarc0 + iarc1);
    }
    visibility /= SLICE_COUNT;
    visibility = pow(max(visibility, 0.0), FinalValuePower);
    visibility = max(0.03, visibility); // disallow total occlusion

    return float4(saturate(visibility / XE_GTAO_OCCLUSION_TERM_SCALE), packedEdges, 0, 1);
}

// ------------------------------------------------------------------------------------------------ denoise

float4 Denoise(float2 uv, float blurAmount, float outputScale)
{
    const float diagWeight = 0.85 * 0.5;
    float2 px = ViewportPixelSize;

    float4 tC  = tex2D(aoSampler, uv);
    float4 tL  = tex2D(aoSampler, uv + float2(-1,  0) * px);
    float4 tR  = tex2D(aoSampler, uv + float2( 1,  0) * px);
    float4 tT  = tex2D(aoSampler, uv + float2( 0, -1) * px);
    float4 tB  = tex2D(aoSampler, uv + float2( 0,  1) * px);
    float4 tTL = tex2D(aoSampler, uv + float2(-1, -1) * px);
    float4 tTR = tex2D(aoSampler, uv + float2( 1, -1) * px);
    float4 tBL = tex2D(aoSampler, uv + float2(-1,  1) * px);
    float4 tBR = tex2D(aoSampler, uv + float2( 1,  1) * px);

    float4 edgesC_LRTB = XeGTAO_UnpackEdges(tC.g);
    float4 edgesL_LRTB = XeGTAO_UnpackEdges(tL.g);
    float4 edgesR_LRTB = XeGTAO_UnpackEdges(tR.g);
    float4 edgesT_LRTB = XeGTAO_UnpackEdges(tT.g);
    float4 edgesB_LRTB = XeGTAO_UnpackEdges(tB.g);

    // enforce symmetric edges
    edgesC_LRTB *= float4(edgesL_LRTB.y, edgesR_LRTB.x, edgesT_LRTB.w, edgesB_LRTB.z);

    // allow a small amount of AO leaking from neighbours if there are 3 or 4 edges
    const float leak_threshold = 2.5;
    const float leak_strength = 0.5;
    float edginess = (saturate(4.0 - leak_threshold - dot(edgesC_LRTB, float4(1, 1, 1, 1))) / (4 - leak_threshold)) * leak_strength;
    edgesC_LRTB = saturate(edgesC_LRTB + edginess);

    float weightTL = diagWeight * (edgesC_LRTB.x * edgesL_LRTB.z + edgesC_LRTB.z * edgesT_LRTB.x);
    float weightTR = diagWeight * (edgesC_LRTB.z * edgesT_LRTB.y + edgesC_LRTB.y * edgesR_LRTB.z);
    float weightBL = diagWeight * (edgesC_LRTB.w * edgesB_LRTB.x + edgesC_LRTB.x * edgesL_LRTB.w);
    float weightBR = diagWeight * (edgesC_LRTB.y * edgesR_LRTB.w + edgesC_LRTB.w * edgesB_LRTB.y);

    float sumWeight = blurAmount;
    float sum = tC.r * sumWeight;
    sum += tL.r * edgesC_LRTB.x;  sumWeight += edgesC_LRTB.x;
    sum += tR.r * edgesC_LRTB.y;  sumWeight += edgesC_LRTB.y;
    sum += tT.r * edgesC_LRTB.z;  sumWeight += edgesC_LRTB.z;
    sum += tB.r * edgesC_LRTB.w;  sumWeight += edgesC_LRTB.w;
    sum += tTL.r * weightTL;      sumWeight += weightTL;
    sum += tTR.r * weightTR;      sumWeight += weightTR;
    sum += tBL.r * weightBL;      sumWeight += weightBL;
    sum += tBR.r * weightBR;      sumWeight += weightBR;

    float ao = sum / sumWeight;
    // edges ride along for a following denoise pass
    return float4(saturate(ao * outputScale), tC.g, 0, 1);
}

// intermediate passes blur harder (beta / 5) and keep the working scale
float4 DenoisePass_PS(VSOut input) : COLOR0 { return Denoise(input.Coord, DenoiseBlurBeta / 5.0, 1.0); }
// the last pass applies the occlusion term scale
float4 DenoiseFinal_PS(VSOut input) : COLOR0 { return Denoise(input.Coord, DenoiseBlurBeta, XE_GTAO_OCCLUSION_TERM_SCALE); }

// ------------------------------------------------------------------------------------------------ composite

// AO darkens ambient light fully and directly-lit light only by DIRECT_AO. The prepass normal's length carries the
// pixel's ambient fraction (VelocityCommon.fxh, AmbientNormal); alpha 0 means no prepass geometry here.
#define DIRECT_AO 0.25
float4 Composite_PS(VSOut input) : COLOR0
{
    float3 c = tex2D(colorSampler, input.Coord).rgb;
    float ao = tex2D(aoFinalSampler, input.Coord).r;
    float4 n = tex2D(normalSampler, input.Coord);
    float ambientFrac = saturate(length(n.rgb) * 2.0 - 1.0);
    float strength = lerp(DIRECT_AO, 1.0, ambientFrac) * step(0.5, n.a);
    ao = lerp(1.0, ao, strength);
    return float4(c * ao, 1.0);
}

// ------------------------------------------------------------------------------------------------ debug views

float4 DebugAO_PS(VSOut input) : COLOR0
{
    float ao = tex2D(aoFinalSampler, input.Coord).r;
    return float4(ao, ao, ao, 1.0);
}

// the reconstructed view-space normal the horizon search uses
float4 DebugNormal_PS(VSOut input) : COLOR0
{
    CenterInfo ci = ReadCenter(input.Coord);
    return float4(ci.normal * 0.5 + 0.5, 1.0);
}

// the depth the AO reads (atlas level 0), scaled for visibility
float4 DebugDepth_PS(VSOut input) : COLOR0
{
    float z = SampleDepthLevel(input.Coord, 0); // held in a local: fxc has failed on nested call results here
    float d = saturate(z / FarPlane * 3.0);
    return float4(d, d, d, 1.0);
}

#if SM4
#define VSP vs_4_0
#define PSP ps_4_0
#else
#define VSP vs_3_0
#define PSP ps_3_0
#endif

technique PrefilterFromVelocity { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP PrefilterFromVelocity_PS(); } }
technique PrefilterMip          { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP PrefilterMip_PS(); } }
technique CopyVelocityDepth     { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP CopyVelocityDepth_PS(); } }
technique CopyMip               { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP CopyMip_PS(); } }
technique MainPass              { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP MainPass_PS(); } }
technique DenoisePass           { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP DenoisePass_PS(); } }
technique DenoiseFinal          { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP DenoiseFinal_PS(); } }
technique Composite             { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP Composite_PS(); } }
technique DebugAO               { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP DebugAO_PS(); } }
technique DebugNormal           { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP DebugNormal_PS(); } }
technique DebugDepth            { pass P { VertexShader = compile VSP VS(); PixelShader = compile PSP DebugDepth_PS(); } }
