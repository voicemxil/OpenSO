// VISTA v3: lean two-pass analytical temporal upscaler & anti-aliasing core.
// OpenSO copy of Prism-Reconstruction-Lab PrismLab/shaders/vista3.hlsl @ 0c6417fb. Local changes are
// marked "OpenSO:": still-surface disocclusion for slow movers at high frame rates (PrepCS), and, under
// VISTA3_OPENSO, reading the engine's own targets directly (gamma RGBA8 colour + velocity MRT) and
// writing gamma RGBA8 output, instead of separate adapter passes. Without the define it is upstream's I/O.
//
// Pass 1 — PrepCS (render resolution, 8x8 TG, 12x12 LDS = 6.19 KiB, single barrier):
//   * Converts linear HDR to soft-knee accumulation space (K = 4) and exact [0, 1)
//     Reinhard tonemapped YCoCg (zero HDR saturation overflow).
//   * Packs PrevObs/NextObs (RG32_UINT): FP32 reverse-Z depth + 4-bit 2-hit scrollMem
//     + 8-bit area-scaled mixMem + 12-bit decaying contrastPeak + valid bit + 7-bit log2 speed.
//   * Evaluates reprojected history ONCE per render cell at the exact jittered sample
//     position with a coplanar 5-tap center+diagonal kernel, interior-cell-guarded edge/
//     layer/global flash detectors (headlights, flashes, Day<->Night), 2-hit planar-quad
//     animated-screen detector (scrolling tickers & video screens), and solid-foreground-
//     guarded static thin depth mixture detection.
//
// Pass 2 — ResolveCS (display resolution, 8x8 TG, compact 14x14 LDS < 8 KiB):
//   * Stages render color/depth, velocity, and PrepEvidence into compact LDS.
//   * Single-pass separable 3x3 moments + 1D YCoCg ridge detection and separable 3x3 splat.
//   * Reprojects 1x RGBA16F history with sharpened 5-tap Catmull-Rom (c = 0.65) +
//     zero-extra-tap fractional Laplacian blur compensation + 2x2 deringing, with a
//     2-load stationary fast path.
//   * Tracks raw signed innovation EMA (HistStat.w), display-resolution contrast-bounded
//     jitter-bias baseline (HistStat.z), and 2-hit sample-proximity-gated thin-feature lock
//     (HistStat.y) with symmetric steady-state jitter damping.
//   * Evaluates clamped 4x4 Lanczos-2 + two-surface edge seed lazily only on fresh/immature
//     pixels (maturity < 1), scaling cleanly across 1.0x..3.0x.

cbuffer Vista3Constants : register(b0)
{
    int2 Render, Display;
    float2 InvRender, InvDisplay;
    float2 Jitter, PreviousJitter;
    float2 MotionPixels;
    float PreExposure, NearZ;
    float FarZ;
    uint Reset;
    float SigmaMin, HistorySharpness;
    float BlurComp, FramesN0;
    float DepthTol, NoiseFloor;
    float GammaMin, GammaSteady;
    float GammaStill, ClipTrustK;
    float ResampleBlur, BlurBudget;
    float ChangeStrength, BiasRate;
    float LockDecay, EdgeSeed;
    float ReactiveAmount, Pad0;
    float HullMargin, BoundSpeed; // OpenSO: motion bound clamp (0.15 / 0.5 upstream)
    float StillCap, ObsCarry;     // OpenSO: still-surface rule weight on partially overlapped edge pixels;
                                  // 1 on the first frame after a render-size change (see PrepCS)
};

#ifdef VISTA3_OPENSO
// OpenSO: the engine's scene colour (gamma-encoded RGBA8) and velocity MRT (rg = current - previous in
// UV, un-jittered; b = linear view distance / 800, the sky writes exactly 1). t1 is unused.
Texture2D<float4> InputColor   : register(t0);
Texture2D<float4> InputVel     : register(t2);
#else
Texture2D<float4> InputColor   : register(t0);
Texture2D<float>  InputDepth   : register(t1);
Texture2D<float2> InputMotion  : register(t2);
#endif
Texture2D<float>  ReactiveMask : register(t3);
Texture2D<float4> HistColor    : register(t4); // rgb: ToAccum(K=4), a: accumulated sample mass M
Texture2D<float4> HistStat     : register(t5); // x: resample blur, y: lock, z: display-res jitter bias, w: raw signed luma residual
Texture2D<uint2>  PrevObs      : register(t6); // x: asuint(rawDepth), y: scrollMem(4) | mixMem(4)<<4 | unused(4)<<8 | qPeak(12)<<12 | valid<<24 | qSpd(7)<<25
Texture2D<float4> PrepEvidence : register(t7); // x: max(disocc, lightChg), y: raw signedGap, z: contrastPeak, w: +staticMix or -translucent

SamplerState LinearClamp : register(s0);

// ---------------------------------------------------------------------------
// Shared math & color-space transforms

static const float PI = 3.14159265;

float Peak(float3 c) { return max(c.r, max(c.g, c.b)); }

// Soft-knee linear-light accumulation space (K = 4): preserves highlight energy
// and tonal neutrality while taming extreme HDR glints.
float3 ToAccum(float3 hdr)   { return hdr / (1.0 + 0.25 * Peak(hdr)); }
float3 FromAccum(float3 acc) { return acc / max(1e-4, 1.0 - 0.25 * Peak(acc)); }

// Exact Reinhard map hdr / (1 + Peak(hdr)) in [0, 1) from ToAccum space.
float3 AccumToTone(float3 acc)
{
    float m = Peak(acc);
    return acc / (max(1.0 - 0.25 * m, 1e-4) + m);
}
float3 ToneToAccum(float3 t)
{
    float m = Peak(t);
    return t / (max(1.0 - m, 1e-4) + 0.25 * m);
}

float3 ToYCoCg(float3 c)
{
    return float3(0.25 * c.r + 0.5 * c.g + 0.25 * c.b,
                  0.5 * c.r - 0.5 * c.b,
                 -0.25 * c.r + 0.5 * c.g - 0.25 * c.b);
}
float3 FromYCoCg(float3 c)
{
    return float3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z);
}

// Reverse-Z device depth (1 at NearZ, 0 at FarZ) -> linear view distance.
float LinearDepth(float d) { return NearZ * FarZ / (NearZ + d * (FarZ - NearZ)); }

// Input fetches (render-grid texel q). Upstream reads the bound textures as is.
#ifdef VISTA3_OPENSO
// OpenSO: decode the engine's targets inline.
// Pad0 carries the velocity-grid / colour-grid ratio: 1, except under supersampling, where colour has
// been downsampled to native while velocity stays at the render resolution.
int2 VelTexel(int2 q) { return int2((float2(q) + 0.5) * Pad0); }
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
float3 LoadInputColor(int2 q) { return SrgbToLinear(saturate(InputColor[q].rgb)); }
// Linear distance / 800 -> reverse-Z device depth (the inverse of LinearDepth). The sky (b == 1) and
// unwritten pixels (0) go to d = 0, i.e. FarZ, far past anything geometry can write, so silhouettes
// against the sky always read as a large depth step. The next fp16 value below 1 is 0.99951.
float LoadInputDepth(int2 q)
{
    float b = InputVel[VelTexel(q)].b;
    if (b <= 1e-6 || b >= 0.9999) return 0.0;
    float z = b * 800.0;
    return saturate((NearZ * FarZ / max(z, NearZ) - NearZ) / (FarZ - NearZ));
}
float2 LoadInputMotion(int2 q) { return InputVel[VelTexel(q)].rg; }
#else
float3 LoadInputColor(int2 q) { return InputColor[q].rgb; }
float LoadInputDepth(int2 q) { return InputDepth[q]; }
float2 LoadInputMotion(int2 q) { return InputMotion[q]; }
#endif

float DecodeObsPeak(uint packedY)  { return float((packedY >> 13) & 1023u) / 1023.0; }
float DecodeObsSpeed(uint packedY) { return exp2(float((packedY >> 24) & 127u) / 16.0) - 1.0; }

// Polynomial Lanczos-2 on squared distance (FSR 1 EASU approximation); zero for x2 >= 4.
float Lanczos2Sq(float x2)
{
    x2 = min(x2, 4.0);
    float a = 0.4 * x2 - 1.0;
    float b = 0.25 * x2 - 1.0;
    return (1.5625 * a * a - 0.5625) * (b * b);
}

// Ray-clip h toward box center until it lies inside [lo, hi].
float3 ClipToBox(float3 h, float3 lo, float3 hi)
{
    float3 center = 0.5 * (lo + hi);
    float3 extent = max(0.5 * (hi - lo), 1e-5);
    float3 rel = (h - center) / extent;
    float m = max(abs(rel.x), max(abs(rel.y), abs(rel.z)));
    return m > 1.0 ? center + (h - center) / m : h;
}

// ===========================================================================
// PASS 1: PrepCS (render resolution, 8x8 tile + 2-texel halo = 12x12 LDS)
// ===========================================================================
#ifdef VISTA3_PREP

RWTexture2D<float4> EvidenceOut : register(u0);
RWTexture2D<uint2>  NextObsOut  : register(u1);

groupshared float  PrepZ[144];          // linear depth
groupshared float3 PrepYcc[144];        // [0, 1) tonemapped YCoCg (for full-color contrast peak)
groupshared float2 PrepVel[144];        // display px/frame velocity
groupshared float4 PrepHistDiff[144];   // xyz: YCoCg(tone) - YCoCg(histTone), w: valid weight
groupshared float  PrepPeak[144];       // previous decaying spatial contrast peak (interior smoothness check)

[numthreads(8, 8, 1)]
void PrepCS(uint3 tid : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint lane : SV_GroupIndex)
{
    int2 origin = int2(gid.xy) * 8 - 2;
    float2 scale = float2(Display) * InvRender;
    float maxScale = max(scale.x, scale.y);
    float invPreExp = rcp(PreExposure);

    // Single staging pass: 12x12 render neighborhood + 1x jitter-registered history sample.
    for (uint i = lane; i < 144u; i += 64u)
    {
        int2 loc = int2(i % 12u, i / 12u);
        int2 q = clamp(origin + loc, 0, Render - 1);
        float3 hdr = max(0.0, LoadInputColor(q) * invPreExp);
        float3 tone = AccumToTone(ToAccum(hdr));
        float3 ycc = ToYCoCg(tone);
        float rawD = LoadInputDepth(q);
        float z = LinearDepth(rawD);
        float2 vel = LoadInputMotion(q) * MotionPixels;
        // OpenSO: snap FP32/FP16 jitter-subtraction rounding noise (~0.0005-0.002 px on static geometry)
        // to exact zero while keeping subtle 300+ fps Sim breathing/turning motion (>= 0.003 px) live.
        if (dot(vel, vel) < 0.003 * 0.003) vel = 0.0;

        PrepZ[i] = z;
        PrepYcc[i] = ycc;
        PrepVel[i] = vel;

        float4 diff = 0.0;
        float qPeak = 0.0;
        if (!Reset)
        {
            float2 sampleUv = (float2(q) + 0.5 - Jitter) * InvRender + vel * InvDisplay;
            if (all(sampleUv > 0.0) && all(sampleUv < 1.0))
            {
                float4 h = HistColor.SampleLevel(LinearClamp, sampleUv, 0);
                if (h.a > 0.05)
                {
                    float3 hTone = AccumToTone(max(0.0, h.rgb));
                    diff = float4(ycc - ToYCoCg(hTone), h.a);
                }
            }
            uint2 qo = PrevObs[q];
            if (((qo.y >> 23) & 1u) != 0u)
            {
                qPeak = DecodeObsPeak(qo.y);
                // Pack confirmed scrollMem flag (>= 22) into sign bit of PrepPeak (zero extra LDS).
                if ((qo.y & 63u) >= 22u)
                    qPeak = -qPeak - 1e-4;
            }
        }
        PrepHistDiff[i] = diff;
        PrepPeak[i] = qPeak;
    }
    GroupMemoryBarrierWithGroupSync();

    int2 p = int2(tid.xy);
    if (any(p >= Render)) return;

    int2 lc = int2(tid.xy) - origin;
    int center = lc.y * 12 + lc.x;
    float zSelf = PrepZ[center];
    float2 vel = PrepVel[center];
    float curSpd = length(vel);
    float zTol = DepthTol * zSelf + 0.03;
    // OpenSO: fastest current motion among nearer 3x3 neighbours. When a pan starts suddenly, the
    // surface that just uncovered this pixel stored zero speed last frame, so the still-surface rule
    // below could not see it move away and its colour stayed in this pixel's (locked) history.
    float nearCurSpd = 0.0;
    [unroll] for (int ny = -1; ny <= 1; ++ny)
        [unroll] for (int nx = -1; nx <= 1; ++nx)
        {
            int ni = center + ny * 12 + nx;
            if (PrepZ[ni] < zSelf - zTol) nearCurSpd = max(nearCurSpd, length(PrepVel[ni]));
        }

    // 1) Continuous geometric disocclusion + depth-compatible reprojection of
    //    the decaying spatial contrast peak from PrevObs.
    float disocc = 0.0;
    float maxPrevSpd = 0.0;
    float zPrevFar = 0.0, zPrevNear = 1e30, validSum = 0.0; // function scope: the pop-in rule below reads them
    float prevPeak = 0.0;
    uint  prevScroll = 0u;
    uint  prevMixMem = 0u;
    uint  nbrCand = 0u;
    float2 sampleUv = (float2(p) + 0.5 - Jitter) * InvRender + vel * InvDisplay;
    if (Reset || any(sampleUv <= 0.0) || any(sampleUv >= 1.0))
    {
        disocc = 1.0;
    }
    else
    {
        float2 prevGrid = sampleUv * float2(Render) + PreviousJitter - 0.5;
        int2 b = int2(floor(prevGrid));
        float2 f = prevGrid - float2(b);

        float nearMovingMass = 0.0;
        float speedMismatchMass = 0.0;
        float maxDiffSpd = 0.0;
        float compatSum = 0.0;
        float peakSum = 0.0;

        [unroll] for (int t = 0; t < 4; ++t)
        {
            int2 d = int2(t & 1, t >> 1);
            int2 pq = clamp(b + d, 0, Render - 1);
            float2 bw2 = lerp(1.0 - f, f, float2(d));
            float bw = bw2.x * bw2.y;
            uint2 po = PrevObs[pq];
            if (((po.y >> 23) & 1u) == 0u) continue;

            float prevZ = LinearDepth(asfloat(po.x));
            float prevSpd = DecodeObsSpeed(po.y);
            validSum += bw;
            zPrevFar = max(zPrevFar, prevZ);
            zPrevNear = min(zPrevNear, prevZ);
            maxPrevSpd = max(maxPrevSpd, prevSpd);

            float nearFrac = smoothstep(0.65 * zTol, 1.5 * zTol, zSelf - prevZ);
            float diffSpd = abs(prevSpd - curSpd);
            maxDiffSpd = max(maxDiffSpd, diffSpd);
            // Separate differential object motion (moving character vs static wall:
            // never inflated by maxScale so 1.5-2.5 px/frame walkers cut cleanly at 2x/3x,
            // while gentle <0.35 px hair sway stays 0) from camera-pan parallax motion
            // (scaled by maxScale so thin static edges/wires stay rock-steady in pans).
            float moveDiff = smoothstep(0.42, 1.25, diffSpd);
            float movePan  = smoothstep(0.60 * maxScale, 1.80 * maxScale, 0.5 * max(curSpd, prevSpd));
            float moveFrac = max(moveDiff, movePan);
            // OpenSO still-surface rule: gentle partial decay on silhouette jitter overlap
            // (preserving smooth temporal AA instead of flushing to 540p stairsteps), while
            // wholeDisocc below fires full 1.0 when all 2x2 previous taps were foreground.
            if (curSpd < 0.006)
            {
                float stillW = smoothstep(0.003, 0.009, max(prevSpd, nearCurSpd));
                moveFrac = max(moveFrac, StillCap * 0.45 * stillW);
            }
            nearMovingMass += bw * nearFrac * moveFrac;

            // OpenSO (Vista designer, moving silhouettes): far static background behind a moving character is not a speed mismatch
            if (curSpd > 1.5 && prevZ <= zSelf + 1.5 * zTol)
            {
                float sTol = max(0.9, 0.40 * max(curSpd, prevSpd));
                float sm = smoothstep(1.35, 2.4, diffSpd / sTol);
                speedMismatchMass += bw * sm;
            }

            bool sameDepth = abs(prevZ - zSelf) < 1.5 * zTol;
            bool stillRay = max(curSpd, prevSpd) < 0.006;
            // On strictly stationary rays, inherit decaying contrastPeak and thin staticMix
            // memory across wire-vs-sky depth toggling so sub-pixel 3D fences don't reset
            // contrastPeak to 0 on every miss frame.
            if (sameDepth || stillRay)
            {
                peakSum += bw * DecodeObsPeak(po.y);
                compatSum += bw;
            }
            // Track ONLY unconfirmed candidates (1..21) across the 2x2 footprint separately;
            // NEVER copy confirmed scrollMem (>= 22) from neighbors (prevents viral spread!).
            if (sameDepth)
            {
                uint ps = po.y & 63u;
                if (ps > 0u && ps < 22u)
                    nbrCand = max(nbrCand, ps);
            }
            if (stillRay)
                prevMixMem = max(prevMixMem, (po.y >> 6) & 127u);
        }
        // Read confirmed scrollMem (>= 22) and self candidate strictly from co-located PrevObs[p].
        if (curSpd < 0.25)
        {
            uint2 poSelf = PrevObs[p];
            if (((poSelf.y >> 23) & 1u) != 0u && abs(LinearDepth(asfloat(poSelf.x)) - zSelf) < 1.5 * zTol)
                prevScroll = poSelf.y & 63u;
        }

        if (validSum < 0.5)
        {
            // OpenSO: no previous observation. Right after a render-size change (dynamic resolution) the
            // observations were rebuilt empty: keep the history (ObsCarry) rather than treating the whole
            // frame as revealed, which reset the image on every resolution step. Change detection and the
            // clip box still guard that one frame.
            disocc = ObsCarry > 0.5 ? 0.0 : 1.0;
        }
        else
        {
            float anyMove = max(smoothstep(0.35, 1.05, maxDiffSpd),
                                smoothstep(0.45 * maxScale, 1.35 * maxScale, max(curSpd, maxPrevSpd)));
            // OpenSO: full 1.0 disocclusion on genuine full-cell reveals (all 2x2 previous taps nearer)
            if (curSpd < 0.006) anyMove = max(anyMove, smoothstep(0.003, 0.010, max(maxPrevSpd, nearCurSpd)));
            float wholeDisocc = anyMove * smoothstep(0.85 * zTol, 1.85 * zTol, zSelf - zPrevFar);
            disocc = saturate(max(wholeDisocc, max(nearMovingMass, speedMismatchMass)));
        }
        if (compatSum > 0.20)
            prevPeak = peakSum / compatSum;
    }

    // 2) 3x3 depth- & motion-gated jitter-registered innovation + spatial luma contrast.
    float zNear = zSelf, zFar = zSelf;
    float maxSpd3 = curSpd;
    float3 lfSum = 0.0;
    float lfW = 0.0;
    float3 yccM1 = 0.0, yccM2 = 0.0;
    float3 scY1 = 0.0, scY2 = 0.0, scH1 = 0.0, scH2 = 0.0, scYH = 0.0;
    float coplanarCount = 0.0;
    float sumHMass = 0.0;
    float3 posTaps3 = 0.0;
    float3 negTaps3 = 0.0;
    int nbrScrollCount = 0;
    float minHd9 = 1e9;
    float maxHd9 = -1e9;
    float3 minHd3 = 1e9, maxHd3 = -1e9; // per channel, for hue flips at equal luma
    float lfVelTol = max(1.0, 0.35 * curSpd + 0.5 * maxScale);

    [loop] for (int dy = -1; dy <= 1; ++dy)
    {
        int rowIdx = (lc.y + dy) * 12 + lc.x;
        [loop] for (int dx = -1; dx <= 1; ++dx)
        {
            int idx = rowIdx + dx;
            float nz = PrepZ[idx];
            float3 nycc = PrepYcc[idx];
            float2 nv = PrepVel[idx];
            zNear = min(zNear, nz);
            zFar = max(zFar, nz);
            maxSpd3 = max(maxSpd3, length(nv));
            yccM1 += nycc;
            yccM2 += nycc * nycc;

            float4 hd = PrepHistDiff[idx];
            if (hd.w > 0.05 && disocc < 0.45)
            {
                minHd9 = min(minHd9, hd.x);
                maxHd9 = max(maxHd9, hd.x);
                if (dx == 0 || dy == 0) // centre + cross only, so a tile 3 render pixels wide still qualifies
                {
                    minHd3 = min(minHd3, hd.xyz);
                    maxHd3 = max(maxHd3, hd.xyz);
                }
                float dzN = abs(nz - zSelf) / zTol;
                float dvN = length(nv - vel) / lfVelTol;
                float sameSurf = exp(-0.5 * (dzN * dzN + dvN * dvN));
                if (curSpd < 0.25 && sameSurf > 0.50)
                {
                    float3 hycc = nycc - hd.xyz;
                    scY1 += nycc; scY2 += nycc * nycc;
                    scH1 += hycc; scH2 += hycc * hycc;
                    scYH += nycc * hycc;
                    sumHMass += hd.w;
                    posTaps3 += float3(hd.x > 0.055, hd.y > 0.055, hd.z > 0.055);
                    negTaps3 += float3(hd.x < -0.055, hd.y < -0.055, hd.z < -0.055);
                    coplanarCount += 1.0;
                    if (PrepPeak[idx] < 0.0)
                        nbrScrollCount += 1;
                }
                // 5-tap center + 4 diagonals: preserves conservation-of-energy cancellation on
                // vertical/horizontal 1-px strokes (windows, text, barcodes, wires) while
                // center-weighting (1.0 vs 0.42) prevents trailing-edge cancellation on scrolling bars.
                bool inFiveTap = (dx == 0 && dy == 0) || (dx != 0 && dy != 0);
                if (inFiveTap && sameSurf > 0.30)
                {
                    float tapW = (dx == 0 && dy == 0) ? 1.0 : 0.42;
                    lfSum += (tapW * sameSurf) * hd.xyz;
                    lfW += tapW * sameSurf;
                }
            }
        }
    }

    // OpenSO (Vista designer): static pop-in (restored cutaway wall, placed object, built door) and static
    // pop-out (wall cutaway, deleted object, cut window). The whole current 3x3 [zNear, zFar] must be disjoint
    // from the previous 2x2 [zPrevNear, zPrevFar], so static silhouettes, corners and thin railings never trigger.
    if (!Reset && validSum >= 0.5 && disocc < 0.99)
    {
        float stillPop  = 1.0 - smoothstep(0.25, 1.0, max(curSpd, maxPrevSpd));
        float popInTol  = DepthTol * zFar + 0.03;
        float popOutTol = DepthTol * zPrevFar + 0.03;
        float popIn     = smoothstep(0.85 * popInTol,  1.85 * popInTol,  zPrevNear - zFar);
        float popOut    = smoothstep(0.85 * popOutTol, 1.85 * popOutTol, zNear - zPrevFar);
        disocc = max(disocc, stillPop * max(popIn, popOut));
    }

    float3 yccMean = yccM1 * (1.0 / 9.0);
    float3 yccVar = max(0.0, yccM2 * (1.0 / 9.0) - yccMean * yccMean);
    float yMean = yccMean.x;
    float sdY = sqrt(yccVar.x);
    float sdC = sqrt(yccVar.y + yccVar.z);
    // Include chromatic contrast so saturated pure-red/pure-blue HDR neon tubes
    // (where |CoCg| > 2*Y) don't divide chroma innovation by a tiny luma-only std.
    float sdAll = max(sdY, sdC * 0.85);

    float signedGap3x3 = 0.0;
    float chromaShift = 0.0;
    float chromaSign = 1.0;
    // Require coplanar multi-cell support so isolated 1-px power lines & wires against
    // distant sky don't trigger fake change cuts (5-tap full support = 2.68).
    float coplanarSupport = smoothstep(1.15, 1.85, lfW);
    if (coplanarSupport > 0.0 && disocc < 0.45)
    {
        float3 dlp = lfSum / lfW;
        signedGap3x3 = dlp.x * coplanarSupport;
        chromaShift = length(dlp.yz) * coplanarSupport;
        float domC = abs(dlp.y) >= abs(dlp.z) ? dlp.y : dlp.z;
        chromaSign = domC >= 0.0 ? 1.0 : -1.0;
    }

    // Shared-sign innovation across the 5-tap cross (all 5 taps same sign):
    // * commonGap (coplanar lfW > 1.7) fires on subtle flickering lamps, welding arcs & puddles.
    // * matchGap (same-surface, same-tone 2D cross + outer +-2 axial confirmation) catches
    //   intense flashes, Day<->Night switches, and sweeping headlights right up to sharp
    //   portal, lamp, tree, and sign-letter edges without false-triggering on 1D horizontal
    //   tunnel lights, 1D wires/neon tubes, or 2x2 building windows/streetlamps.
    // * layerFlash (depth-separated 3x3 + outer +-2 ring) catches 1-px tree twigs against sky.
    float commonGap = 0.0;
    float commonGapAll = 0.0;
    float crossMinPeak = 1.0;
    float matchGap = 0.0;
    float matchPeak = 1.0;
    if (disocc < 0.45)
    {
        float4 h0 = PrepHistDiff[center];
        float4 hL = PrepHistDiff[center - 1];
        float4 hR = PrepHistDiff[center + 1];
        float4 hT = PrepHistDiff[center - 12];
        float4 hB = PrepHistDiff[center + 12];
        float oppHd = h0.x >= 0.0 ? max(0.0, -minHd9) : max(0.0, maxHd9);
        if (min(h0.w, min(min(hL.w, hR.w), min(hT.w, hB.w))) > 0.05)
        {
            float gMin = min(h0.x, min(min(hL.x, hR.x), min(hT.x, hB.x)));
            float gMax = max(h0.x, max(max(hL.x, hR.x), max(hT.x, hB.x)));
            float gap5 = max(0.0, max(gMin, -gMax));
            if (disocc < 0.35 && lfW > 1.7)
                commonGap = gap5;
            if (gap5 > 0.06 && oppHd < 0.015)
            {
                float4 hL2 = PrepHistDiff[center - 2];
                float4 hR2 = PrepHistDiff[center + 2];
                float4 hT2 = PrepHistDiff[center - 24];
                float4 hB2 = PrepHistDiff[center + 24];
                if (min(min(hL2.w, hR2.w), min(hT2.w, hB2.w)) > 0.05)
                {
                    gMin = min(gMin, min(min(hL2.x, hR2.x), min(hT2.x, hB2.x)));
                    gMax = max(gMax, max(max(hL2.x, hR2.x), max(hT2.x, hB2.x)));
                    commonGapAll = max(0.0, max(gMin, -gMax));
                    crossMinPeak = min(min(abs(PrepPeak[center - 2]), abs(PrepPeak[center + 2])),
                                       min(abs(PrepPeak[center - 24]), abs(PrepPeak[center + 24])));
                }
            }
        }
        [branch] if (h0.w > 0.05 && abs(h0.x) > 0.017 && oppHd < 0.015)
        {
            // Quadrant-ray 3-cell consensus on BOTH current AND history + interior-cell
            // smoothness (PrepPeak[i2]): at an edge bordering a smooth lit region (ceiling
            // next to lamp, sky next to tree, sign face next to border), at least one
            // matched ray reaches 2 cells into the smooth interior (PrepPeak[i2] ~ 0),
            // whereas inside static periodic gratings/barcodes/grilles every aliased cell
            // has high PrepPeak.
            float3 yccSelf = PrepYcc[center];
            float3 hYccSelf = yccSelf - h0.xyz;
            float rGap0 = 0.0, rGap1 = 0.0, rGap2 = 0.0, rGap3 = 0.0;
            float rPk0 = 1.0, rPk1 = 1.0, rPk2 = 1.0, rPk3 = 1.0;
            static const int Off1[4] = { -1, 1, -12, 12 };
            static const int Off2[4] = { -2, 2, -24, 24 };
            [unroll] for (int a = 0; a < 4; ++a)
            {
                int i1 = center + Off1[a];
                int i2 = center + Off2[a];
                float4 hd1 = PrepHistDiff[i1];
                float4 hd2 = PrepHistDiff[i2];
                float dz1 = abs(PrepZ[i1] - zSelf) / zTol;
                float dv1 = length(PrepVel[i1] - vel) / lfVelTol;
                float dz2 = abs(PrepZ[i2] - zSelf) / zTol;
                float dv2 = length(PrepVel[i2] - vel) / lfVelTol;
                float3 dYcc1 = abs(PrepYcc[i1] - yccSelf);
                float3 dYcc2 = abs(PrepYcc[i2] - yccSelf);
                float3 dHist1 = abs((PrepYcc[i1] - hd1.xyz) - hYccSelf);
                float3 dHist2 = abs((PrepYcc[i2] - hd2.xyz) - hYccSelf);
                bool ok1 = hd1.w > 0.05 && (dz1 * dz1 + dv1 * dv1) < 1.4 &&
                           dYcc1.x < 0.10 && max(dYcc1.y, dYcc1.z) < 0.07 &&
                           dHist1.x < 0.10 && max(dHist1.y, dHist1.z) < 0.07;
                bool ok2 = hd2.w > 0.05 && (dz2 * dz2 + dv2 * dv2) < 1.4 &&
                           dYcc2.x < 0.10 && max(dYcc2.y, dYcc2.z) < 0.07 &&
                           dHist2.x < 0.10 && max(dHist2.y, dHist2.z) < 0.07;
                if (ok1 && ok2 && (h0.x * hd1.x > 0.0) && (h0.x * hd2.x > 0.0))
                {
                    float g = min(abs(h0.x), min(abs(hd1.x), abs(hd2.x)));
                    float pk = abs(PrepPeak[i2]);
                    if      (a == 0) { rGap0 = g; rPk0 = pk; }
                    else if (a == 1) { rGap1 = g; rPk1 = pk; }
                    else if (a == 2) { rGap2 = g; rPk2 = pk; }
                    else             { rGap3 = g; rPk3 = pk; }
                }
            }
            matchGap = min(max(rGap0, rGap1), max(rGap2, rGap3));
            if (matchGap > 0.0)
            {
                float thr = 0.85 * matchGap;
                matchPeak = 1.0;
                if (rGap0 >= thr) matchPeak = min(matchPeak, rPk0);
                if (rGap1 >= thr) matchPeak = min(matchPeak, rPk1);
                if (rGap2 >= thr) matchPeak = min(matchPeak, rPk2);
                if (rGap3 >= thr) matchPeak = min(matchPeak, rPk3);
            }
        }
    }

    // Exact per-cell reactive translucency calibrated to FSR [0, 1] ReactiveMask scale
    // (no 4x over-saturation or 3x3 pre-dilation -> keeps glowing particle halos smooth).
    float cellReact = ReactiveAmount > 0.0 ? ReactiveMask[p] : 0.0;
    float translucent = saturate(1.35 * ReactiveAmount * cellReact);

    // Contrast peak decays smoothly across a full jitter cycle (0.93^16 = 0.31 at 2x,
    // scaled by area = scale.x * scale.y on high-contrast/thin-mixture features so
    // 72-phase 3x Ultra Perf retains 31% across ~36-frame wire intervals without slowing
    // down low-contrast drifting clouds or smooth lighting gradients).
    float prepArea = scale.x * scale.y;
    float finePeakGate = max(smoothstep(0.03, 0.09, max(sdAll, prevPeak)), prevMixMem > 0u ? 1.0 : 0.0);
    float peakDecay = lerp(0.93, pow(0.93, 4.0 / max(4.0, prepArea)), finePeakGate);
    float contrastPeak = max(sdAll, prevPeak * peakDecay);
    float nextPeak = Reset ? sdAll : min(contrastPeak, prevPeak * 2.0 + 0.008);
    if (translucent > 0.1) nextPeak = prevPeak * peakDecay;

    float layerFlash = 0.0;
    [branch] if (!Reset && disocc < 0.45 && (zFar - zNear) > DepthTol * zNear + 0.03)
    {
        float splitZ = sqrt(zNear * zFar);
        float farN = 0.0, nearN = 0.0, skyN = 0.0;
        float outFarN = 0.0, outNearN = 0.0, outSkyN = 0.0;
        float farMin = 1e9, farMax = -1e9, farHLo = 1e9, farHHi = -1e9, farOutPeak = 1.0;
        float nearMin = 1e9, nearMax = -1e9, nearHLo = 1e9, nearHHi = -1e9, nearOutPeak = 1.0;
        float skyMin = 1e9, skyMax = -1e9, skyHLo = 1e9, skyHHi = -1e9, skyOutPeak = 1.0;
        [unroll] for (int fy = -1; fy <= 1; ++fy)
        {
            int rowIdx = (lc.y + fy) * 12 + lc.x;
            [unroll] for (int fx = -1; fx <= 1; ++fx)
            {
                int idx = rowIdx + fx;
                float4 hd = PrepHistDiff[idx];
                if (hd.w > 0.05)
                {
                    float nz = PrepZ[idx];
                    float hy = PrepYcc[idx].x - hd.x;
                    if (nz < splitZ) { nearN += 1.0; nearMin = min(nearMin, hd.x); nearMax = max(nearMax, hd.x); nearHLo = min(nearHLo, hy); nearHHi = max(nearHHi, hy); }
                    else             { farN  += 1.0; farMin  = min(farMin,  hd.x); farMax  = max(farMax,  hd.x); farHLo  = min(farHLo,  hy); farHHi  = max(farHHi,  hy); }
                    if (nz >= 0.98 * FarZ) { skyN += 1.0; skyMin = min(skyMin, hd.x); skyMax = max(skyMax, hd.x); skyHLo = min(skyHLo, hy); skyHHi = max(skyHHi, hy); }
                }
            }
        }
        static const int2 OuterRing[8] = {
            int2(-2, 0), int2(2, 0), int2(0, -2), int2(0, 2),
            int2(-2, -2), int2(2, -2), int2(-2, 2), int2(2, 2)
        };
        [unroll] for (int ko = 0; ko < 8; ++ko)
        {
            int idx = (lc.y + OuterRing[ko].y) * 12 + (lc.x + OuterRing[ko].x);
            float4 hd = PrepHistDiff[idx];
            if (hd.w > 0.05)
            {
                float nz = PrepZ[idx];
                float hy = PrepYcc[idx].x - hd.x;
                float opk = abs(PrepPeak[idx]);
                if (nz < splitZ) { outNearN += 1.0; nearMin = min(nearMin, hd.x); nearMax = max(nearMax, hd.x); nearHLo = min(nearHLo, hy); nearHHi = max(nearHHi, hy); nearOutPeak = min(nearOutPeak, opk); }
                else             { outFarN  += 1.0; farMin  = min(farMin,  hd.x); farMax  = max(farMax,  hd.x); farHLo  = min(farHLo,  hy); farHHi  = max(farHHi,  hy); farOutPeak  = min(farOutPeak,  opk); }
                if (nz >= 0.98 * FarZ) { outSkyN += 1.0; skyMin = min(skyMin, hd.x); skyMax = max(skyMax, hd.x); skyHLo = min(skyHLo, hy); skyHHi = max(skyHHi, hy); skyOutPeak = min(skyOutPeak, opk); }
            }
        }
        float farCommon = (farN >= 3.0 && outFarN >= 2.0) ? max(0.0, max(farMin, -farMax)) : 0.0;
        if (farCommon > 0.0 && ((farHHi - farHLo) > 0.5 * farCommon || (nearN > 0.0 && (farMin > 0.0 ? (nearMin < -0.02) : (nearMax > 0.02)))))
            farCommon = 0.0;
        float nearCommon = (nearN >= 3.0 && outNearN >= 2.0) ? max(0.0, max(nearMin, -nearMax)) : 0.0;
        if (nearCommon > 0.0 && ((nearHHi - nearHLo) > 0.5 * nearCommon || (farN > 0.0 && (nearMin > 0.0 ? (farMin < -0.02) : (farMax > 0.02)))))
            nearCommon = 0.0;
        float skyCommon = (skyN >= 2.0 && outSkyN >= 1.0) ? max(0.0, max(skyMin, -skyMax)) : 0.0;
        if (skyCommon > 0.0 && ((skyHHi - skyHLo) > 0.5 * skyCommon || (nearN > 0.0 && (skyMin > 0.0 ? (nearMin < -0.02) : (nearMax > 0.02)))))
            skyCommon = 0.0;
        float layerJump = max(max(0.0, skyCommon - 1.2 * skyOutPeak),
                              max(max(0.0, farCommon - 1.2 * farOutPeak),
                                  max(0.0, nearCommon - 1.2 * nearOutPeak)));
        layerFlash = smoothstep(0.16, 0.30, layerJump) * (1.0 - smoothstep(1.0, 3.5, curSpd));
    }

    // Inject large isoluminant chroma shifts (colored screen/neon swaps) using the
    // dominant chroma channel's own sign, scaled against actual chroma contrast so
    // static saturated pure-red/pure-blue HDR neon letters never false-trigger.
    float rawGap = signedGap3x3;
    float chromaRef = max(sdC, contrastPeak);
    float isoChroma = max(0.0, chromaShift - (0.60 * chromaRef + 0.020));
    if (isoChroma > abs(rawGap))
        rawGap = chromaSign * isoChroma;

    // Smooth-surface lighting/reflection flash detection + ungated edge/global flash
    // detection (flushes sign borders, lamp rings & tree halos on headlights/flashes/Day<->Night).
    float lumaScale = 0.35 + 1.15 * sqrt(max(0.0, yMean));
    float smoothLightChg = smoothstep(0.025 * lumaScale, 0.095 * lumaScale, commonGap - 2.0 * contrastPeak) *
                           saturate(1.0 - 6.0 * contrastPeak) * ChangeStrength;
    float matchSpdGate = 1.0 - smoothstep(1.0, 3.5, curSpd);
    float matchChg = smoothstep(0.050 * lumaScale, 0.145 * lumaScale, matchGap - 1.4 * matchPeak) * matchSpdGate * ChangeStrength;
    float globalFlash = smoothstep(0.10, 0.24, commonGapAll - 1.4 * crossMinPeak) * matchSpdGate * ChangeStrength;
    float edgeFlash = max(max(globalFlash, matchChg), layerFlash) * ChangeStrength;
    // OpenSO (Vista designer's patch for this game): all nine taps stepping the same way is a lighting change (lamp, day/night) even on
    // high-contrast texture; static texture aliasing is bipolar (minHd9 < 0 < maxHd9) and never passes.
    float3 u3 = minHd3.x <= maxHd3.x ? max(0.0, max(minHd3, -maxHd3)) : 0.0;
    float sameSign3 = max(u3.x, 0.85 * max(u3.y, u3.z)); // luma, or either chroma channel (grey <-> red tiles)
    float uniformStep = smoothstep(0.030 * lumaScale, 0.095 * lumaScale, sameSign3) *
                        coplanarSupport * matchSpdGate * ChangeStrength;
    float lightChg = max(max(smoothLightChg, edgeFlash), uniformStep);

    // Coplanar planar-quad structural-correlation texture-motion detector (scrolling LED
    // tickers, animated billboards, spinning TVs without motion vectors):
    // * Planarity (zero depth curvature) excludes 3D scaffolding pipes & thin geometry.
    // * Same-channel balanced opposite-sign displacement (at least 2 cells brightening AND
    //   2 cells darkening on the SAME Y/Co/Cg channel simultaneously!) strictly excludes
    //   all static neon tube strokes & junctions (RAMEN/Sora/Luna/OPEN, even saturated
    //   orange/magenta where Y>0 and Cg<0 on the same pixel!), while always firing on
    //   moving/scrolling/cutting video screens.
    // * Initial arming (prevScroll == 0) requires mature multi-phase history (avgHMass >= 2.5,
    //   preventing frame-1 aliasing deadlocks on perforated walls/speculars); once armed
    //   (4-bit scrollMem latch in PrevObs.y), continues tracking every frame without smearing.
    float scrollChg = 0.0;
    // OpenSO (Vista designer's patch for this game): scrollMem is off (false triggers on oblique patterned walls, and a third of
    // Prep's cost). Restore the decay below and drop the 'false &&' to bring it back.
    uint nextScroll = 0u; // prevScroll > 0u ? (prevScroll - 1u) : 0u;
    float dCurvX = abs(0.5 * (PrepZ[center - 1] + PrepZ[center + 1]) - zSelf);
    float dCurvY = abs(0.5 * (PrepZ[center - 12] + PrepZ[center + 12]) - zSelf);
    float flatTol = 0.006 * zSelf + 0.008;
    bool planarQuad = max(dCurvX, dCurvY) < flatTol;
    // Four-hit confirmation for scrollMem (1..7 = 1st hit, 8..14 = 2nd, 15..21 = 3rd,
    // 22..63 = confirmed animated screen with 42 frames of memory):
    // * Blocks 1-3 frame raindrop streaks over static neon tubes (RAMEN/Sora/OPEN) and
    //   static Nyquist barcodes (S8) from ever confirming, without blocking dense scrolling
    //   words (ROADS CLOSED) whose 3x3 mean stays nearly constant while translating.
    // * Confirmed scrollMem (>= 22) is read strictly co-located (never blindly copied across
    //   2x2), preventing viral spread across static signs, while a confirmed coplanar cluster
    //   (nbrScrollCount >= 2 within 3x3 / +-2 cells) can promote an actively-changing neighbor
    //   to cleanly un-smear fast 30/60/120fps scrolling strips right up to the text boundary.
    if (nbrScrollCount < 2 && curSpd < 0.25 && disocc < 0.35)
    {
        static const int ScOff2[4] = { -2, 2, -24, 24 };
        [unroll] for (int ks = 0; ks < 4; ++ks)
        {
            int i2 = center + ScOff2[ks];
            if (PrepPeak[i2] < 0.0 && abs(PrepZ[i2] - zSelf) < zTol)
                nbrScrollCount += 1;
        }
    }
    bool nbrScrollArmed = nbrScrollCount > 0;
    bool nbrScrollCluster = nbrScrollCount >= 2;
    bool selfConfirmed = prevScroll >= 22u;
    bool screenConfirmed = selfConfirmed || nbrScrollArmed;
    bool sameDepth3x3 = (zFar - zNear) < DepthTol * zNear + 0.03;
    bool screenGeoOk = planarQuad && sameDepth3x3 && coplanarCount >= (screenConfirmed ? 5.5 : 6.5);
    float bestPair = max(min(posTaps3.x, negTaps3.x), max(min(posTaps3.y, negTaps3.y), min(posTaps3.z, negTaps3.z)));
    float bestTotal = max(posTaps3.x + negTaps3.x, max(posTaps3.y + negTaps3.y, posTaps3.z + negTaps3.z));
    bool tapCond = screenConfirmed ? (bestTotal >= 1.5) : (bestPair >= 1.5 && bestTotal >= 4.5);
    [branch] if (false && !Reset && translucent < 0.05 && disocc < 0.35 && maxSpd3 < 0.25 && screenGeoOk && tapCond)
    {
        float invN = rcp(coplanarCount);
        float avgHMass = sumHMass * invN;
        float matureGate = screenConfirmed ? 1.0 : smoothstep(1.5, 3.0, avgHMass);
        if (matureGate > 0.0)
        {
            float3 mY = scY1 * invN, mH = scH1 * invN;
            float3 vY = max(0.0, scY2 * invN - mY * mY);
            float3 vH = max(0.0, scH2 * invN - mH * mH);
            float3 cov = scYH * invN - mY * mH;
            float3 cw = float3(1.0, 0.72, 0.72);
            float sdYc = sqrt(dot(vY, cw));
            float sdHc = sqrt(dot(vH, cw));
            float rho = dot(cov, cw) / max(sdYc * sdHc, 1e-5);
            uint prevCand = max(prevScroll, nbrCand);
            bool hasCand = !selfConfirmed && prevCand >= 1u;
            float loSd = screenConfirmed ? 0.025 : (hasCand ? 0.030 : 0.048);
            float hiSd = screenConfirmed ? 0.060 : (hasCand ? 0.066 : 0.092);
            float rhoHi = screenConfirmed ? 0.36 : 0.22;
            float rhoChg = smoothstep(rhoHi, -0.08, rho) * smoothstep(loSd, hiSd, min(sdYc, sdHc));
            float meanShift = sqrt(dot((mY - mH) * (mY - mH), cw));
            float meanChg = screenConfirmed ? smoothstep(0.045, 0.115, meanShift) : 0.0;
            // Vanishing glyph (sdHc >> sdYc) always flushes old trails; arriving glyph
            // (sdYc >> sdHc) requires a real local mean shift so stationary inter-step
            // frames never self-trigger on post-flush Lanczos blur (which preserves mean!).
            float vanishChg = smoothstep(0.032, 0.075, sdHc - 1.45 * sdYc);
            float appearChg = smoothstep(0.038, 0.085, sdYc - 1.65 * sdHc) * smoothstep(0.025, 0.065, meanShift);
            float eraseChg = screenConfirmed ? max(vanishChg, appearChg) : 0.0;
            float rawScrollChg = max(rhoChg, max(eraseChg, meanChg));
            float armRhoMax = selfConfirmed ? 0.22 : 0.14;
            // Static 1-px Nyquist barcodes (S8) flip phase with ~0 local 3x3 mean shift;
            // require meanShift > 0.036 on Hit #1 (blocking static barcodes completely) and
            // > 0.018 on follow-up Hits #2-#4 so fast 30fps dense scrolling words finish
            // confirming cleanly before history smears.
            bool meanMoved = selfConfirmed || meanShift > (hasCand ? 0.018 : 0.036);
            bool sdOk = hasCand ? (sdHc > 0.030 && sdYc > 0.058) : (min(sdYc, sdHc) > (selfConfirmed ? 0.036 : 0.045));
            bool preFresh   = meanMoved && bestPair >= 1.5 && rho < armRhoMax && sdOk && (rhoChg * matureGate * ChangeStrength > 0.20);
            bool prePromote = nbrScrollCluster &&
                              ((meanShift > 0.028 && rawScrollChg * ChangeStrength > 0.30) ||
                               (bestPair >= 1.5 && rho < 0.24 && rawScrollChg * ChangeStrength > 0.26));
            bool preFlush   = (screenConfirmed || preFresh) && (rawScrollChg * matureGate * ChangeStrength > 0.15);
            bool boxFreshOk = false;
            bool boxConfOk  = false;
            bool boxFlushOk = false;
            bool statClean  = true;
            bool reactClean = true;
            // Sub-pixel 2x2 display-box + HistStat motion-blur & HDR sub-pixel verification (<0.5% of pixels):
            // 0) Pure-LDS 5x5 spatial innovation coherence check (zero texture loads):
            //    Stochastic Monte Carlo RT noise (1-spp GI, glossy reflections, caustics,
            //    fireflies, blue/white noise) has spatially uncorrelated/anti-correlated
            //    innovations (rhoX ~ 0, rhoY ~ 0), whereas coherent moving graphics/tickers
            //    translate multi-pixel strokes together (max(rhoX, rhoY) >= 0.44).
            //    Running this FIRST also skips all 2x2 HistColor VRAM loads on noisy RT scenes!
            // 1) Block initial arming if HistStat.x (resampleBlur) >= 0.05 (stopping a moving camera)
            //    or if reactive particles/rain cross the 3x3 patch.
            // 2) Verify each 3x3 render sample against the exact [min, max] of the 2x2 display-res
            //    HistColor texels surrounding sampleUv (eliminates LinearClamp/ToAccum aliasing on
            //    thin static HDR neon tubes, car brake lights, headlights, grilles & drain grates).
            // 3) Compute Jensen-free Accum-space mean shift and guard HDR sub-pixel dot-matrix signs
            //    (patchPeakAcc >= 2.20) with contrast ratio (sdHc > 0.45 * sdYc) and positive-only
            //    excursions (allowNeg = cellPeakAcc < 2.20).
            // 4) Require boxFreshOk/boxConfOk to refresh scrollMem (eliminates vanishChg deadlock!).
            [branch] if (preFresh || prePromote || preFlush)
            {
                // Pure-LDS centered Lag-1 + Lag-2 spatial autocorrelation of the innovation field
                // d = Input - Hist AND Lag-1 spatial coherence of Input inside the already-loaded
                // 5x5 LDS tile (zero texture loads, lean registers, immune to HDR firefly mean bias):
                // * Stochastic 1-spp RT noise (white/blue noise, diffuse GI, rough glossy, caustics,
                //   checkerboard-edge multiplicative noise, HDR fireflies) has independent zero-mean
                //   Lag-1 (~0) and Lag-2 (~0) innovations -> P(both pass)^4 < 1e-10!
                // * Real scrolling LED tickers (even with 1-px LED bezel grids!) & animated screens
                //   translate multi-pixel strokes with strongly positive Lag-1 AND Lag-2 coherence.
                float3 dMeanSum = 0.0, yMeanSum = 0.0;
                float mCnt = 0.0;
                [loop] for (int my = -2; my <= 2; ++my)
                {
                    int py = p.y + my;
                    if (py < 0 || py >= Render.y) continue;
                    int rowIdx = (lc.y + my) * 12 + lc.x;
                    [loop] for (int mx = -2; mx <= 2; ++mx)
                    {
                        int px = p.x + mx;
                        if (px < 0 || px >= Render.x) continue;
                        int i0 = rowIdx + mx;
                        float4 d0v = PrepHistDiff[i0];
                        if (d0v.w <= 0.05) continue;
                        float dz0 = abs(PrepZ[i0] - zSelf) / zTol;
                        float dv0 = length(PrepVel[i0] - vel) / lfVelTol;
                        if (dz0 * dz0 + dv0 * dv0 > 1.38) continue;
                        dMeanSum += d0v.xyz;
                        yMeanSum += PrepYcc[i0];
                        mCnt += 1.0;
                    }
                }
                float invMc = mCnt > 0.5 ? rcp(mCnt) : 0.0;
                float3 dMean = dMeanSum * invMc;
                float3 yMean5 = yMeanSum * invMc;
                float3 hMean5 = yMean5 - dMean;
                float dot1X = 0.0, eng1X = 0.0, dot1Y = 0.0, eng1Y = 0.0;
                float dot2X = 0.0, eng2X = 0.0, dot2Y = 0.0, eng2Y = 0.0;
                float ydotX = 0.0, yengX = 0.0, ydotY = 0.0, yengY = 0.0;
                float hdotX = 0.0, hengX = 0.0, hdotY = 0.0, hengY = 0.0;
                float n1X = 0.0, n1Y = 0.0, n2X = 0.0, n2Y = 0.0;
                [loop] for (int sy = -2; sy <= 2; ++sy)
                {
                    int py = p.y + sy;
                    if (py < 0 || py >= Render.y) continue;
                    int rowIdx = (lc.y + sy) * 12 + lc.x;
                    [loop] for (int sx = -2; sx <= 2; ++sx)
                    {
                        int px = p.x + sx;
                        if (px < 0 || px >= Render.x) continue;
                        int i0 = rowIdx + sx;
                        float4 d0v = PrepHistDiff[i0];
                        if (d0v.w <= 0.05) continue;
                        float dz0 = abs(PrepZ[i0] - zSelf) / zTol;
                        float dv0 = length(PrepVel[i0] - vel) / lfVelTol;
                        if (dz0 * dz0 + dv0 * dv0 > 1.38) continue;
                        float3 dc0 = d0v.xyz - dMean;
                        float3 yc0 = PrepYcc[i0] - yMean5;
                        float3 hc0 = (PrepYcc[i0] - d0v.xyz) - hMean5;
                        float de0 = dot(dc0 * dc0, cw);
                        float ye0 = dot(yc0 * yc0, cw);
                        float he0 = dot(hc0 * hc0, cw);
                        if (sx < 2 && (px + 1) < Render.x)
                        {
                            int iR = i0 + 1;
                            float4 dRv = PrepHistDiff[iR];
                            float dzR = abs(PrepZ[iR] - zSelf) / zTol;
                            float dvR = length(PrepVel[iR] - vel) / lfVelTol;
                            if (dRv.w > 0.05 && dzR * dzR + dvR * dvR <= 1.38)
                            {
                                float3 dcR = dRv.xyz - dMean;
                                float3 ycR = PrepYcc[iR] - yMean5;
                                float3 hcR = (PrepYcc[iR] - dRv.xyz) - hMean5;
                                dot1X += dot(dc0 * dcR, cw);
                                eng1X += 0.5 * (de0 + dot(dcR * dcR, cw));
                                ydotX += dot(yc0 * ycR, cw);
                                yengX += 0.5 * (ye0 + dot(ycR * ycR, cw));
                                hdotX += dot(hc0 * hcR, cw);
                                hengX += 0.5 * (he0 + dot(hcR * hcR, cw));
                                n1X += 1.0;
                            }
                        }
                        if (sx < 1 && (px + 2) < Render.x)
                        {
                            int iR2 = i0 + 2;
                            float4 dR2 = PrepHistDiff[iR2];
                            float dzR2 = abs(PrepZ[iR2] - zSelf) / zTol;
                            float dvR2 = length(PrepVel[iR2] - vel) / lfVelTol;
                            if (dR2.w > 0.05 && dzR2 * dzR2 + dvR2 * dvR2 <= 1.38)
                            {
                                float3 dcR2 = dR2.xyz - dMean;
                                dot2X += dot(dc0 * dcR2, cw);
                                eng2X += 0.5 * (de0 + dot(dcR2 * dcR2, cw));
                                n2X += 1.0;
                            }
                        }
                        if (sy < 2 && (py + 1) < Render.y)
                        {
                            int iD = i0 + 12;
                            float4 dDv = PrepHistDiff[iD];
                            float dzD = abs(PrepZ[iD] - zSelf) / zTol;
                            float dvD = length(PrepVel[iD] - vel) / lfVelTol;
                            if (dDv.w > 0.05 && dzD * dzD + dvD * dvD <= 1.38)
                            {
                                float3 dcD = dDv.xyz - dMean;
                                float3 ycD = PrepYcc[iD] - yMean5;
                                float3 hcD = (PrepYcc[iD] - dDv.xyz) - hMean5;
                                dot1Y += dot(dc0 * dcD, cw);
                                eng1Y += 0.5 * (de0 + dot(dcD * dcD, cw));
                                ydotY += dot(yc0 * ycD, cw);
                                yengY += 0.5 * (ye0 + dot(ycD * ycD, cw));
                                hdotY += dot(hc0 * hcD, cw);
                                hengY += 0.5 * (he0 + dot(hcD * hcD, cw));
                                n1Y += 1.0;
                            }
                        }
                        if (sy < 1 && (py + 2) < Render.y)
                        {
                            int iD2 = i0 + 24;
                            float4 dD2 = PrepHistDiff[iD2];
                            float dzD2 = abs(PrepZ[iD2] - zSelf) / zTol;
                            float dvD2 = length(PrepVel[iD2] - vel) / lfVelTol;
                            if (dD2.w > 0.05 && dzD2 * dzD2 + dvD2 * dvD2 <= 1.38)
                            {
                                float3 dcD2 = dD2.xyz - dMean;
                                dot2Y += dot(dc0 * dcD2, cw);
                                eng2Y += 0.5 * (de0 + dot(dcD2 * dcD2, cw));
                                n2Y += 1.0;
                            }
                        }
                    }
                }
                float r1X = (n1X >= 6.0 && eng1X > 1e-5) ? (dot1X / eng1X) : 0.0;
                float r2X = (n2X >= 5.0 && eng2X > 1e-5) ? (dot2X / eng2X) : 0.0;
                float r1Y = (n1Y >= 6.0 && eng1Y > 1e-5) ? (dot1Y / eng1Y) : 0.0;
                float r2Y = (n2Y >= 5.0 && eng2Y > 1e-5) ? (dot2Y / eng2Y) : 0.0;
                float y1X = (n1X >= 6.0 && yengX > 1e-5) ? (ydotX / yengX) : 0.0;
                float y1Y = (n1Y >= 6.0 && yengY > 1e-5) ? (ydotY / yengY) : 0.0;
                float h1X = (n1X >= 6.0 && hengX > 1e-5) ? (hdotX / hengX) : 0.0;
                float h1Y = (n1Y >= 6.0 && hengY > 1e-5) ? (hdotY / hengY) : 0.0;
                float inputCoh = max(y1X, y1Y);
                float noiseDrop = min(h1X - y1X, h1Y - y1Y);
                bool cleanInput = (inputCoh > 0.26) && (noiseDrop < 0.22);
                bool axisXFresh = (r1X > 0.25) && (r2X > 0.18) && ((r1X + r2X) > 0.52);
                bool axisYFresh = (r1Y > 0.25) && (r2Y > 0.18) && ((r1Y + r2Y) > 0.52);
                bool cohFreshOk = (axisXFresh || axisYFresh) && cleanInput;
                bool cohPromOk  = cohFreshOk;
                bool cohFlushOk = (((r1X > 0.18) && (r2X > 0.12)) || ((r1Y > 0.18) && (r2Y > 0.12))) &&
                                  (inputCoh > 0.20) && (noiseDrop < 0.26);
                if (!selfConfirmed && !cohFreshOk && !(prePromote && cohPromOk))
                    statClean = false;
                if (statClean && !selfConfirmed)
                {
                    float4 hs0 = HistStat.SampleLevel(LinearClamp, sampleUv, 0);
                    statClean = hs0.x < 0.05;
                }
                if (statClean && ReactiveAmount > 0.0)
                {
                    float rMax = 0.0;
                    [loop] for (int ry = -1; ry <= 1; ++ry)
                        [loop] for (int rx = -1; rx <= 1; ++rx)
                            rMax = max(rMax, ReactiveMask[clamp(p + int2(rx, ry), 0, Render - 1)]);
                    reactClean = (rMax * ReactiveAmount) < 0.04;
                }
                if (statClean && reactClean && (cohFlushOk || cohFreshOk || cohPromOk))
                {
                    float3 boxPos = 0.0;
                    float3 boxNeg = 0.0;
                    float boxErrSum = 0.0;
                    float3 accCurSum = 0.0;
                    float3 accHistSum = 0.0;
                    float patchPeakAcc = 0.0;
                    float boxN = 0.0;
                    float minDispMass = 1e9;
                    [loop] for (int by = -1; by <= 1; ++by)
                    {
                        int rowIdx = (lc.y + by) * 12 + lc.x;
                        [loop] for (int bx = -1; bx <= 1; ++bx)
                        {
                            int idx = rowIdx + bx;
                            if (PrepHistDiff[idx].w <= 0.05) continue;
                            float dzN = abs(PrepZ[idx] - zSelf) / zTol;
                            float dvN = length(PrepVel[idx] - vel) / lfVelTol;
                            if (dzN * dzN + dvN * dvN > 1.38) continue;
                            int2 rq = clamp(p + int2(bx, by), 0, Render - 1);
                            float2 suv = (float2(rq) + 0.5 - Jitter) * InvRender + PrepVel[idx] * InvDisplay;
                            float2 dPos = suv * float2(Display) - 0.5;
                            int2 d0 = int2(floor(dPos));
                            float3 bMin = 1e9, bMax = -1e9;
                            float3 cellHistAcc = 0.0;
                            float cellPeakAcc = 0.0;
                            [unroll] for (int bt = 0; bt < 4; ++bt)
                            {
                                int2 dp = clamp(d0 + int2(bt & 1, bt >> 1), 0, Display - 1);
                                float4 hc = HistColor[dp];
                                minDispMass = min(minDispMass, hc.a);
                                float3 hAcc = max(0.0, hc.rgb);
                                cellPeakAcc = max(cellPeakAcc, max(hAcc.x, max(hAcc.y, hAcc.z)));
                                cellHistAcc += 0.25 * hAcc;
                                float3 hy = ToYCoCg(AccumToTone(hAcc));
                                bMin = min(bMin, hy);
                                bMax = max(bMax, hy);
                            }
                            patchPeakAcc = max(patchPeakAcc, cellPeakAcc);
                            float3 ny = PrepYcc[idx];
                            accCurSum += ToneToAccum(max(0.0, FromYCoCg(ny)));
                            accHistSum += cellHistAcc;
                            float3 over  = max(0.0, ny - bMax);
                            float3 under = max(0.0, bMin - ny);
                            bool allowNeg = selfConfirmed || (cellPeakAcc < 2.20);
                            if (!allowNeg) under = 0.0;
                            boxPos += float3(over.x > 0.055, over.y > 0.055, over.z > 0.055);
                            boxNeg += float3(under.x > 0.055, under.y > 0.055, under.z > 0.055);
                            boxErrSum += sqrt(dot(over * over + under * under, cw));
                            boxN += 1.0;
                        }
                    }
                    float invBoxN = boxN > 0.5 ? rcp(boxN) : 0.0;
                    float boxMaxDir = max(max(boxPos.x, boxNeg.x), max(max(boxPos.y, boxNeg.y), max(boxPos.z, boxNeg.z)));
                    float avgBoxErr = boxErrSum * invBoxN;
                    float3 accCurYcc  = ToYCoCg(AccumToTone(accCurSum * invBoxN));
                    float3 accHistYcc = ToYCoCg(AccumToTone(accHistSum * invBoxN));
                    float accMeanShift = sqrt(dot((accCurYcc - accHistYcc) * (accCurYcc - accHistYcc), cw));
                    bool accMoved = selfConfirmed || (accMeanShift > (hasCand ? 0.010 : 0.018));
                    bool contrastRatioOk = selfConfirmed || (patchPeakAcc < 2.20) || (sdHc > 0.45 * sdYc);
                    bool dispConverged = screenConfirmed || (minDispMass >= 1.8);
                    boxFreshOk = statClean && cohFreshOk && dispConverged && accMoved && contrastRatioOk && (boxMaxDir >= 1.5 && avgBoxErr > 0.025);
                    boxConfOk  = statClean && cohPromOk  && (boxMaxDir >= 1.5 && avgBoxErr > 0.020);
                    boxFlushOk = cohFlushOk && (boxMaxDir >= 1.0 && avgBoxErr > 0.016);
                }
            }
            bool freshHit   = statClean && reactClean && preFresh   && boxFreshOk;
            bool nbrPromote = statClean && reactClean && prePromote && boxConfOk;
            if (freshHit || nbrPromote)
            {
                if (selfConfirmed && freshHit)
                {
                    nextScroll = 63u;
                }
                else if (nbrPromote)
                {
                    nextScroll = max(nextScroll, 34u);
                }
                else
                {
                    if      (prevCand >= 13u) nextScroll = 63u;
                    else if (prevCand >= 7u)  nextScroll = 18u;
                    else if (prevCand >= 1u)  nextScroll = 12u;
                    else                      nextScroll = 6u;
                }
            }
            // Only flush history when confirmed AND genuinely jumping outside the 2x2
            // display-res history box on this frame: frozen/static 1-px neon tubes & brake
            // lights see boxFlushOk == false and stay razor-sharp!
            if ((screenConfirmed || nextScroll >= 22u) && boxFlushOk)
                scrollChg = rawScrollChg * matureGate * ChangeStrength * 0.94;
        }
    }

    // 3) Verified stationary thin depth mixture (masts, wires, chain-link fences) with
    //    7-bit area-scaled temporal memory (mixMem) so sub-pixel horizontal wires missed
    //    across long Halton streaks stay protected while flushing on Frame 0 for motion/flash.
    float staticMix = 0.0;
    uint nextMixMem = 0u;
    // OpenSO (360Hz-safe): static geometry snaps to exact 0.0 via the 0.003 px deadzone; keep
    // stillBaseOk tight (< 0.006) so slow moving wings/Sims at 300+ fps never arm skyThin/mixMem on the sky.
    bool stillBaseOk = !Reset && lightChg < 0.05 && disocc < 0.15 && max(maxSpd3, maxPrevSpd) < 0.006;
    bool stillMixOk = stillBaseOk && translucent < 0.01;
    [branch] if (stillMixOk)
    {
        float stillFade = 1.0 - smoothstep(0.003, 0.006, max(maxSpd3, maxPrevSpd));
        // Solid 2D foreground surfaces (highway signs, building faces, bridge decks) must
        // NEVER inherit staticMix from thin trusses/cranes/piers crossing BEHIND them!
        bool solidX = (abs(PrepZ[center - 1] - zSelf) < zTol) || (abs(PrepZ[center + 1] - zSelf) < zTol);
        bool solidY = (abs(PrepZ[center - 12] - zSelf) < zTol) || (abs(PrepZ[center + 12] - zSelf) < zTol);
        bool solidForeground = (zSelf < 0.98 * FarZ) && ((zSelf - zNear) < zTol) && solidX && solidY;
        [branch] if (!solidForeground && (zFar - zNear) > DepthTol * zNear + 0.03)
        {
            float splitZ = sqrt(zNear * zFar);
            float turnsX = 0.0, turnsY = 0.0, turnsD = 0.0;
            [unroll] for (int ty = -1; ty <= 1; ++ty)
            {
                int rowIdx = (lc.y + ty) * 12 + lc.x;
                [unroll] for (int tx = -1; tx <= 1; ++tx)
                {
                    int idx = rowIdx + tx;
                    bool nearC = PrepZ[idx] < splitZ;
                    turnsX += float((PrepZ[idx - 1] < splitZ) != nearC && (PrepZ[idx + 1] < splitZ) != nearC);
                    turnsY += float((PrepZ[idx - 12] < splitZ) != nearC && (PrepZ[idx + 12] < splitZ) != nearC);
                    turnsD += float((PrepZ[idx - 13] < splitZ) != nearC && (PrepZ[idx + 13] < splitZ) != nearC) +
                              float((PrepZ[idx - 11] < splitZ) != nearC && (PrepZ[idx + 11] < splitZ) != nearC);
                }
            }
            bool interleaved = (turnsX >= 1.0 && turnsY >= 1.0) || (max(turnsX, turnsY) >= 2.0) || (turnsD >= 2.0);
            // Require at least one depth reversal (thin wire, pole, mast, twig) on sky edges
            // so solid rectangular sign borders, building roofs & tree trunks never bypass
            // ClipToBox and freeze stale headlights or Day<->Night halos along their borders.
            bool skyThin = (zFar >= 0.98 * FarZ) && ((turnsX + turnsY + turnsD) >= 1.0);
            if (interleaved || skyThin)
            {
                staticMix = stillFade;
                // Bridge a full scale-aware Halton jitter cycle (8*area phases: 32 at 2x,
                // 72 at 3x) so sub-pixel horizontal overhead wires hit only once per cycle
                // never drop staticMix and get erased by ClipToBox, while flushing on Frame 0
                // for any motion or lighting flash via stillBaseOk.
                nextMixMem = uint(clamp(round(10.0 * prepArea), 18.0, 96.0));
            }
        }
        if (!solidForeground && nextMixMem == 0u && prevMixMem > 0u)
        {
            nextMixMem = prevMixMem - 1u;
            staticMix = max(staticMix, stillFade * saturate(float(prevMixMem) / 4.0));
        }
    }
    else if (stillBaseOk && prevMixMem > 0u)
    {
        // A 1-frame raindrop passing over a static wire disables staticMix for that frame
        // without wiping out the wire's multi-frame mixMem protection.
        nextMixMem = prevMixMem - 1u;
    }

    // 3b) Stochastic motion-noise estimator (curSpd >= 0.25 only, pure 5x5 LDS, zero extra
    //     texture fetches): centered innovation std sqrt(Var(Input - Hist)) cancels surface
    //     texture/checkerboard contrast even on checkerboard edges; planar depth extrapolation
    //     follows tilted perspective floors cleanly without merging silhouette layers; centered
    //     5x5 bipolar density + low Lag-1 autocorrelation separate stochastic RT noise from
    //     panning neon tubes, LED tickers, raindrops, and clean edges.
    float motionNoise = 0.0;
    // OpenSO (Vista designer's patch for this game): the motion-noise estimator is off.
    [branch] if (false && !Reset && curSpd >= 0.25 && disocc < 0.45 && translucent <= 0.005 && (maxHd9 - minHd9) > 0.030)
    {
        float3 hdSum = 0.0, hdSq = 0.0;
        float mnN = 0.0;
        [loop] for (int my = -2; my <= 2; ++my)
        {
            int py = p.y + my;
            if (py < 0 || py >= Render.y) continue;
            int rIdx = (lc.y + my) * 12 + lc.x;
            [unroll] for (int mx = -2; mx <= 2; ++mx)
            {
                int px = p.x + mx;
                if (px < 0 || px >= Render.x) continue;
                int cIdx = rIdx + mx;
                float4 hc = PrepHistDiff[cIdx];
                float dTol = 2.0 * zTol * max(1.0, float(max(abs(mx), abs(my))));
                if (hc.w <= 0.05 || abs(PrepZ[cIdx] - zSelf) > dTol || length(PrepVel[cIdx] - vel) > lfVelTol)
                    continue;
                hdSum += hc.xyz;
                hdSq  += hc.xyz * hc.xyz;
                mnN   += 1.0;
            }
        }
        if (mnN >= 8.0)
        {
            float invN = rcp(mnN);
            float3 hdMean = hdSum * invN;
            float3 hdVar = max(0.0, hdSq * invN - hdMean * hdMean);
            float hdStd = sqrt(hdVar.x + 0.72 * (hdVar.y + hdVar.z));
            if (hdStd > 0.028)
            {
                float covX = 0.0, varX = 0.0, covY = 0.0, varY = 0.0;
                float posN = 0.0, negN = 0.0;
                [loop] for (int ny = -2; ny <= 2; ++ny)
                {
                    int py = p.y + ny;
                    if (py < 0 || py >= Render.y) continue;
                    int rIdx = (lc.y + ny) * 12 + lc.x;
                    [unroll] for (int nx = -2; nx <= 2; ++nx)
                    {
                        int px = p.x + nx;
                        if (px < 0 || px >= Render.x) continue;
                        int cIdx = rIdx + nx;
                        float4 hc = PrepHistDiff[cIdx];
                        float dTol = 2.0 * zTol * max(1.0, float(max(abs(nx), abs(ny))));
                        if (hc.w <= 0.05 || abs(PrepZ[cIdx] - zSelf) > dTol || length(PrepVel[cIdx] - vel) > lfVelTol)
                            continue;
                        float3 dc = hc.xyz - hdMean;
                        float domD = abs(dc.x) >= max(abs(dc.y), abs(dc.z)) * 0.85 ? dc.x :
                                     (abs(dc.y) >= abs(dc.z) ? dc.y * 0.85 : dc.z * 0.85);
                        posN += float(domD >  0.014);
                        negN += float(domD < -0.014);
                        float dc2 = dot(dc, dc);
                        if (nx < 2 && px + 1 < Render.x)
                        {
                            float4 hr = PrepHistDiff[cIdx + 1];
                            float dTolR = 2.0 * zTol * max(1.0, float(max(abs(nx + 1), abs(ny))));
                            if (hr.w > 0.05 && abs(PrepZ[cIdx + 1] - zSelf) <= dTolR && length(PrepVel[cIdx + 1] - vel) <= lfVelTol)
                            {
                                float3 dr = hr.xyz - hdMean;
                                covX += dot(dc, dr);
                                varX += 0.5 * (dc2 + dot(dr, dr));
                            }
                        }
                        if (ny < 2 && py + 1 < Render.y)
                        {
                            float4 hb = PrepHistDiff[cIdx + 12];
                            float dTolB = 2.0 * zTol * max(1.0, float(max(abs(nx), abs(ny + 1))));
                            if (hb.w > 0.05 && abs(PrepZ[cIdx + 12] - zSelf) <= dTolB && length(PrepVel[cIdx + 12] - vel) <= lfVelTol)
                            {
                                float3 db = hb.xyz - hdMean;
                                covY += dot(dc, db);
                                varY += 0.5 * (dc2 + dot(db, db));
                            }
                        }
                    }
                }
                float r1Abs = max(varX > 1e-6 ? abs(covX) / varX : 1.0, varY > 1e-6 ? abs(covY) / varY : 1.0);
                float decorr = 1.0 - smoothstep(0.24, 0.46, r1Abs);
                float bipFrac = smoothstep(0.18, 0.30, min(posN, negN) * invN);
                motionNoise = smoothstep(0.028, 0.080, hdStd) *
                              bipFrac *
                              decorr *
                              smoothstep(0.25, 0.80, curSpd);
            }
        }
    }

    // 4) Pack NextObs (zero extra color loads, zero extra memory: 6-bit scrollMem [0..5],
    //    7-bit mixMem [6..12], 10-bit qPeak [13..22], 1-bit valid [23], 7-bit qSpd [24..30]).
    {
        uint qPeak = min(1023u, uint(round(saturate(nextPeak) * 1023.0)));
        // Preserve any real motion above the 0.003 px static deadzone at high refresh rates.
        uint qSpd  = curSpd > 0.003 ? max(1u, min(127u, uint(round(16.0 * log2(1.0 + curSpd))))) : 0u;
        NextObsOut[p] = uint2(asuint(LoadInputDepth(p)), (nextScroll & 63u) | ((nextMixMem & 127u) << 6) | (qPeak << 13) | (1u << 23) | (qSpd << 24));
    }

    float auxW = translucent > 0.005 ? -translucent : (curSpd >= 0.25 ? motionNoise : staticMix);
    EvidenceOut[p] = float4(max(disocc, max(lightChg, scrollChg)), rawGap, contrastPeak, auxW);
}

#else
// ===========================================================================
// PASS 2: ResolveCS (display resolution, 8x8 tile, compact 14x14 LDS < 8 KiB)
// ===========================================================================

#ifdef VISTA3_OPENSO
RWTexture2D<unorm float4> Output : register(u0); // OpenSO: gamma-encoded RGBA8
#else
RWTexture2D<float4> Output    : register(u0);
#endif
RWTexture2D<float4> NextColor : register(u1);
RWTexture2D<float4> NextStat  : register(u2);

groupshared float4 TileAccumZ[196]; // rgb: ToAccum(K=4), w: linear depth z
groupshared float2 TileVel[196];    // display px/frame velocity
groupshared float4 TileEvid[196];   // x: max(disocc, lightChg), y: raw signedGap, z: contrastPeak, w: +staticMix / -translucent

float ToneLuma(float3 acc)
{
    return ToYCoCg(AccumToTone(acc)).x;
}

// Sharpened 5-tap Catmull-Rom (c = HistorySharpness) + zero-extra-tap 1-texel
// fractional Laplacian blur compensation + 2x2 deringing clamp.
float4 FetchHistorySharpened(float2 pos, float noiseDamp, bool pureBilinear, out float2 fracOffset)
{
    float2 base = floor(pos - 0.5) + 0.5;
    float2 f = pos - base;
    fracOffset = f;

    int2 b = int2(base);
    int2 lim = Display - 1;
    float4 c00 = HistColor[clamp(b + int2(0, 0), 0, lim)];
    float4 c10 = HistColor[clamp(b + int2(1, 0), 0, lim)];
    float4 c01 = HistColor[clamp(b + int2(0, 1), 0, lim)];
    float4 c11 = HistColor[clamp(b + int2(1, 1), 0, lim)];

    float mass = lerp(lerp(c00.a, c10.a, f.x), lerp(c01.a, c11.a, f.x), f.y);
    if (all(f < 1e-4))
        return float4(c00.rgb, mass);
    // Pure bilinear on open sky domes skips 5-tap sharpening and prevents repeated
    // sharpening/BlurComp feedback from amplifying sky dither into Turing ripples.
    if (pureBilinear)
    {
        float3 bil = lerp(lerp(c00.rgb, c10.rgb, f.x), lerp(c01.rgb, c11.rgb, f.x), f.y);
        return float4(max(0.0, bil), mass);
    }

    // Precompute deringing bounds and inner average before the 5-tap Catmull-Rom fetches
    // so c00..c11 don't stay live across all 5 SampleLevel taps (saves VGPRs at peak).
    float3 mn = min(min(c00.rgb, c10.rgb), min(c01.rgb, c11.rgb));
    float3 mx = max(max(c00.rgb, c10.rgb), max(c01.rgb, c11.rgb));
    float3 inner = 0.25 * (c00.rgb + c10.rgb + c01.rgb + c11.rgb);

    float2 f2 = f * f;
    float2 f3 = f2 * f;
    float c = lerp(HistorySharpness, min(HistorySharpness, 0.20), noiseDamp);
    float2 w0 = -c * f3 + 2.0 * c * f2 - c * f;
    float2 w1 = (2.0 - c) * f3 - (3.0 - c) * f2 + 1.0;
    float2 w2 = -(2.0 - c) * f3 + (3.0 - 2.0 * c) * f2 + c * f;
    float2 w3 = c * f3 - c * f2;
    float2 w12 = w1 + w2;

    float2 tc0 = (base - 1.0) * InvDisplay;
    float2 tc3 = (base + 2.0) * InvDisplay;
    float2 tc12 = (base + w2 / w12) * InvDisplay;

    float3 sMid = HistColor.SampleLevel(LinearClamp, tc12, 0).rgb;
    float3 sTop = HistColor.SampleLevel(LinearClamp, float2(tc12.x, tc0.y), 0).rgb;
    float3 sBot = HistColor.SampleLevel(LinearClamp, float2(tc12.x, tc3.y), 0).rgb;
    float3 sLft = HistColor.SampleLevel(LinearClamp, float2(tc0.x, tc12.y), 0).rgb;
    float3 sRgt = HistColor.SampleLevel(LinearClamp, float2(tc3.x, tc12.y), 0).rgb;

    float wm = w12.x * w12.y;
    float wt = w12.x * w0.y;
    float wb = w12.x * w3.y;
    float wl = w0.x * w12.y;
    float wr = w3.x * w12.y;
    float3 rgb = (sMid * wm + sTop * wt + sBot * wb + sLft * wl + sRgt * wr) / (wm + wt + wb + wl + wr);

    // Zero-extra-tap 1-texel fractional Laplacian blur compensation (cancels 1x MTF droop;
    // damped on stochastic noisy moving pixels so multi-frame reprojection never forms rings).
    float effBlurComp = BlurComp * (1.0 - noiseDamp);
    if (effBlurComp > 0.001)
    {
        float3 outer = 0.25 * (sTop + sBot + sLft + sRgt);
        float3 cross = 0.5 * (inner + outer);
        float fracFactor = f.x * (1.0 - f.x) + f.y * (1.0 - f.y);
        rgb += effBlurComp * fracFactor * (rgb - cross);
    }

    rgb = clamp(rgb, mn, mx);
    return float4(max(0.0, rgb), mass);
}

// Fresh-pixel two-surface linear-separator sub-pixel edge seed (3x3 local support
// with continuous Sobel normal: handles curved heads, shoulders & thin walking limbs
// while running ~2.8x faster than a 5x5 pass, and rejects 1-px thin wires/blades).
bool TryTwoSurfaceEdgeSeed(int center, int stride, float2 grid, int2 cell, float2 scale, out float3 edgeColor)
{
    edgeColor = 0.0;
    float zLo = 1e30, zHi = 0.0;
    float yLo = 1e30, yHi = -1e30;
    float4 az9[9];
    float y9[9];
    [unroll] for (int j = 0; j < 9; ++j)
    {
        int idx = center + (j / 3 - 1) * stride + (j % 3 - 1);
        float4 az = TileAccumZ[idx];
        float y = ToneLuma(az.rgb);
        az9[j] = az;
        y9[j] = y;
        zLo = min(zLo, az.w); zHi = max(zHi, az.w);
        yLo = min(yLo, y);    yHi = max(yHi, y);
    }

    bool depthEdge = (zHi - zLo) > 0.05 * zLo + 0.02;
    bool lumaEdge = !depthEdge && (yHi - yLo) > 0.08;
    if (!depthEdge && !lumaEdge) return false;

    float split = depthEdge ? sqrt(zLo * zHi) : 0.5 * (yLo + yHi);
    float span = depthEdge ? max(zHi - zLo, 1e-4) : max(yHi - yLo, 1e-4);
    float s9[9];
    float nN = 0.0, nF = 0.0;
    [unroll] for (int k0 = 0; k0 < 9; ++k0)
    {
        float key = depthEdge ? az9[k0].w : y9[k0];
        if (key < split) nN += 1.0;
        else             nF += 1.0;
        s9[k0] = saturate((key - split) / (0.35 * span) + 0.5);
    }
    if (nN < 2.0 || nF < 2.0) return false;

    // Continuous 3x3 Sobel normal (avoids staircase angle quantization on diagonal limbs).
    float gx = (s9[2] + 2.0 * s9[5] + s9[8]) - (s9[0] + 2.0 * s9[3] + s9[6]);
    float gy = (s9[6] + 2.0 * s9[7] + s9[8]) - (s9[0] + 2.0 * s9[1] + s9[2]);
    float2 n = float2(gx, gy);
    float nLen = length(n);
    if (nLen < 1e-3) return false;
    n /= nLen;

    float nearMax = -1e9, farMin = 1e9;
    float3 cN = 0.0, cF = 0.0;
    float3 lN = 1e9, hN = -1e9, lF = 1e9, hF = -1e9;
    float wN = 0.0, wF = 0.0;
    float kLoN = 1e30, kHiN = -1e30, kLoF = 1e30, kHiF = -1e30;

    [unroll] for (int k2 = 0; k2 < 9; ++k2)
    {
        int kx2 = k2 % 3 - 1;
        int ky2 = k2 / 3 - 1;
        float2 d = float2(cell + int2(kx2, ky2)) - grid;
        float t = dot(d, n);
        float4 az = az9[k2];
        float3 c = az.rgb;
        float w = exp(-1.8 * dot(d, d));
        float key = depthEdge ? az.w : y9[k2];
        if (key < split)
        {
            nearMax = max(nearMax, t);
            cN += w * c; wN += w;
            kLoN = min(kLoN, key); kHiN = max(kHiN, key);
            lN = min(lN, c); hN = max(hN, c);
        }
        else
        {
            farMin = min(farMin, t);
            cF += w * c; wF += w;
            kLoF = min(kLoF, key); kHiF = max(kHiF, key);
            lF = min(lF, c); hF = max(hF, c);
        }
    }

    float gap = kLoF - kHiN;
    bool flatSides = depthEdge || (max(kHiN - kLoN, kHiF - kLoF) < 0.5 * gap);
    if (!flatSides || nearMax >= farMin + 0.06 || wN <= 1e-4 || wF <= 1e-4) return false;

    float edgeAt = 0.5 * (nearMax + farMin);
    float footprint = abs(n.x) / scale.x + abs(n.y) / scale.y;
    float farCover = saturate(0.5 - edgeAt / max(footprint, 1e-5));
    cN /= wN;
    cF /= wF;
    if (all(lN <= hN)) cN = clamp(cN, lN, hN);
    if (all(lF <= hF)) cF = clamp(cF, lF, hF);
    edgeColor = lerp(cN, cF, farCover);
    return true;
}

[numthreads(8, 8, 1)]
void ResolveCS(uint3 tid : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint lane : SV_GroupIndex)
{
    int2 p = int2(tid.xy);
    int2 tile = int2(gid.xy) * 8;
    float2 scale = float2(Display) * InvRender;
    float area = scale.x * scale.y;
    float maxScale = max(scale.x, scale.y);
    float invPreExp = rcp(PreExposure);

    // Exact render footprint of this 8x8 display tile + 2-cell halo (<= 12x12 = 144 slots).
    int2 first = int2(floor((float2(tile) + 0.5) / scale + Jitter));
    int2 last  = int2(floor((float2(min(tile + 7, Display - 1)) + 0.5) / scale + Jitter));
    int2 origin = first - 2;
    int2 size = (last - first + 1) + 4;
    uint count = uint(size.x * size.y);

    for (uint i = lane; i < count; i += 64u)
    {
        int2 loc = int2(i % uint(size.x), i / uint(size.x));
        int2 q = clamp(origin + loc, 0, Render - 1);
        float3 hdr = max(0.0, LoadInputColor(q) * invPreExp);
        TileAccumZ[i] = float4(ToAccum(hdr), LinearDepth(LoadInputDepth(q)));
        float2 vq = LoadInputMotion(q) * MotionPixels;
        TileVel[i] = (dot(vq, vq) < 0.003 * 0.003) ? 0.0 : vq;
        TileEvid[i] = PrepEvidence[q];
    }
    GroupMemoryBarrierWithGroupSync();

    if (any(p >= Display)) return;

    float2 grid = (float2(p) + 0.5) / scale + Jitter - 0.5;
    int2 cell = int2(floor(grid + 0.5));
    int2 base = int2(floor(grid));
    float2 f2 = grid - float2(base);
    int stride = size.x;
    int center = (cell.y - origin.y) * stride + (cell.x - origin.x);

    // -----------------------------------------------------------------------
    // 1) Single-pass separable 3x3 [0, 1) tonemapped YCoCg moments + 1D ridge detection
    //    (eliminates 8 redundant AccumToTone/YCoCg conversions and 3 exp() ops per pixel).
    float2 cellOff = float2(cell) - grid;
    float inv2Mom = -0.5 / (0.85 * 0.85);
    float3 mxD = float3(cellOff.x - 1.0, cellOff.x, cellOff.x + 1.0);
    float3 myD = float3(cellOff.y - 1.0, cellOff.y, cellOff.y + 1.0);
    float3 mxW = exp((mxD * mxD) * inv2Mom);
    float3 myW = exp((myD * myD) * inv2Mom);

    float4 azCenter = TileAccumZ[center];
    float3 centerYcc = ToYCoCg(AccumToTone(azCenter.rgb));
    float wC = mxW.y * myW.y;
    float3 m1 = wC * centerYcc;
    float3 m2 = wC * centerYcc * centerYcc;
    float mW = wC;
    float3 min9 = centerYcc, max9 = centerYcc;
    float rawRidge = 0.0;

    static const int2 PairOff[4] = { int2(1, 0), int2(0, 1), int2(1, 1), int2(1, -1) };
    [unroll] for (int pr = 0; pr < 4; ++pr)
    {
        int2 po = PairOff[pr];
        int oStep = po.y * stride + po.x;
        float3 yA = ToYCoCg(AccumToTone(TileAccumZ[center - oStep].rgb));
        float3 yB = ToYCoCg(AccumToTone(TileAccumZ[center + oStep].rgb));
        float wA = mxW[1 - po.x] * myW[1 - po.y];
        float wB = mxW[1 + po.x] * myW[1 + po.y];
        m1 += wA * yA + wB * yB;
        m2 += wA * (yA * yA) + wB * (yB * yB);
        mW += wA + wB;
        min9 = min(min9, min(yA, yB));
        max9 = max(max9, max(yA, yB));
        float3 d1 = centerYcc - yA;
        float3 d2 = centerYcc - yB;
        if (dot(d1, d2) > 0.0)
            rawRidge = max(rawRidge, min(length(d1), length(d2)));
    }

    float3 mu = m1 / max(mW, 1e-6);
    float3 sd = sqrt(max(0.0, m2 / max(mW, 1e-6) - mu * mu));
    float ridge = smoothstep(0.012, 0.048, rawRidge);

    // 2x2 bracketing depths, motion & PrepEvidence (keep only scalar depths live here;
    // Section 4 reloads 2x2 colors from LDS only on the <5% immature pixels -> saves 4 vec4 VGPRs).
    int bIdx = (base.y - origin.y) * stride + (base.x - origin.x);
    float z00 = TileAccumZ[bIdx].w;
    float z10 = TileAccumZ[bIdx + 1].w;
    float z01 = TileAccumZ[bIdx + stride].w;
    float z11 = TileAccumZ[bIdx + stride + 1].w;

    float zNear2 = min(min(z00, z10), min(z01, z11));
    float zFar2  = max(max(z00, z10), max(z01, z11));
    float2 v00 = TileVel[bIdx];
    float2 v10 = TileVel[bIdx + 1];
    float2 v01 = TileVel[bIdx + stride];
    float2 v11 = TileVel[bIdx + stride + 1];
    float2 velBilinear = lerp(lerp(v00, v10, f2.x), lerp(v01, v11, f2.x), f2.y);
    float2 vMin2 = min(min(v00, v10), min(v01, v11));
    float2 vMax2 = max(max(v00, v10), max(v01, v11));
    float velShear = length(vMax2 - vMin2);

    float4 ev00 = TileEvid[bIdx];
    float4 ev10 = TileEvid[bIdx + 1];
    float4 ev01 = TileEvid[bIdx + stride];
    float4 ev11 = TileEvid[bIdx + stride + 1];
    float4 evCenter = TileEvid[center];
    float4 evidBil = lerp(lerp(ev00, ev10, f2.x), lerp(ev01, ev11, f2.x), f2.y);
    // Preserve 1-render-px-wide disocclusion wakes (e.g., 2 px/frame walking silhouettes
    // at 2x Perf) and sharp scroll/flash boundaries without bilinearly diluting them in half.
    float zOwn = azCenter.w;
    float zTolOwn = DepthTol * zOwn + 0.03;
    float splitZ2 = sqrt(zNear2 * zFar2);
    bool depthEdge2x2 = (zFar2 - zNear2) > DepthTol * zNear2 + 0.02;
    bool solidTrailingEdge = false;
    float2 velocity = velBilinear;
    // OpenSO (Vista designer, moving silhouettes): unify velocity, disocc, gapCorr, and signCoh on a single
    // sub-cell foreground/background side decision across depthEdge2x2. Solid silhouettes (nNear2 >= 2) split
    // cleanly at fgCov >= 0.50 (never dragging Sim velocity or disocc=0 into background pixels outside the
    // silhouette, eliminating the outer fizzly fringe); 1-px thin features (nNear2 == 1) keep 0.72*maxScale.
    float disocc  = max(evidBil.x, evCenter.x);
    float gapCorr = evidBil.y;
    float gapSumSigned = ev00.y + ev10.y + ev01.y + ev11.y;
    float gapSumAbs = abs(ev00.y) + abs(ev10.y) + abs(ev01.y) + abs(ev11.y);
    bool onFgEdge = false;
    float movingEdgeGap = 0.0;
    if (depthEdge2x2)
    {
        float2 velNear2 = v00;
        int2 qNear2 = base;
        float zN = z00;
        if (z10 < zN) { zN = z10; velNear2 = v10; qNear2 = base + int2(1, 0); }
        if (z01 < zN) { zN = z01; velNear2 = v01; qNear2 = base + int2(0, 1); }
        if (z11 < zN) { zN = z11; velNear2 = v11; qNear2 = base + int2(1, 1); }

        float2 velFar2 = v00;
        float zF = z00;
        if (z10 > zF) { zF = z10; velFar2 = v10; }
        if (z01 > zF) { zF = z01; velFar2 = v01; }
        if (z11 > zF) { zF = z11; velFar2 = v11; }

        float2 velOwn = TileVel[center];
        float2 relVel = velNear2 - velFar2;
        float ownGapPx = length(relVel);
        float2 dFromNear = (grid - float2(qNear2)) * scale;
        float nearDistPx = length(dFromNear);
        float fg00 = float(z00 < splitZ2), fg10 = float(z10 < splitZ2);
        float fg01 = float(z01 < splitZ2), fg11 = float(z11 < splitZ2);
        int nNear2 = int(fg00 + fg10 + fg01 + fg11);
        float fgCov = lerp(lerp(fg00, fg10, f2.x), lerp(fg01, fg11, f2.x), f2.y);

        bool isBgCell = (zOwn - zN) > DepthTol * zN + 0.02;
        bool trailingBg = ownGapPx > 0.003 && (dot(dFromNear, relVel) > 0.0 || evCenter.x > 0.35);
        bool solidTrailing = (nNear2 >= 2) && trailingBg;
        solidTrailingEdge = isBgCell && solidTrailing;

        // Keep the 1-px anti-aliased silhouette edge attached to foreground velocity (prevents 540p
        // stairsteps on moving Sims), while backing off cleanly on trailing wakes and beyond 0.72*maxScale.
        onFgEdge = !(isBgCell && trailingBg) && !(isBgCell && ownGapPx > 0.003 && nearDistPx > 0.72 * maxScale);
        velocity = onFgEdge ? velNear2 : (isBgCell ? velOwn : velFar2);
        if (!onFgEdge) movingEdgeGap = ownGapPx;

        float zRef    = onFgEdge ? zNear2 : zFar2;
        float zTolRef = DepthTol * zRef + 0.03;
        float w00 = (1.0 - f2.x) * (1.0 - f2.y) * float(abs(z00 - zRef) <= zTolRef);
        float w10 = f2.x         * (1.0 - f2.y) * float(abs(z10 - zRef) <= zTolRef);
        float w01 = (1.0 - f2.x) * f2.y         * float(abs(z01 - zRef) <= zTolRef);
        float w11 = f2.x         * f2.y         * float(abs(z11 - zRef) <= zTolRef);
        float wSum = w00 + w10 + w01 + w11;
        bool centerMatchesRef = abs(zOwn - zRef) <= zTolRef;
        float dBil = wSum > 1e-4 ? (w00 * ev00.x + w10 * ev10.x + w01 * ev01.x + w11 * ev11.x) / wSum : (centerMatchesRef ? evCenter.x : 0.0);
        float gBil = wSum > 1e-4 ? (w00 * ev00.y + w10 * ev10.y + w01 * ev01.y + w11 * ev11.y) / wSum : (centerMatchesRef ? evCenter.y : 0.0);
        disocc  = centerMatchesRef ? max(dBil, evCenter.x) : dBil;
        gapCorr = gBil;
        gapSumSigned = w00 * ev00.y + w10 * ev10.y + w01 * ev01.y + w11 * ev11.y;
        gapSumAbs    = w00 * abs(ev00.y) + w10 * abs(ev10.y) + w01 * abs(ev01.y) + w11 * abs(ev11.y);
    }
    float sdColor = max(sd.x, length(sd.yz) * 0.85);
    float contrastPeak = max(sdColor, max(evCenter.z, evidBil.z));

    // Decode reactive translucency smoothly (bilinear + center, no 6x6 max halo at 3x UP).
    // For staticMix, preserve center-cell sky-backed wires/fences, and guard bilinear
    // neighbor dilation by depth so a solid foreground highway sign NEVER inherits
    // staticMix from a thin gantry truss, crane leg, or bridge pier crossing behind it.
    float translucentRaw = saturate(max(-evidBil.w, -evCenter.w * 0.75));
    // At high upscale ratios (2x..3x), keep ~1-2 frames of temporal smoothing on reactive
    // particles/motes so coarse jitter doesn't make glowing orbs jump wildly every frame.
    float translucent = translucentRaw * lerp(0.92, 0.55, saturate((maxScale - 1.0) * 0.5));
    float sm00 = (z00 <= zOwn + zTolOwn) ? max(0.0, ev00.w) : 0.0;
    float sm10 = (z10 <= zOwn + zTolOwn) ? max(0.0, ev10.w) : 0.0;
    float sm01 = (z01 <= zOwn + zTolOwn) ? max(0.0, ev01.w) : 0.0;
    float sm11 = (z11 <= zOwn + zTolOwn) ? max(0.0, ev11.w) : 0.0;
    float smBil = lerp(lerp(sm00, sm10, f2.x), lerp(sm01, sm11, f2.x), f2.y);
    float staticMix = translucentRaw > 0.005 ? 0.0 : saturate(max(evCenter.w, smBil));

    // 2x2 sign coherence of gapCorr: ~1.0 on coherent lighting/reflection/screen shifts,
    // ~0.0 on jitter-phase flips across static 1-px windows, speculars, text & wires.
    float signCoh = smoothstep(0.20, 0.70, abs(gapSumSigned) / max(gapSumAbs, 1e-4));

    // Velocity selection: bilinear on smooth surfaces; tight 2x2 foreground dilation on
    // depth edges (no 3x3 over-dilation or invalid half-velocity lerp on moving silhouettes).
    float speedPx = length(velocity);
    // Disjoint decode of Evidence.w: +staticMix when stationary (speed < 0.20),
    // +motionNoise when moving (speed >= 0.25), -translucent for reactive masks.
    float motionNoise = 0.0;
    if (speedPx >= 0.25)
    {
        staticMix = 0.0;
        if (translucentRaw <= 0.005)
        {
            float mn00 = (abs(z00 - zOwn) <= zTolOwn) ? max(0.0, ev00.w) : 0.0;
            float mn10 = (abs(z10 - zOwn) <= zTolOwn) ? max(0.0, ev10.w) : 0.0;
            float mn01 = (abs(z01 - zOwn) <= zTolOwn) ? max(0.0, ev01.w) : 0.0;
            float mn11 = (abs(z11 - zOwn) <= zTolOwn) ? max(0.0, ev11.w) : 0.0;
            float mnBil = lerp(lerp(mn00, mn10, f2.x), lerp(mn01, mn11, f2.x), f2.y);
            motionNoise = saturate(max(evCenter.w, mnBil)) * smoothstep(0.25, 0.80, speedPx);
        }
    }

    // -----------------------------------------------------------------------
    // 2) Separable narrow jittered splat (6 exp() ops instead of 9; 4x4 Lanczos-2
    //    is evaluated lazily in Section 4 only for fresh/immature pixels).
    float sigmaBase = lerp(SigmaMin, max(SigmaMin, 0.35), saturate(maxScale - 1.0)); // OpenSO: 0.40 upstream; sharper static detail at low render scales
    float sigmaMove = max(sigmaBase, 0.24 * maxScale);
    float sigmaSplat = lerp(sigmaBase, sigmaMove, saturate(speedPx / 1.0));
    float inv2Sig2 = -0.5 / (sigmaSplat * sigmaSplat);
    float3 sxD = mxD * scale.x;
    float3 syD = myD * scale.y;
    float3 sxW = exp((sxD * sxD) * inv2Sig2);
    float3 syW = exp((syD * syD) * inv2Sig2);
    float sxSum = sxW.x + sxW.y + sxW.z;
    float splatW = sxSum * (syW.x + syW.y + syW.z);
    float3 splatSum =
        syW.x * (sxW.x * TileAccumZ[center - stride - 1].rgb + sxW.y * TileAccumZ[center - stride].rgb + sxW.z * TileAccumZ[center - stride + 1].rgb) +
        syW.y * (sxW.x * TileAccumZ[center - 1].rgb          + sxW.y * azCenter.rgb                    + sxW.z * TileAccumZ[center + 1].rgb) +
        syW.z * (sxW.x * TileAccumZ[center + stride - 1].rgb + sxW.y * TileAccumZ[center + stride].rgb + sxW.z * TileAccumZ[center + stride + 1].rgb);
    float3 splatAccum = splatW > 1e-5 ? splatSum / splatW : azCenter.rgb;
    float frameWeight = 1.0 / area;
    float dep = min(splatW / (2.0 * PI * sigmaSplat * sigmaSplat), 1.05);

    // -----------------------------------------------------------------------
    // 3) History reprojection, bias-free staleness, adaptive clip & trust.
    float2 prevPos = float2(p) + 0.5 + velocity;
    bool valid = !Reset && all(prevPos >= 0.5) && all(prevPos <= float2(Display) - 0.5);

    float3 histAccum = splatAccum;
    float effMass = 0.0;
    float nextBlur = 0.0;
    float lockStrength = ridge * 0.40 * (1.0 - disocc) * (1.0 - translucent);
    float nextBias = 0.0;
    float nextResidual = 0.0;
    float robust = 1.0;
    float calmBlend = 1.0;

    float maxSamples = FramesN0 * lerp(1.0, 2.5, staticMix);

    bool isSky = (zOwn >= 0.98 * FarZ) || (depthEdge2x2 && !onFgEdge && zFar2 >= 0.98 * FarZ);
    if (isSky && disocc > 0.05) staticMix = 0.0;
    // Pure open sky (no nearby foreground geometry or thin-foliage staticMix): use pure-bilinear
    // reprojection and disable thin-feature lock here to stop sky Turing ripples and rotating star
    // trails, while keeping sharp Catmull-Rom on slow foreground pans and full lock on tree gaps.
    bool isPureSky = (zOwn >= 0.98 * FarZ) && (zNear2 >= 0.98 * FarZ) && (staticMix < 0.01);
    // Pure bilinear only on ultra-slow open-sky drift (<0.08 px/frame, e.g. rotating sky dome
    // at 240-360 Hz where blurTrust never decays and repeated sharpening grows Turing ripples);
    // fast camera pans across starry/cloudy skies keep sharp Catmull-Rom + BlurComp.
    bool skyDrift = isPureSky && speedPx < 0.08;

    [branch] if (valid && disocc < 0.98 && translucent < 0.98)
    {
        float4 hRaw;
        float4 hStat;
        float2 fracOff = 0.0;
        [branch] if (all(velocity == 0.0))
        {
            hRaw = HistColor[p];
            hStat = HistStat[p];
        }
        else
        {
            hRaw = FetchHistorySharpened(prevPos, motionNoise, skyDrift, fracOff);
            hStat = HistStat.SampleLevel(LinearClamp, prevPos * InvDisplay, 0);
        }

        float storedM = max(0.0, hRaw.a);
        if (storedM > 1e-5)
        {
            float3 histToneYcc = ToYCoCg(AccumToTone(max(0.0, hRaw.rgb)));

            // Display-resolution linear-EMA staleness & contrast-bounded jitter-bias baseline:
            // Because HistStat[p] is point-loaded when stationary (zero bilinear diffusion),
            // dispBias converges cleanly on 1-px bright windows, barcodes, text & speculars,
            // making E[nextResidual - dispBias] == 0 identically while staying ~0 on smooth
            // walls/puddles (contrastPeak ~ 0) and moving/scrolling screens.
            float biasBound = 0.65 * contrastPeak;
            float activeBias = clamp(hStat.z, -biasBound, biasBound);
            // Smooth surfaces & coherent changes (drifting clouds, screens, lighting) keep
            // snappy 0.22 residual EMA; only incoherent Halton-phase jitter on high-contrast
            // fine geometry averages over a longer scale-matched window (~0.165 at 2x, ~0.11 at 3x).
            float areaDecayExp = 4.0 / max(4.0, area);
            float fineRes = smoothstep(0.025, 0.075, contrastPeak) * (1.0 - signCoh);
            float resAlpha = lerp(0.22, 0.22 * clamp(3.0 / max(3.0, area), 0.50, 1.0), fineRes);
            nextResidual = lerp(hStat.w, gapCorr, resAlpha);

            float lumaScale = 0.35 + 1.15 * sqrt(max(0.0, mu.x));
            float noiseIncoh = motionNoise * (1.0 - 0.5 * signCoh);
            float normDenom = 0.48 * contrastPeak + NoiseFloor * lumaScale + 0.18 * noiseIncoh;
            float resErr = abs(nextResidual - activeBias);
            float gapErr = abs(gapCorr - activeBias);
            float resScore = resErr / normDenom;
            float abruptScore = (gapErr * 0.36 * signCoh * signCoh) / normDenom;
            float rawChange = max(resScore, abruptScore);
            float rawSustained = resScore;
            if (staticMix > 0.25 && resErr < 0.035 + 0.22 * contrastPeak)
            {
                rawChange = max(0.0, rawChange - 2.5 * staticMix);
                rawSustained = max(0.0, rawSustained - 2.5 * staticMix);
            }
            float changeScore = rawChange * ChangeStrength;
            float sustainedChg = rawSustained * ChangeStrength;

            // Learn jitter-bias baseline cleanly so high-contrast static barcodes, text charts
            // & specular lattices never deadlock, while hard cuts (changeScore > 2.6) pause learning.
            float biasLearn = saturate(2.60 - changeScore) * (1.0 - disocc) * (1.0 - translucent) * saturate(storedM / 2.0);
            nextBias = clamp(lerp(activeBias, gapCorr, min(0.15, BiasRate * 3.0) * biasLearn), -biasBound, biasBound);

            // OpenSO (moving silhouettes): restrict background-only clipping strictly to trailing wakes
            // (solidTrailingEdge or strong disocc) so smooth AA edges stay anti-aliased while trailing wakes flush cleanly.
            bool bgNextToMover = solidTrailingEdge || (depthEdge2x2 && !onFgEdge && disocc > 0.25);
            float moveEdgeMask = bgNextToMover ? (1.0 - max(smoothstep(0.003, 0.009, movingEdgeGap), smoothstep(0.25, 0.55, disocc))) : 1.0;

            float cutScore = max(0.0, changeScore - 0.24);
            float changeTrust = rcp(1.0 + 1.25 * cutScore * cutScore);
            float steady = saturate(1.75 - changeScore) * (1.0 - disocc) * (1.0 - translucent);
            float clipSteady = saturate(1.35 - changeScore) * (1.0 - disocc) * (1.0 - translucent);
            float settled = saturate(storedM / 3.0);
            float stillW = exp(-dot(velocity, velocity) / 0.16) * moveEdgeMask;

            // Thin-feature lock with 2-hit temporal-gap confirmation + HDR-safe hold plateau:
            // OpenSO: also reject orphaned 1x1 locks left on flat road/sky (sdColor < 0.008 & ridge < 0.05)
            // after a moving character leaves, preventing floating 1x1 speckles in uniform backgrounds.
            bool orphanLock = (sdColor < 0.008) && (ridge < 0.05) && (length(histToneYcc - mu) > 0.05);
            float skyLockMask = ((isPureSky || orphanLock) ? 0.0 : 1.0) * moveEdgeMask;
            float lockContrast = smoothstep(0.005, 0.014, contrastPeak);
            float prevLockVal = hStat.y;
            bool wasConfirmed = prevLockVal >= 0.48;
            bool calmConfirmed = wasConfirmed && speedPx < 0.006;
            float lockChg = calmConfirmed ? sustainedChg : changeScore;
            float prevLockGate = saturate(1.35 - lockChg) * (1.0 - disocc) * (1.0 - translucent) * lockContrast * skyLockMask;
            float prevCalmChg = (calmConfirmed ? sustainedChg : changeScore) * (1.0 - max(staticMix, float(wasConfirmed) * prevLockGate) * 0.85);
            float lockCalm = (1.0 - smoothstep(0.003, 0.010, speedPx)) *
                             saturate(1.0 - max(0.0, prevCalmChg - 0.12) * 2.5) *
                             (1.0 - disocc) * (1.0 - translucent) * settled * skyLockMask;
            float obsWeight = lerp(areaDecayExp, 1.0, saturate(dep / max(frameWeight, 0.05)));
            float confirmDecay = wasConfirmed ? pow(max(LockDecay, 0.990), obsWeight) : max(LockDecay, 0.92);
            float effLockDecay = lerp(LockDecay, confirmDecay, lockCalm);
            float lockSurvive = (calmConfirmed ? (saturate(1.50 - sustainedChg) * (1.0 - disocc) * lockContrast)
                                               : (steady * (1.0 - disocc))) * skyLockMask;
            float decayedLock = prevLockVal * effLockDecay * lockSurvive;
            float ridgeHit = ridge * (1.0 - disocc) * (1.0 - translucent) * skyLockMask;
            float nextLock = decayedLock;
            if (ridgeHit > 0.15)
            {
                float confirmTarget = lerp(0.86, 1.0, ridgeHit);
                if (decayedLock >= 0.48)
                    nextLock = max(decayedLock, confirmTarget);
                else if (decayedLock >= 0.08 && prevLockVal < 0.39)
                    // 2nd jitter hit after at least one miss frame (genuine persistent thin stroke!):
                    nextLock = confirmTarget;
                else if (prevLockVal >= 0.39)
                    // Consecutive hit (raindrop frames 1-3: 0.40 -> 0.43 -> 0.46 < 0.48; 4+ frames confirm):
                    nextLock = (prevLockVal + 0.03 >= 0.48) ? confirmTarget : (prevLockVal + 0.03);
                else
                    // 1st hit: arm candidate sentinel at 0.40 without activating lockHold yet.
                    nextLock = 0.40;
            }
            lockStrength = saturate(nextLock);
            float lockGate = prevLockGate;
            float lockConf = smoothstep(0.47, 0.62, lockStrength);
            float lockHold = lockConf * lockGate;
            changeTrust = lerp(changeTrust, 1.0, lockConf * 0.92 * lockGate);

            // Strictly stationary AND genuinely unchanging pixels earn deep convergence
            // (~35-63 samples on static wires, fences, barcodes & confirmed thin strokes).
            float effCalmChg = ((lockHold > 0.5 && speedPx < 0.006) ? sustainedChg : changeScore) * (1.0 - max(staticMix, lockHold) * 0.85);
            float stillSteady = (1.0 - smoothstep(0.003, 0.010, speedPx)) *
                                saturate(1.0 - max(0.0, effCalmChg - 0.12) * 2.5) *
                                (1.0 - disocc) * (1.0 - translucent) * settled * moveEdgeMask;
            float deepHold = max(stillSteady, lockCalm * lockConf);
            float fineStillBoost = max(staticMix, stillSteady * lockConf);
            maxSamples = FramesN0 * lerp(1.0, 2.2, deepHold) * lerp(1.0, 1.8, fineStillBoost);

            // Adaptive variance clip box in [0, 1) tonemapped YCoCg (tight 0.0002 floor for dark scenes).
            // On coherent moving thin bars (car grilles, panning trim) with no disocclusion and
            // low sustained change, keep gamma smooth instead of collapsing to GammaMin on jitter misses.
            float moveRidgeSteady = ridge * saturate(1.20 - sustainedChg) * (1.0 - disocc) * (1.0 - translucent) * 0.72;
            float gamma = lerp(GammaMin, GammaSteady, max(clipSteady, moveRidgeSteady) * settled);
            gamma = lerp(gamma, GammaStill, max(stillW * clipSteady * settled, noiseIncoh * (1.0 - disocc) * (1.0 - translucent)));
            float3 lo = mu - gamma * sd - 0.0002;
            float3 hi = mu + gamma * sd + 0.0002;

            // Only bound overshoot on unsteady moving surfaces or strong coherent lighting
            // shifts (keeps steady stationary barcodes, HDR edges & pipes free from dithering;
            // relaxed on incoherent stochastic RT noise so single-frame noise never clips history).
            // OpenSO (Vista designer's patch for this game): the signCoh gate, so incoherent aliasing in camera motion is not snapped to the hull
            float boundWeight = max(saturate(speedPx / BoundSpeed) * saturate(1.0 - 1.5 * steady) * smoothstep(0.25, 0.70, signCoh) * (1.0 - noiseIncoh),
                                    smoothstep(0.85, 1.85, changeScore) * smoothstep(0.55, 0.85, signCoh));
            if (boundWeight > 0.01)
            {
                float3 hullMargin = (max9 - min9) * HullMargin + 0.002;
                lo = lerp(lo, max(lo, min9 - hullMargin), boundWeight);
                hi = lerp(hi, min(hi, max9 + hullMargin), boundWeight);
            }

            // Background-only 3x3 clip box on bgNextToMover (<1% of pixels): clips stale foreground
            // Sim edge pixels left outside a moving silhouette straight onto the true background color.
            float3 bgMinYcc = 1e9, bgMaxYcc = -1e9;
            bool hasBgBox = false;
            [branch] if (bgNextToMover)
            {
                float zTolBg = DepthTol * zFar2 + 0.03;
                [unroll] for (int by = -1; by <= 1; ++by)
                {
                    int rowIdx = center + by * stride;
                    [unroll] for (int bx = -1; bx <= 1; ++bx)
                    {
                        float4 azb = TileAccumZ[rowIdx + bx];
                        if (abs(azb.w - zFar2) <= zTolBg)
                        {
                            float3 yb = ToYCoCg(AccumToTone(azb.rgb));
                            bgMinYcc = min(bgMinYcc, yb);
                            bgMaxYcc = max(bgMaxYcc, yb);
                            hasBgBox = true;
                        }
                    }
                }
                if (hasBgBox)
                {
                    float bgTight = 1.0 - moveEdgeMask;
                    float3 bgPad = (bgMaxYcc - bgMinYcc) * 0.10 + 0.008;
                    lo = lerp(lo, max(lo, bgMinYcc - bgPad), bgTight);
                    hi = lerp(hi, min(hi, bgMaxYcc + bgPad), bgTight);
                }
            }

            // Apply confirmed thin-feature lock in full 3D YCoCg toward converged history
            // (preserves near-isoluminant thin strands like blonde hair on skin as well as
            // luma ridges; zero hold on unconfirmed 1-3 frame raindrops; gated by lockGate).
            lo = min(lo, lerp(lo, histToneYcc, lockHold));
            hi = max(hi, lerp(hi, histToneYcc, lockHold));

            float3 clipped = ClipToBox(histToneYcc, lo, hi);

            if (staticMix > 0.01 && !hasBgBox)
                clipped = lerp(clipped, histToneYcc, staticMix * saturate(1.5 - 1.5 * changeScore) * (1.0 - disocc) * (1.0 - translucent));

            float3 clipDenom = hasBgBox ? ((bgMaxYcc - bgMinYcc) * 0.5 + 0.012) : (sd + 0.012);
            float clipSteadyW = hasBgBox ? (steady * moveEdgeMask) : steady;
            float clipDist = length((histToneYcc - clipped) / clipDenom);
            float clipTrust = rcp(1.0 + ClipTrustK * (1.0 - 0.85 * clipSteadyW) * clipDist * clipDist);

            // 1x resampling blur budget: crisp decay at Native AA (area = 1), scaled by area
            // on upscaled rigid surfaces so panning detail accumulates without smearing;
            // non-rigid/shearing object motion (swaying grass blades, wind-blown leaves,
            // moving character limbs) boosts stepBlur so multi-frame Catmull-Rom shear never
            // ghosts, with zero impact on stationary detail (fracOff == 0) or rigid pans!
            // OpenSO (Vista designer's patch for this game): 0.04..0.45, so rigid zoom / orbit velocity gradients keep their history
            // (moving silhouettes): no shear boost across a depth edge, where the velocity gap is two surfaces, not shear
            float shearBoost = depthEdge2x2 ? 1.0 : lerp(1.0, 2.5, smoothstep(0.35, 1.50, velShear));
            float stepBlur = (fracOff.x * (1.0 - fracOff.x) + fracOff.y * (1.0 - fracOff.y)) * ResampleBlur * shearBoost;
            float blur = hStat.x + stepBlur;
            float budget = BlurBudget * lerp(1.0, area * maxScale, steady) * lerp(1.0, 14.0, motionNoise);
            float blurTrust = exp(-blur / max(budget, 1e-4));

            float geoTrust = 1.0 - disocc;
            effMass = min(storedM, maxSamples) * geoTrust * changeTrust * clipTrust * blurTrust;

            // Exact old-frame fraction cap for reactive translucents (rain, steam, VFX),
            // hard disocclusions, and high-confidence coherent change/video cuts:
            // confirmed thin-feature locks use sustainedChg so 1-frame raindrops crossing
            // Sora/RAMEN never flush their mature history, while real video cuts flush immediately.
            // On solid moving silhouettes' trailing wakes (solidTrailingEdge), flush partial
            // disocclusion cleanly so curved edge reconstruction runs without dithery trails.
            float rejChg = (lockHold > 0.5 && speedPx < 0.006) ? sustainedChg : changeScore;
            float changeRej = smoothstep(1.35, 3.0, rejChg) * (1.0 - lockHold * 0.85) * 0.90;
            float disoccRej = solidTrailingEdge ? smoothstep(0.22, 0.72, disocc) : smoothstep(0.45, 0.92, disocc);
            float instantRej = max(max(translucent, disoccRej), changeRej);
            if (instantRej > 0.005)
            {
                float oldFrames = (1.0 - instantRej) / max(instantRej, 1e-5);
                effMass = min(effMass, max(dep, frameWeight) * oldFrames);
            }

            bool wasClipped = any(abs(clipped - histToneYcc) > 1e-6);
            histAccum = wasClipped ? ToneToAccum(max(0.0, FromYCoCg(clipped))) : max(0.0, hRaw.rgb);
            nextBlur = blur;

            // Gentle isolated-glint Huber damping on mature strictly stationary pixels:
            // suppresses 1-frame bright specular/window-edge pops without slowing coherent shifts.
            float dev = gapErr / (0.45 * contrastPeak + 0.025);
            float glintGate = stillSteady * (1.0 - signCoh);
            robust = lerp(1.0, rcp(1.0 + (dev / 3.0) * (dev / 3.0)), glintGate);

            // Symmetric steady-state jitter damping on converged stationary thin strokes
            // (neon letters RAMEN/Sora/Luna), depth-interleaved wire lattices (fences),
            // and stationary HDR emitters (tunnel fluorescent lights, streetlamps):
            // scales BOTH hits and misses equally -> cuts flicker with ZERO brightness bias
            // (never dims rare hits on thin HDR neon tubes) and disengages immediately on
            // sweeping headlights or moving lighting via stillSteady.
            float mScale = sqrt(areaDecayExp);
            float hdrStill = smoothstep(0.80, 1.80, Peak(histAccum)) * stillSteady * saturate((storedM - 6.0 * mScale) / (8.0 * mScale));
            float calmFineHold = max(stillSteady * max(staticMix, lockConf) * saturate((storedM - 10.0 * mScale) / (10.0 * mScale)), hdrStill);
            float calmFloor = lerp(0.52, 0.44, saturate((area - 4.0) / 5.0));
            calmBlend = lerp(1.0, calmFloor, calmFineHold);
        }
    }

    // -----------------------------------------------------------------------
    // 4) Lazy spatial reconstruction (clamped 4x4 Lanczos-2 + two-surface edge seed):
    //    skipped on converged clean pixels; also active on stochastic noisy moving pixels
    //    so 1-spp fireflies receive mean-preserving spatial reconstruction + uniform
    //    frameWeight instead of spiky nearest-neighbor dep injections.
    float maturity = saturate(effMass / lerp(1.5, 2.5, saturate(maxScale - 1.0)));
    float splatMix = maturity * (1.0 - motionNoise);
    float3 reconAccum = splatAccum;
    [branch] if (splatMix < 0.999)
    {
        float3 lSum = 0.0;
        float lW = 0.0;
        float wx[4], wy[4];
        [unroll] for (int li = 0; li < 4; ++li)
        {
            float dx = float(base.x + li - 1) - grid.x;
            float dy = float(base.y + li - 1) - grid.y;
            wx[li] = Lanczos2Sq(dx * dx);
            wy[li] = Lanczos2Sq(dy * dy);
        }
        float rowW = wx[0] + wx[1] + wx[2] + wx[3];
        [unroll] for (int ly = 0; ly < 4; ++ly)
        {
            int rowBase = (base.y + ly - 1 - origin.y) * stride + (base.x - 1 - origin.x);
            float3 rowC = wx[0] * TileAccumZ[rowBase + 0].rgb
                        + wx[1] * TileAccumZ[rowBase + 1].rgb
                        + wx[2] * TileAccumZ[rowBase + 2].rgb
                        + wx[3] * TileAccumZ[rowBase + 3].rgb;
            lSum += wy[ly] * rowC;
            lW += wy[ly] * rowW;
        }
        float3 c00 = TileAccumZ[bIdx].rgb;
        float3 c10 = TileAccumZ[bIdx + 1].rgb;
        float3 c01 = TileAccumZ[bIdx + stride].rgb;
        float3 c11 = TileAccumZ[bIdx + stride + 1].rgb;
        float3 lMin = min(min(c00, c10), min(c01, c11));
        float3 lMax = max(max(c00, c10), max(c01, c11));
        reconAccum = lW > 1e-5 ? clamp(lSum / lW, lMin, lMax) : azCenter.rgb;

        [branch] if (EdgeSeed > 0.0 && area > 1.01 && maturity < 0.65 && translucent < 0.1)
        {
            float3 edgeColor;
            if (TryTwoSurfaceEdgeSeed(center, stride, grid, cell, scale, edgeColor))
            {
                float seedW = saturate(depthEdge2x2 ? EdgeSeed * 1.15 : EdgeSeed);
                reconAccum = lerp(reconAccum, edgeColor, seedW * (1.0 - maturity));
            }
        }
    }

    // -----------------------------------------------------------------------
    // 5) Progressive blend & state update.
    float3 feed = lerp(reconAccum, splatAccum, splatMix);
    float wNoise = lerp(frameWeight, max(dep, frameWeight), 1.0 - maturity);
    float wCur = lerp(lerp(max(dep, frameWeight), wNoise, motionNoise), dep, splatMix) * robust;
    float wBlend = wCur * calmBlend;
    float t = effMass > 1e-5 ? wBlend / (wBlend + effMass) : 1.0;

    float3 resolved = effMass > 1e-5 ? lerp(histAccum, feed, t) : reconAccum;
    float nextM = effMass > 1e-5 ? min(effMass + wCur, maxSamples) : frameWeight;
    nextBlur = effMass > 1e-5 ? lerp(nextBlur, 0.0, t) : 0.0;
    if (effMass <= 1e-5) { nextResidual = 0.0; nextBias = 0.0; }

    NextColor[p] = float4(resolved, nextM);
    NextStat[p]  = float4(nextBlur, lockStrength, nextBias, nextResidual);
#ifdef VISTA3_OPENSO
    Output[p]    = float4(LinearToSrgb(saturate(FromAccum(resolved) * PreExposure)), 1.0);
#else
    Output[p]    = float4(FromAccum(resolved) * PreExposure, 1.0);
#endif
}
#endif
