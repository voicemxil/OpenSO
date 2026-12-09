// VISTA v3 for OpenGL: fragment-shader port of vista3.hlsl (FSO.Windows/Rendering/Vista) built with
// VISTA3_OPENSO, which is Prism-Reconstruction-Lab PrismLab/shaders/vista3.hlsl @ 0c6417fb plus the
// "OpenSO:" changes marked there and here. The math is the HLSL's, line for line; only the plumbing differs:
//
// * Compute groupshared staging becomes a full-screen pass. PrepCS's LDS tile (PrepZ/PrepYcc/PrepVel/
//   PrepHistDiff/PrepPeak) and ResolveCS's (TileAccumZ/TileVel) only ever hold per-render-pixel values
//   at clamped coordinates, so VISTA_STAGE writes them once per render pixel and the main passes read
//   them at neighbour offsets (clamped, as the LDS loads were). TileEvid is PrepEvidence itself.
// * No float bit casts in GLSL 1.20 (ARB_shader_bit_encoding is missing on macOS's GL 2.1). PrevObs.x
//   held asuint(rawDepth) only to hand the float back, so Obs is RGBA32F: x = raw reverse-Z depth,
//   y/z = low/high 16 bits of the packed observation word (exact in fp32), decoded with uint ops.
// * No reactive mask in OpenSO (t3 was unbound and read 0), so ReactiveMask reads are 0.
// * HLSL smoothstep is evaluated by formula, and Vista calls it with edge0 > edge1 (rhoChg). GLSL leaves
//   that undefined, so everything goes through SStep, the same formula.
//
// The host prepends "#version" and the pass define: VISTA_STAGE (render res, 4 targets), VISTA_PREP
// (render res, 2 targets: Evidence RGBA16F, Obs RGBA32F) or VISTA_RESOLVE (display res, 3 targets:
// gamma RGBA8 output, NextColor RGBA16F, NextStat RGBA16F). FETCH(t, p) is texelFetch at level 0.

uniform ivec2 Render;
uniform ivec2 Display;
uniform vec2 InvRender;
uniform vec2 InvDisplay;
uniform vec2 Jitter;
uniform vec2 PreviousJitter;
uniform vec2 MotionPixels;
uniform float PreExposure;
uniform float NearZ;
uniform float FarZ;
uniform bool Reset;
uniform float SigmaMin;
uniform float HistorySharpness;
uniform float BlurComp;
uniform float FramesN0;
uniform float DepthTol;
uniform float NoiseFloor;
uniform float GammaMin;
uniform float GammaSteady;
uniform float GammaStill;
uniform float ClipTrustK;
uniform float ResampleBlur;
uniform float BlurBudget;
uniform float ChangeStrength;
uniform float BiasRate;
uniform float LockDecay;
uniform float EdgeSeed;
uniform float HullMargin; // OpenSO: motion bound clamp margin around the 3x3 hull (0.15 upstream)
uniform float BoundSpeed; // OpenSO: speed (px/frame) at which that clamp is at full strength (0.5 upstream)
uniform float ObsCarry;   // OpenSO: 1 on the first frame after a render-size change, see Prep
uniform float PopRule;    // OpenSO local tuning: 0 switches the static pop-in / pop-out rule off
uniform float SigmaUp;    // OpenSO local tuning: 0.40 literal in the HLSL (static splat sigma at >= 2x)
uniform float StillCap;   // OpenSO: weight of the still-surface rule on partially overlapped edge pixels
uniform float ReactiveAmount;
uniform float Pad0;

// OpenSO: the engine's scene colour (gamma-encoded RGBA8) and velocity MRT (rg = current - previous in
// UV, un-jittered; b = linear view distance / 800, the sky writes exactly 1).
uniform sampler2D InputColor;
uniform sampler2D InputVel;
uniform sampler2D HistColor;    // rgb: ToAccum(K=4), a: accumulated sample mass M (linear filtering)
uniform sampler2D HistStat;     // x: resample blur, y: lock, z: display-res jitter bias, w: raw signed luma residual
uniform sampler2D PrevObs;      // x: raw depth, y/z: packed word low/high 16 bits (see ObsBits)
uniform sampler2D PrepEvidence; // x: max(disocc, lightChg), y: raw signedGap, z: contrastPeak, w: +staticMix or -translucent
uniform sampler2D StageAZ;      // rgb: ToAccum(hdr), w: linear depth          (TileAccumZ, PrepZ)
uniform sampler2D StageYP;      // xyz: tonemapped YCoCg, w: PrepPeak          (PrepYcc, PrepPeak)
uniform sampler2D StageVel;     // xy: display px/frame velocity               (PrepVel, TileVel)
uniform sampler2D StageHD;      // PrepHistDiff

// ---------------------------------------------------------------------------
// Shared math & color-space transforms

const float PI = 3.14159265;

float Sat(float x) { return clamp(x, 0.0, 1.0); }
vec3 Sat(vec3 x) { return clamp(x, 0.0, 1.0); }
float SStep(float a, float b, float x)
{
    float t = Sat((x - a) / (b - a));
    return t * t * (3.0 - 2.0 * t);
}
ivec2 ClampRender(ivec2 q) { return ivec2(clamp(q.x, 0, Render.x - 1), clamp(q.y, 0, Render.y - 1)); }
ivec2 ClampDisplay(ivec2 q) { return ivec2(clamp(q.x, 0, Display.x - 1), clamp(q.y, 0, Display.y - 1)); }

float Peak(vec3 c) { return max(c.r, max(c.g, c.b)); }

// Soft-knee linear-light accumulation space (K = 4).
vec3 ToAccum(vec3 hdr)   { return hdr / (1.0 + 0.25 * Peak(hdr)); }
vec3 FromAccum(vec3 acc) { return acc / max(1e-4, 1.0 - 0.25 * Peak(acc)); }

// Exact Reinhard map hdr / (1 + Peak(hdr)) in [0, 1) from ToAccum space.
vec3 AccumToTone(vec3 acc)
{
    float m = Peak(acc);
    return acc / (max(1.0 - 0.25 * m, 1e-4) + m);
}
vec3 ToneToAccum(vec3 t)
{
    float m = Peak(t);
    return t / (max(1.0 - m, 1e-4) + 0.25 * m);
}

vec3 ToYCoCg(vec3 c)
{
    return vec3(0.25 * c.r + 0.5 * c.g + 0.25 * c.b,
                0.5 * c.r - 0.5 * c.b,
               -0.25 * c.r + 0.5 * c.g - 0.25 * c.b);
}
vec3 FromYCoCg(vec3 c)
{
    return vec3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z);
}

// Reverse-Z device depth (1 at NearZ, 0 at FarZ) -> linear view distance.
// OpenSO: clamped below half-float range (the stage targets are RGBA16F). Only the sky reaches it, and
// every depth goes through here, so current and previous depths stay comparable; sky tests use LIN_FAR.
#define LIN_FAR 60000.0
float LinearDepth(float d) { return min(NearZ * FarZ / (NearZ + d * (FarZ - NearZ)), LIN_FAR); }

// OpenSO: decode the engine's targets inline.
// Pad0 carries the velocity-grid / colour-grid ratio: 1, except under supersampling.
ivec2 VelTexel(ivec2 q) { return ivec2((vec2(q) + 0.5) * Pad0); }
vec3 SrgbToLinear(vec3 c)
{
    vec3 lo = c / 12.92;
    vec3 hi = pow(max((c + 0.055) / 1.055, 0.0), vec3(2.4));
    return vec3(c.r <= 0.04045 ? lo.r : hi.r, c.g <= 0.04045 ? lo.g : hi.g, c.b <= 0.04045 ? lo.b : hi.b);
}
vec3 LinearToSrgb(vec3 c)
{
    vec3 lo = c * 12.92;
    vec3 hi = 1.055 * pow(max(c, 0.0), vec3(1.0 / 2.4)) - 0.055;
    return vec3(c.r <= 0.0031308 ? lo.r : hi.r, c.g <= 0.0031308 ? lo.g : hi.g, c.b <= 0.0031308 ? lo.b : hi.b);
}
vec3 LoadInputColor(ivec2 q) { return SrgbToLinear(Sat(FETCH(InputColor, q).rgb)); }
// Linear distance / 800 -> reverse-Z device depth (the inverse of LinearDepth). The sky (b == 1) and
// unwritten pixels (0) go to d = 0, i.e. FarZ.
float LoadInputDepth(ivec2 q)
{
    float b = FETCH(InputVel, VelTexel(q)).b;
    if (b <= 1e-6 || b >= 0.9999) return 0.0;
    float z = b * 800.0;
    return Sat((NearZ * FarZ / max(z, NearZ) - NearZ) / (FarZ - NearZ));
}
vec2 LoadInputMotion(ivec2 q) { return FETCH(InputVel, VelTexel(q)).rg; }
// OpenSO binds no reactive mask (the D3D11 port leaves t3 null, which reads 0).
float ReactiveMaskAt(ivec2 q) { return 0.0; }

// Packed observation word (PrevObs.y in the HLSL): scrollMem(6) | mixMem(7)<<6 | qPeak(10)<<13 | valid<<23 | qSpd(7)<<24
uint ObsBits(vec4 o) { return uint(o.y) | (uint(o.z) << 16); }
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
vec3 ClipToBox(vec3 h, vec3 lo, vec3 hi)
{
    vec3 center = 0.5 * (lo + hi);
    vec3 extent = max(0.5 * (hi - lo), 1e-5);
    vec3 rel = (h - center) / extent;
    float m = max(abs(rel.x), max(abs(rel.y), abs(rel.z)));
    return m > 1.0 ? center + (h - center) / m : h;
}

// +-1 / +-2 axial offsets in the HLSL's order { -1, 1, -12, 12 } (left, right, up, down)
ivec2 AxisOff(int a) { return a == 0 ? ivec2(-1, 0) : (a == 1 ? ivec2(1, 0) : (a == 2 ? ivec2(0, -1) : ivec2(0, 1))); }

#if defined(VISTA_STAGE)
// ===========================================================================
// STAGE (render resolution): PrepCS's staging loop and ResolveCS's TileAccumZ/TileVel loads, once per
// render pixel. The values are bit-identical to what each workgroup computed into groupshared memory.
// ===========================================================================
void main()
{
    ivec2 q = ivec2(gl_FragCoord.xy);
    float invPreExp = 1.0 / PreExposure;
    vec3 hdr = max(vec3(0.0), LoadInputColor(q) * invPreExp);
    vec3 acc = ToAccum(hdr);
    vec3 tone = AccumToTone(acc);
    vec3 ycc = ToYCoCg(tone);
    float rawD = LoadInputDepth(q);
    float z = LinearDepth(rawD);
    vec2 vel = LoadInputMotion(q) * MotionPixels;
    // OpenSO: snap FP32/FP16 jitter-subtraction rounding noise (~0.0005-0.002 px on static geometry)
    // to exact zero while keeping subtle 300+ fps Sim breathing/turning motion (>= 0.003 px) live.
    if (dot(vel, vel) < 0.003 * 0.003) vel = vec2(0.0);

    vec4 diff = vec4(0.0);
    float qPeak = 0.0;
    if (!Reset)
    {
        vec2 sampleUv = (vec2(q) + 0.5 - Jitter) * InvRender + vel * InvDisplay;
        if (all(greaterThan(sampleUv, vec2(0.0))) && all(lessThan(sampleUv, vec2(1.0))))
        {
            vec4 h = texture2D(HistColor, sampleUv);
            if (h.a > 0.05)
            {
                vec3 hTone = AccumToTone(max(vec3(0.0), h.rgb));
                diff = vec4(ycc - ToYCoCg(hTone), h.a);
            }
        }
        uint qoy = ObsBits(FETCH(PrevObs, q));
        if (((qoy >> 23) & 1u) != 0u)
        {
            qPeak = DecodeObsPeak(qoy);
            // Pack confirmed scrollMem flag (>= 22) into sign bit of PrepPeak.
            if ((qoy & 63u) >= 22u)
                qPeak = -qPeak - 1e-4;
        }
    }
    gl_FragData[0] = vec4(acc, z);
    gl_FragData[1] = vec4(ycc, qPeak);
    gl_FragData[2] = vec4(vel, 0.0, 0.0);
    gl_FragData[3] = diff;
}

#elif defined(VISTA_PREP)
// ===========================================================================
// PASS 1: PrepCS (render resolution)
// ===========================================================================

ivec2 p;
float PrepZ(ivec2 r)        { return FETCH(StageAZ, ClampRender(r)).w; }
vec3  PrepYcc(ivec2 r)      { return FETCH(StageYP, ClampRender(r)).xyz; }
float PrepPeak(ivec2 r)     { return FETCH(StageYP, ClampRender(r)).w; }
vec2  PrepVel(ivec2 r)      { return FETCH(StageVel, ClampRender(r)).xy; }
vec4  PrepHistDiff(ivec2 r) { return FETCH(StageHD, ClampRender(r)); }

ivec2 OuterRing(int k)
{
    if (k == 0) return ivec2(-2, 0);
    if (k == 1) return ivec2(2, 0);
    if (k == 2) return ivec2(0, -2);
    if (k == 3) return ivec2(0, 2);
    if (k == 4) return ivec2(-2, -2);
    if (k == 5) return ivec2(2, -2);
    if (k == 6) return ivec2(-2, 2);
    return ivec2(2, 2);
}

void main()
{
    p = ivec2(gl_FragCoord.xy);
    vec2 scale = vec2(Display) * InvRender;
    float maxScale = max(scale.x, scale.y);

    float zSelf = PrepZ(p);
    vec2 vel = PrepVel(p);
    float curSpd = length(vel);
    float zTol = DepthTol * zSelf + 0.03;
    // OpenSO: fastest current motion among nearer 3x3 neighbours. When a pan starts suddenly, the
    // surface that just uncovered this pixel stored zero speed last frame, so the still-surface rule
    // below could not see it move away and its colour stayed in this pixel's (locked) history.
    float nearCurSpd = 0.0;
    for (int ny = -1; ny <= 1; ++ny)
        for (int nx = -1; nx <= 1; ++nx)
            if (PrepZ(p + ivec2(nx, ny)) < zSelf - zTol) nearCurSpd = max(nearCurSpd, length(PrepVel(p + ivec2(nx, ny))));

    // 1) Continuous geometric disocclusion + depth-compatible reprojection of
    //    the decaying spatial contrast peak from PrevObs.
    float disocc = 0.0;
    float maxPrevSpd = 0.0;
    float zPrevFar = 0.0, zPrevNear = 1e30, validSum = 0.0; // function scope: the pop-in rule below reads them
    float prevPeak = 0.0;
    uint  prevScroll = 0u;
    uint  prevMixMem = 0u;
    uint  nbrCand = 0u;
    vec2 sampleUv = (vec2(p) + 0.5 - Jitter) * InvRender + vel * InvDisplay;
    if (Reset || any(lessThanEqual(sampleUv, vec2(0.0))) || any(greaterThanEqual(sampleUv, vec2(1.0))))
    {
        disocc = 1.0;
    }
    else
    {
        vec2 prevGrid = sampleUv * vec2(Render) + PreviousJitter - 0.5;
        ivec2 b = ivec2(floor(prevGrid));
        vec2 f = prevGrid - vec2(b);

        float nearMovingMass = 0.0;
        float speedMismatchMass = 0.0;
        float maxDiffSpd = 0.0;
        float compatSum = 0.0;
        float peakSum = 0.0;

        for (int t = 0; t < 4; ++t)
        {
            ivec2 d = ivec2(t & 1, t >> 1);
            ivec2 pq = ClampRender(b + d);
            vec2 bw2 = mix(1.0 - f, f, vec2(d));
            float bw = bw2.x * bw2.y;
            vec4 po = FETCH(PrevObs, pq);
            uint poy = ObsBits(po);
            if (((poy >> 23) & 1u) == 0u) continue;

            float prevZ = LinearDepth(po.x);
            float prevSpd = DecodeObsSpeed(poy);
            validSum += bw;
            zPrevFar = max(zPrevFar, prevZ);
            zPrevNear = min(zPrevNear, prevZ);
            maxPrevSpd = max(maxPrevSpd, prevSpd);

            float nearFrac = SStep(0.65 * zTol, 1.5 * zTol, zSelf - prevZ);
            float diffSpd = abs(prevSpd - curSpd);
            maxDiffSpd = max(maxDiffSpd, diffSpd);
            float moveDiff = SStep(0.42, 1.25, diffSpd);
            float movePan  = SStep(0.60 * maxScale, 1.80 * maxScale, 0.5 * max(curSpd, prevSpd));
            float moveFrac = max(moveDiff, movePan);
            // OpenSO still-surface rule: gentle partial decay on silhouette jitter overlap
            // (preserving smooth temporal AA instead of flushing to 540p stairsteps), while
            // wholeDisocc below fires full 1.0 when all 2x2 previous taps were foreground.
            if (curSpd < 0.006)
            {
                float stillW = SStep(0.003, 0.009, max(prevSpd, nearCurSpd));
                moveFrac = max(moveFrac, StillCap * 0.45 * stillW);
            }
            nearMovingMass += bw * nearFrac * moveFrac;

            // OpenSO (Vista designer, moving silhouettes): far static background behind a moving character is not a speed mismatch
            if (curSpd > 1.5 && prevZ <= zSelf + 1.5 * zTol)
            {
                float sTol = max(0.9, 0.40 * max(curSpd, prevSpd));
                float sm = SStep(1.35, 2.4, diffSpd / sTol);
                speedMismatchMass += bw * sm;
            }

            bool sameDepth = abs(prevZ - zSelf) < 1.5 * zTol;
            bool stillRay = max(curSpd, prevSpd) < 0.006;
            if (sameDepth || stillRay)
            {
                peakSum += bw * DecodeObsPeak(poy);
                compatSum += bw;
            }
            if (sameDepth)
            {
                uint ps = poy & 63u;
                if (ps > 0u && ps < 22u)
                    nbrCand = max(nbrCand, ps);
            }
            if (stillRay)
                prevMixMem = max(prevMixMem, (poy >> 6) & 127u);
        }
        // Read confirmed scrollMem (>= 22) and self candidate strictly from co-located PrevObs[p].
        if (curSpd < 0.25)
        {
            vec4 poSelf = FETCH(PrevObs, p);
            uint poSelfY = ObsBits(poSelf);
            if (((poSelfY >> 23) & 1u) != 0u && abs(LinearDepth(poSelf.x) - zSelf) < 1.5 * zTol)
                prevScroll = poSelfY & 63u;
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
            float anyMove = max(SStep(0.35, 1.05, maxDiffSpd),
                                SStep(0.45 * maxScale, 1.35 * maxScale, max(curSpd, maxPrevSpd)));
            // OpenSO: full 1.0 disocclusion on genuine full-cell reveals (all 2x2 previous taps nearer)
            if (curSpd < 0.006) anyMove = max(anyMove, SStep(0.003, 0.010, max(maxPrevSpd, nearCurSpd)));
            float wholeDisocc = anyMove * SStep(0.85 * zTol, 1.85 * zTol, zSelf - zPrevFar);
            disocc = Sat(max(wholeDisocc, max(nearMovingMass, speedMismatchMass)));
        }
        if (compatSum > 0.20)
            prevPeak = peakSum / compatSum;
    }

    // 2) 3x3 depth- & motion-gated jitter-registered innovation + spatial luma contrast.
    float zNear = zSelf, zFar = zSelf;
    float maxSpd3 = curSpd;
    vec3 lfSum = vec3(0.0);
    float lfW = 0.0;
    vec3 yccM1 = vec3(0.0), yccM2 = vec3(0.0);
    vec3 scY1 = vec3(0.0), scY2 = vec3(0.0), scH1 = vec3(0.0), scH2 = vec3(0.0), scYH = vec3(0.0);
    float coplanarCount = 0.0;
    float sumHMass = 0.0;
    vec3 posTaps3 = vec3(0.0);
    vec3 negTaps3 = vec3(0.0);
    int nbrScrollCount = 0;
    float minHd9 = 1e9;
    float maxHd9 = -1e9;
    vec3 minHd3 = vec3(1e9), maxHd3 = vec3(-1e9); // per channel, for hue flips at equal luma
    float lfVelTol = max(1.0, 0.35 * curSpd + 0.5 * maxScale);

    for (int dy = -1; dy <= 1; ++dy)
    {
        for (int dx = -1; dx <= 1; ++dx)
        {
            ivec2 r = p + ivec2(dx, dy);
            float nz = PrepZ(r);
            vec3 nycc = PrepYcc(r);
            vec2 nv = PrepVel(r);
            zNear = min(zNear, nz);
            zFar = max(zFar, nz);
            maxSpd3 = max(maxSpd3, length(nv));
            yccM1 += nycc;
            yccM2 += nycc * nycc;

            vec4 hd = PrepHistDiff(r);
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
                    vec3 hycc = nycc - hd.xyz;
                    scY1 += nycc; scY2 += nycc * nycc;
                    scH1 += hycc; scH2 += hycc * hycc;
                    scYH += nycc * hycc;
                    sumHMass += hd.w;
                    posTaps3 += vec3(greaterThan(hd.xyz, vec3(0.055)));
                    negTaps3 += vec3(lessThan(hd.xyz, vec3(-0.055)));
                    coplanarCount += 1.0;
                    if (PrepPeak(r) < 0.0)
                        nbrScrollCount += 1;
                }
                // 5-tap center + 4 diagonals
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
        float stillPop  = 1.0 - SStep(0.25, 1.0, max(curSpd, maxPrevSpd));
        float popInTol  = DepthTol * zFar + 0.03;
        float popOutTol = DepthTol * zPrevFar + 0.03;
        float popIn     = SStep(0.85 * popInTol,  1.85 * popInTol,  zPrevNear - zFar);
        float popOut    = SStep(0.85 * popOutTol, 1.85 * popOutTol, zNear - zPrevFar);
        disocc = max(disocc, PopRule * stillPop * max(popIn, popOut));
    }

    vec3 yccMean = yccM1 * (1.0 / 9.0);
    vec3 yccVar = max(vec3(0.0), yccM2 * (1.0 / 9.0) - yccMean * yccMean);
    float yMean = yccMean.x;
    float sdY = sqrt(yccVar.x);
    float sdC = sqrt(yccVar.y + yccVar.z);
    float sdAll = max(sdY, sdC * 0.85);

    float signedGap3x3 = 0.0;
    float chromaShift = 0.0;
    float chromaSign = 1.0;
    float coplanarSupport = SStep(1.15, 1.85, lfW);
    if (coplanarSupport > 0.0 && disocc < 0.45)
    {
        vec3 dlp = lfSum / lfW;
        signedGap3x3 = dlp.x * coplanarSupport;
        chromaShift = length(dlp.yz) * coplanarSupport;
        float domC = abs(dlp.y) >= abs(dlp.z) ? dlp.y : dlp.z;
        chromaSign = domC >= 0.0 ? 1.0 : -1.0;
    }

    // Shared-sign innovation across the 5-tap cross (commonGap / matchGap / layerFlash, see HLSL).
    float commonGap = 0.0;
    float commonGapAll = 0.0;
    float crossMinPeak = 1.0;
    float matchGap = 0.0;
    float matchPeak = 1.0;
    if (disocc < 0.45)
    {
        vec4 h0 = PrepHistDiff(p);
        vec4 hL = PrepHistDiff(p + ivec2(-1, 0));
        vec4 hR = PrepHistDiff(p + ivec2(1, 0));
        vec4 hT = PrepHistDiff(p + ivec2(0, -1));
        vec4 hB = PrepHistDiff(p + ivec2(0, 1));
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
                vec4 hL2 = PrepHistDiff(p + ivec2(-2, 0));
                vec4 hR2 = PrepHistDiff(p + ivec2(2, 0));
                vec4 hT2 = PrepHistDiff(p + ivec2(0, -2));
                vec4 hB2 = PrepHistDiff(p + ivec2(0, 2));
                if (min(min(hL2.w, hR2.w), min(hT2.w, hB2.w)) > 0.05)
                {
                    gMin = min(gMin, min(min(hL2.x, hR2.x), min(hT2.x, hB2.x)));
                    gMax = max(gMax, max(max(hL2.x, hR2.x), max(hT2.x, hB2.x)));
                    commonGapAll = max(0.0, max(gMin, -gMax));
                    crossMinPeak = min(min(abs(PrepPeak(p + ivec2(-2, 0))), abs(PrepPeak(p + ivec2(2, 0)))),
                                       min(abs(PrepPeak(p + ivec2(0, -2))), abs(PrepPeak(p + ivec2(0, 2)))));
                }
            }
        }
        if (h0.w > 0.05 && abs(h0.x) > 0.017 && oppHd < 0.015)
        {
            // Quadrant-ray 3-cell consensus on BOTH current AND history + interior-cell smoothness.
            vec3 yccSelf = PrepYcc(p);
            vec3 hYccSelf = yccSelf - h0.xyz;
            float rGap0 = 0.0, rGap1 = 0.0, rGap2 = 0.0, rGap3 = 0.0;
            float rPk0 = 1.0, rPk1 = 1.0, rPk2 = 1.0, rPk3 = 1.0;
            for (int a = 0; a < 4; ++a)
            {
                ivec2 i1 = p + AxisOff(a);
                ivec2 i2 = p + 2 * AxisOff(a);
                vec4 hd1 = PrepHistDiff(i1);
                vec4 hd2 = PrepHistDiff(i2);
                float dz1 = abs(PrepZ(i1) - zSelf) / zTol;
                float dv1 = length(PrepVel(i1) - vel) / lfVelTol;
                float dz2 = abs(PrepZ(i2) - zSelf) / zTol;
                float dv2 = length(PrepVel(i2) - vel) / lfVelTol;
                vec3 dYcc1 = abs(PrepYcc(i1) - yccSelf);
                vec3 dYcc2 = abs(PrepYcc(i2) - yccSelf);
                vec3 dHist1 = abs((PrepYcc(i1) - hd1.xyz) - hYccSelf);
                vec3 dHist2 = abs((PrepYcc(i2) - hd2.xyz) - hYccSelf);
                bool ok1 = hd1.w > 0.05 && (dz1 * dz1 + dv1 * dv1) < 1.4 &&
                           dYcc1.x < 0.10 && max(dYcc1.y, dYcc1.z) < 0.07 &&
                           dHist1.x < 0.10 && max(dHist1.y, dHist1.z) < 0.07;
                bool ok2 = hd2.w > 0.05 && (dz2 * dz2 + dv2 * dv2) < 1.4 &&
                           dYcc2.x < 0.10 && max(dYcc2.y, dYcc2.z) < 0.07 &&
                           dHist2.x < 0.10 && max(dHist2.y, dHist2.z) < 0.07;
                if (ok1 && ok2 && (h0.x * hd1.x > 0.0) && (h0.x * hd2.x > 0.0))
                {
                    float g = min(abs(h0.x), min(abs(hd1.x), abs(hd2.x)));
                    float pk = abs(PrepPeak(i2));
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

    // Exact per-cell reactive translucency calibrated to FSR [0, 1] ReactiveMask scale.
    float cellReact = ReactiveAmount > 0.0 ? ReactiveMaskAt(p) : 0.0;
    float translucent = Sat(1.35 * ReactiveAmount * cellReact);

    // Contrast peak decays smoothly across a full jitter cycle.
    float prepArea = scale.x * scale.y;
    float finePeakGate = max(SStep(0.03, 0.09, max(sdAll, prevPeak)), prevMixMem > 0u ? 1.0 : 0.0);
    float peakDecay = mix(0.93, pow(0.93, 4.0 / max(4.0, prepArea)), finePeakGate);
    float contrastPeak = max(sdAll, prevPeak * peakDecay);
    float nextPeak = Reset ? sdAll : min(contrastPeak, prevPeak * 2.0 + 0.008);
    if (translucent > 0.1) nextPeak = prevPeak * peakDecay;

    float layerFlash = 0.0;
    if (!Reset && disocc < 0.45 && (zFar - zNear) > DepthTol * zNear + 0.03)
    {
        float splitZ = sqrt(zNear * zFar);
        float farN = 0.0, nearN = 0.0, skyN = 0.0;
        float outFarN = 0.0, outNearN = 0.0, outSkyN = 0.0;
        float farMin = 1e9, farMax = -1e9, farHLo = 1e9, farHHi = -1e9, farOutPeak = 1.0;
        float nearMin = 1e9, nearMax = -1e9, nearHLo = 1e9, nearHHi = -1e9, nearOutPeak = 1.0;
        float skyMin = 1e9, skyMax = -1e9, skyHLo = 1e9, skyHHi = -1e9, skyOutPeak = 1.0;
        for (int fy = -1; fy <= 1; ++fy)
        {
            for (int fx = -1; fx <= 1; ++fx)
            {
                ivec2 r = p + ivec2(fx, fy);
                vec4 hd = PrepHistDiff(r);
                if (hd.w > 0.05)
                {
                    float nz = PrepZ(r);
                    float hy = PrepYcc(r).x - hd.x;
                    if (nz < splitZ) { nearN += 1.0; nearMin = min(nearMin, hd.x); nearMax = max(nearMax, hd.x); nearHLo = min(nearHLo, hy); nearHHi = max(nearHHi, hy); }
                    else             { farN  += 1.0; farMin  = min(farMin,  hd.x); farMax  = max(farMax,  hd.x); farHLo  = min(farHLo,  hy); farHHi  = max(farHHi,  hy); }
                    if (nz >= 0.98 * LIN_FAR) { skyN += 1.0; skyMin = min(skyMin, hd.x); skyMax = max(skyMax, hd.x); skyHLo = min(skyHLo, hy); skyHHi = max(skyHHi, hy); }
                }
            }
        }
        for (int ko = 0; ko < 8; ++ko)
        {
            ivec2 r = p + OuterRing(ko);
            vec4 hd = PrepHistDiff(r);
            if (hd.w > 0.05)
            {
                float nz = PrepZ(r);
                float hy = PrepYcc(r).x - hd.x;
                float opk = abs(PrepPeak(r));
                if (nz < splitZ) { outNearN += 1.0; nearMin = min(nearMin, hd.x); nearMax = max(nearMax, hd.x); nearHLo = min(nearHLo, hy); nearHHi = max(nearHHi, hy); nearOutPeak = min(nearOutPeak, opk); }
                else             { outFarN  += 1.0; farMin  = min(farMin,  hd.x); farMax  = max(farMax,  hd.x); farHLo  = min(farHLo,  hy); farHHi  = max(farHHi,  hy); farOutPeak  = min(farOutPeak,  opk); }
                if (nz >= 0.98 * LIN_FAR) { outSkyN += 1.0; skyMin = min(skyMin, hd.x); skyMax = max(skyMax, hd.x); skyHLo = min(skyHLo, hy); skyHHi = max(skyHHi, hy); skyOutPeak = min(skyOutPeak, opk); }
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
        layerFlash = SStep(0.16, 0.30, layerJump) * (1.0 - SStep(1.0, 3.5, curSpd));
    }

    // Inject large isoluminant chroma shifts using the dominant chroma channel's own sign.
    float rawGap = signedGap3x3;
    float chromaRef = max(sdC, contrastPeak);
    float isoChroma = max(0.0, chromaShift - (0.60 * chromaRef + 0.020));
    if (isoChroma > abs(rawGap))
        rawGap = chromaSign * isoChroma;

    // Smooth-surface lighting/reflection flash detection + ungated edge/global flash detection.
    float lumaScale = 0.35 + 1.15 * sqrt(max(0.0, yMean));
    float smoothLightChg = SStep(0.025 * lumaScale, 0.095 * lumaScale, commonGap - 2.0 * contrastPeak) *
                           Sat(1.0 - 6.0 * contrastPeak) * ChangeStrength;
    float matchSpdGate = 1.0 - SStep(1.0, 3.5, curSpd);
    float matchChg = SStep(0.050 * lumaScale, 0.145 * lumaScale, matchGap - 1.4 * matchPeak) * matchSpdGate * ChangeStrength;
    float globalFlash = SStep(0.10, 0.24, commonGapAll - 1.4 * crossMinPeak) * matchSpdGate * ChangeStrength;
    float edgeFlash = max(max(globalFlash, matchChg), layerFlash) * ChangeStrength;
    // OpenSO (Vista designer's patch for this game): all nine taps stepping the same way is a lighting change (lamp, day/night) even on
    // high-contrast texture; static texture aliasing is bipolar (minHd9 < 0 < maxHd9) and never passes.
    vec3 u3 = minHd3.x <= maxHd3.x ? max(vec3(0.0), max(minHd3, -maxHd3)) : vec3(0.0);
    float sameSign3 = max(u3.x, 0.85 * max(u3.y, u3.z)); // luma, or either chroma channel (grey <-> red tiles)
    float uniformStep = SStep(0.030 * lumaScale, 0.095 * lumaScale, sameSign3) *
                        coplanarSupport * matchSpdGate * ChangeStrength;
    float lightChg = max(max(smoothLightChg, edgeFlash), uniformStep);

    // Coplanar planar-quad structural-correlation texture-motion detector (see HLSL for the rationale).
    float scrollChg = 0.0;
    // OpenSO (Vista designer's patch for this game): scrollMem is off (false triggers on oblique patterned walls, and a third of
    // Prep's cost). Restore the decay below and drop the 'false &&' to bring it back.
    uint nextScroll = 0u; // prevScroll > 0u ? (prevScroll - 1u) : 0u;
    float dCurvX = abs(0.5 * (PrepZ(p + ivec2(-1, 0)) + PrepZ(p + ivec2(1, 0))) - zSelf);
    float dCurvY = abs(0.5 * (PrepZ(p + ivec2(0, -1)) + PrepZ(p + ivec2(0, 1))) - zSelf);
    float flatTol = 0.006 * zSelf + 0.008;
    bool planarQuad = max(dCurvX, dCurvY) < flatTol;
    if (nbrScrollCount < 2 && curSpd < 0.25 && disocc < 0.35)
    {
        for (int ks = 0; ks < 4; ++ks)
        {
            ivec2 i2 = p + 2 * AxisOff(ks);
            if (PrepPeak(i2) < 0.0 && abs(PrepZ(i2) - zSelf) < zTol)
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
    if (false && !Reset && translucent < 0.05 && disocc < 0.35 && maxSpd3 < 0.25 && screenGeoOk && tapCond)
    {
        float invN = 1.0 / coplanarCount;
        float avgHMass = sumHMass * invN;
        float matureGate = screenConfirmed ? 1.0 : SStep(1.5, 3.0, avgHMass);
        if (matureGate > 0.0)
        {
            vec3 mY = scY1 * invN, mH = scH1 * invN;
            vec3 vY = max(vec3(0.0), scY2 * invN - mY * mY);
            vec3 vH = max(vec3(0.0), scH2 * invN - mH * mH);
            vec3 cov = scYH * invN - mY * mH;
            vec3 cw = vec3(1.0, 0.72, 0.72);
            float sdYc = sqrt(dot(vY, cw));
            float sdHc = sqrt(dot(vH, cw));
            float rho = dot(cov, cw) / max(sdYc * sdHc, 1e-5);
            uint prevCand = max(prevScroll, nbrCand);
            bool hasCand = !selfConfirmed && prevCand >= 1u;
            float loSd = screenConfirmed ? 0.025 : (hasCand ? 0.030 : 0.048);
            float hiSd = screenConfirmed ? 0.060 : (hasCand ? 0.066 : 0.092);
            float rhoHi = screenConfirmed ? 0.36 : 0.22;
            float rhoChg = SStep(rhoHi, -0.08, rho) * SStep(loSd, hiSd, min(sdYc, sdHc));
            float meanShift = sqrt(dot((mY - mH) * (mY - mH), cw));
            float meanChg = screenConfirmed ? SStep(0.045, 0.115, meanShift) : 0.0;
            float vanishChg = SStep(0.032, 0.075, sdHc - 1.45 * sdYc);
            float appearChg = SStep(0.038, 0.085, sdYc - 1.65 * sdHc) * SStep(0.025, 0.065, meanShift);
            float eraseChg = screenConfirmed ? max(vanishChg, appearChg) : 0.0;
            float rawScrollChg = max(rhoChg, max(eraseChg, meanChg));
            float armRhoMax = selfConfirmed ? 0.22 : 0.14;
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
            if (preFresh || prePromote || preFlush)
            {
                // Lag-1 + Lag-2 spatial autocorrelation of the innovation field inside the 5x5 tile.
                vec3 dMeanSum = vec3(0.0), yMeanSum = vec3(0.0);
                float mCnt = 0.0;
                for (int my = -2; my <= 2; ++my)
                {
                    int py = p.y + my;
                    if (py < 0 || py >= Render.y) continue;
                    for (int mx = -2; mx <= 2; ++mx)
                    {
                        int px = p.x + mx;
                        if (px < 0 || px >= Render.x) continue;
                        ivec2 i0 = ivec2(px, py);
                        vec4 d0v = PrepHistDiff(i0);
                        if (d0v.w <= 0.05) continue;
                        float dz0 = abs(PrepZ(i0) - zSelf) / zTol;
                        float dv0 = length(PrepVel(i0) - vel) / lfVelTol;
                        if (dz0 * dz0 + dv0 * dv0 > 1.38) continue;
                        dMeanSum += d0v.xyz;
                        yMeanSum += PrepYcc(i0);
                        mCnt += 1.0;
                    }
                }
                float invMc = mCnt > 0.5 ? 1.0 / mCnt : 0.0;
                vec3 dMean = dMeanSum * invMc;
                vec3 yMean5 = yMeanSum * invMc;
                vec3 hMean5 = yMean5 - dMean;
                float dot1X = 0.0, eng1X = 0.0, dot1Y = 0.0, eng1Y = 0.0;
                float dot2X = 0.0, eng2X = 0.0, dot2Y = 0.0, eng2Y = 0.0;
                float ydotX = 0.0, yengX = 0.0, ydotY = 0.0, yengY = 0.0;
                float hdotX = 0.0, hengX = 0.0, hdotY = 0.0, hengY = 0.0;
                float n1X = 0.0, n1Y = 0.0, n2X = 0.0, n2Y = 0.0;
                for (int sy = -2; sy <= 2; ++sy)
                {
                    int py = p.y + sy;
                    if (py < 0 || py >= Render.y) continue;
                    for (int sx = -2; sx <= 2; ++sx)
                    {
                        int px = p.x + sx;
                        if (px < 0 || px >= Render.x) continue;
                        ivec2 i0 = ivec2(px, py);
                        vec4 d0v = PrepHistDiff(i0);
                        if (d0v.w <= 0.05) continue;
                        float dz0 = abs(PrepZ(i0) - zSelf) / zTol;
                        float dv0 = length(PrepVel(i0) - vel) / lfVelTol;
                        if (dz0 * dz0 + dv0 * dv0 > 1.38) continue;
                        vec3 dc0 = d0v.xyz - dMean;
                        vec3 yc0 = PrepYcc(i0) - yMean5;
                        vec3 hc0 = (PrepYcc(i0) - d0v.xyz) - hMean5;
                        float de0 = dot(dc0 * dc0, cw);
                        float ye0 = dot(yc0 * yc0, cw);
                        float he0 = dot(hc0 * hc0, cw);
                        if (sx < 2 && (px + 1) < Render.x)
                        {
                            ivec2 iR = i0 + ivec2(1, 0);
                            vec4 dRv = PrepHistDiff(iR);
                            float dzR = abs(PrepZ(iR) - zSelf) / zTol;
                            float dvR = length(PrepVel(iR) - vel) / lfVelTol;
                            if (dRv.w > 0.05 && dzR * dzR + dvR * dvR <= 1.38)
                            {
                                vec3 dcR = dRv.xyz - dMean;
                                vec3 ycR = PrepYcc(iR) - yMean5;
                                vec3 hcR = (PrepYcc(iR) - dRv.xyz) - hMean5;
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
                            ivec2 iR2 = i0 + ivec2(2, 0);
                            vec4 dR2 = PrepHistDiff(iR2);
                            float dzR2 = abs(PrepZ(iR2) - zSelf) / zTol;
                            float dvR2 = length(PrepVel(iR2) - vel) / lfVelTol;
                            if (dR2.w > 0.05 && dzR2 * dzR2 + dvR2 * dvR2 <= 1.38)
                            {
                                vec3 dcR2 = dR2.xyz - dMean;
                                dot2X += dot(dc0 * dcR2, cw);
                                eng2X += 0.5 * (de0 + dot(dcR2 * dcR2, cw));
                                n2X += 1.0;
                            }
                        }
                        if (sy < 2 && (py + 1) < Render.y)
                        {
                            ivec2 iD = i0 + ivec2(0, 1);
                            vec4 dDv = PrepHistDiff(iD);
                            float dzD = abs(PrepZ(iD) - zSelf) / zTol;
                            float dvD = length(PrepVel(iD) - vel) / lfVelTol;
                            if (dDv.w > 0.05 && dzD * dzD + dvD * dvD <= 1.38)
                            {
                                vec3 dcD = dDv.xyz - dMean;
                                vec3 ycD = PrepYcc(iD) - yMean5;
                                vec3 hcD = (PrepYcc(iD) - dDv.xyz) - hMean5;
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
                            ivec2 iD2 = i0 + ivec2(0, 2);
                            vec4 dD2 = PrepHistDiff(iD2);
                            float dzD2 = abs(PrepZ(iD2) - zSelf) / zTol;
                            float dvD2 = length(PrepVel(iD2) - vel) / lfVelTol;
                            if (dD2.w > 0.05 && dzD2 * dzD2 + dvD2 * dvD2 <= 1.38)
                            {
                                vec3 dcD2 = dD2.xyz - dMean;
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
                    vec4 hs0 = texture2D(HistStat, sampleUv);
                    statClean = hs0.x < 0.05;
                }
                if (statClean && ReactiveAmount > 0.0)
                {
                    float rMax = 0.0;
                    for (int ry = -1; ry <= 1; ++ry)
                        for (int rx = -1; rx <= 1; ++rx)
                            rMax = max(rMax, ReactiveMaskAt(ClampRender(p + ivec2(rx, ry))));
                    reactClean = (rMax * ReactiveAmount) < 0.04;
                }
                if (statClean && reactClean && (cohFlushOk || cohFreshOk || cohPromOk))
                {
                    vec3 boxPos = vec3(0.0);
                    vec3 boxNeg = vec3(0.0);
                    float boxErrSum = 0.0;
                    vec3 accCurSum = vec3(0.0);
                    vec3 accHistSum = vec3(0.0);
                    float patchPeakAcc = 0.0;
                    float boxN = 0.0;
                    float minDispMass = 1e9;
                    for (int by = -1; by <= 1; ++by)
                    {
                        for (int bx = -1; bx <= 1; ++bx)
                        {
                            ivec2 idx = p + ivec2(bx, by);
                            if (PrepHistDiff(idx).w <= 0.05) continue;
                            float dzN = abs(PrepZ(idx) - zSelf) / zTol;
                            float dvN = length(PrepVel(idx) - vel) / lfVelTol;
                            if (dzN * dzN + dvN * dvN > 1.38) continue;
                            ivec2 rq = ClampRender(p + ivec2(bx, by));
                            vec2 suv = (vec2(rq) + 0.5 - Jitter) * InvRender + PrepVel(idx) * InvDisplay;
                            vec2 dPos = suv * vec2(Display) - 0.5;
                            ivec2 d0 = ivec2(floor(dPos));
                            vec3 bMin = vec3(1e9), bMax = vec3(-1e9);
                            vec3 cellHistAcc = vec3(0.0);
                            float cellPeakAcc = 0.0;
                            for (int bt = 0; bt < 4; ++bt)
                            {
                                ivec2 dp = ClampDisplay(d0 + ivec2(bt & 1, bt >> 1));
                                vec4 hc = FETCH(HistColor, dp);
                                minDispMass = min(minDispMass, hc.a);
                                vec3 hAcc = max(vec3(0.0), hc.rgb);
                                cellPeakAcc = max(cellPeakAcc, max(hAcc.x, max(hAcc.y, hAcc.z)));
                                cellHistAcc += 0.25 * hAcc;
                                vec3 hy = ToYCoCg(AccumToTone(hAcc));
                                bMin = min(bMin, hy);
                                bMax = max(bMax, hy);
                            }
                            patchPeakAcc = max(patchPeakAcc, cellPeakAcc);
                            vec3 ny = PrepYcc(idx);
                            accCurSum += ToneToAccum(max(vec3(0.0), FromYCoCg(ny)));
                            accHistSum += cellHistAcc;
                            vec3 over  = max(vec3(0.0), ny - bMax);
                            vec3 under = max(vec3(0.0), bMin - ny);
                            bool allowNeg = selfConfirmed || (cellPeakAcc < 2.20);
                            if (!allowNeg) under = vec3(0.0);
                            boxPos += vec3(greaterThan(over, vec3(0.055)));
                            boxNeg += vec3(greaterThan(under, vec3(0.055)));
                            boxErrSum += sqrt(dot(over * over + under * under, cw));
                            boxN += 1.0;
                        }
                    }
                    float invBoxN = boxN > 0.5 ? 1.0 / boxN : 0.0;
                    float boxMaxDir = max(max(boxPos.x, boxNeg.x), max(max(boxPos.y, boxNeg.y), max(boxPos.z, boxNeg.z)));
                    float avgBoxErr = boxErrSum * invBoxN;
                    vec3 accCurYcc  = ToYCoCg(AccumToTone(accCurSum * invBoxN));
                    vec3 accHistYcc = ToYCoCg(AccumToTone(accHistSum * invBoxN));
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
            // Only flush history when confirmed AND genuinely jumping outside the 2x2 history box.
            if ((screenConfirmed || nextScroll >= 22u) && boxFlushOk)
                scrollChg = rawScrollChg * matureGate * ChangeStrength * 0.94;
        }
    }

    // 3) Verified stationary thin depth mixture (masts, wires, chain-link fences) with mixMem memory.
    float staticMix = 0.0;
    uint nextMixMem = 0u;
    // OpenSO (360Hz-safe): static geometry snaps to exact 0.0 via the 0.003 px deadzone; keep
    // stillBaseOk tight (< 0.006) so slow moving wings/Sims at 300+ fps never arm skyThin/mixMem on the sky.
    bool stillBaseOk = !Reset && lightChg < 0.05 && disocc < 0.15 && max(maxSpd3, maxPrevSpd) < 0.006;
    bool stillMixOk = stillBaseOk && translucent < 0.01;
    if (stillMixOk)
    {
        float stillFade = 1.0 - SStep(0.003, 0.006, max(maxSpd3, maxPrevSpd));
        bool solidX = (abs(PrepZ(p + ivec2(-1, 0)) - zSelf) < zTol) || (abs(PrepZ(p + ivec2(1, 0)) - zSelf) < zTol);
        bool solidY = (abs(PrepZ(p + ivec2(0, -1)) - zSelf) < zTol) || (abs(PrepZ(p + ivec2(0, 1)) - zSelf) < zTol);
        bool solidForeground = (zSelf < 0.98 * LIN_FAR) && ((zSelf - zNear) < zTol) && solidX && solidY;
        if (!solidForeground && (zFar - zNear) > DepthTol * zNear + 0.03)
        {
            float splitZ = sqrt(zNear * zFar);
            float turnsX = 0.0, turnsY = 0.0, turnsD = 0.0;
            for (int ty = -1; ty <= 1; ++ty)
            {
                for (int tx = -1; tx <= 1; ++tx)
                {
                    ivec2 idx = p + ivec2(tx, ty);
                    bool nearC = PrepZ(idx) < splitZ;
                    turnsX += float((PrepZ(idx + ivec2(-1, 0)) < splitZ) != nearC && (PrepZ(idx + ivec2(1, 0)) < splitZ) != nearC);
                    turnsY += float((PrepZ(idx + ivec2(0, -1)) < splitZ) != nearC && (PrepZ(idx + ivec2(0, 1)) < splitZ) != nearC);
                    // HLSL idx -+13 = (-1,-1)/(+1,+1); idx -+11 = (+1,-1)/(-1,+1)
                    turnsD += float((PrepZ(idx + ivec2(-1, -1)) < splitZ) != nearC && (PrepZ(idx + ivec2(1, 1)) < splitZ) != nearC) +
                              float((PrepZ(idx + ivec2(1, -1)) < splitZ) != nearC && (PrepZ(idx + ivec2(-1, 1)) < splitZ) != nearC);
                }
            }
            bool interleaved = (turnsX >= 1.0 && turnsY >= 1.0) || (max(turnsX, turnsY) >= 2.0) || (turnsD >= 2.0);
            bool skyThin = (zFar >= 0.98 * LIN_FAR) && ((turnsX + turnsY + turnsD) >= 1.0);
            if (interleaved || skyThin)
            {
                staticMix = stillFade;
                nextMixMem = uint(clamp(floor(10.0 * prepArea + 0.5), 18.0, 96.0));
            }
        }
        if (!solidForeground && nextMixMem == 0u && prevMixMem > 0u)
        {
            nextMixMem = prevMixMem - 1u;
            staticMix = max(staticMix, stillFade * Sat(float(prevMixMem) / 4.0));
        }
    }
    else if (stillBaseOk && prevMixMem > 0u)
    {
        nextMixMem = prevMixMem - 1u;
    }

    // 3b) Stochastic motion-noise estimator (curSpd >= 0.25 only).
    float motionNoise = 0.0;
    // OpenSO (Vista designer's patch for this game): the motion-noise estimator is off (the game is not stochastically sampled).
    if (false && !Reset && curSpd >= 0.25 && disocc < 0.45 && translucent <= 0.005 && (maxHd9 - minHd9) > 0.030)
    {
        vec3 hdSum = vec3(0.0), hdSq = vec3(0.0);
        float mnN = 0.0;
        for (int my = -2; my <= 2; ++my)
        {
            int py = p.y + my;
            if (py < 0 || py >= Render.y) continue;
            for (int mx = -2; mx <= 2; ++mx)
            {
                int px = p.x + mx;
                if (px < 0 || px >= Render.x) continue;
                ivec2 cIdx = ivec2(px, py);
                vec4 hc = PrepHistDiff(cIdx);
                float dTol = 2.0 * zTol * max(1.0, float(max(abs(mx), abs(my))));
                if (hc.w <= 0.05 || abs(PrepZ(cIdx) - zSelf) > dTol || length(PrepVel(cIdx) - vel) > lfVelTol)
                    continue;
                hdSum += hc.xyz;
                hdSq  += hc.xyz * hc.xyz;
                mnN   += 1.0;
            }
        }
        if (mnN >= 8.0)
        {
            float invN = 1.0 / mnN;
            vec3 hdMean = hdSum * invN;
            vec3 hdVar = max(vec3(0.0), hdSq * invN - hdMean * hdMean);
            float hdStd = sqrt(hdVar.x + 0.72 * (hdVar.y + hdVar.z));
            if (hdStd > 0.028)
            {
                float covX = 0.0, varX = 0.0, covY = 0.0, varY = 0.0;
                float posN = 0.0, negN = 0.0;
                for (int ny = -2; ny <= 2; ++ny)
                {
                    int py = p.y + ny;
                    if (py < 0 || py >= Render.y) continue;
                    for (int nx = -2; nx <= 2; ++nx)
                    {
                        int px = p.x + nx;
                        if (px < 0 || px >= Render.x) continue;
                        ivec2 cIdx = ivec2(px, py);
                        vec4 hc = PrepHistDiff(cIdx);
                        float dTol = 2.0 * zTol * max(1.0, float(max(abs(nx), abs(ny))));
                        if (hc.w <= 0.05 || abs(PrepZ(cIdx) - zSelf) > dTol || length(PrepVel(cIdx) - vel) > lfVelTol)
                            continue;
                        vec3 dc = hc.xyz - hdMean;
                        float domD = abs(dc.x) >= max(abs(dc.y), abs(dc.z)) * 0.85 ? dc.x :
                                     (abs(dc.y) >= abs(dc.z) ? dc.y * 0.85 : dc.z * 0.85);
                        posN += float(domD >  0.014);
                        negN += float(domD < -0.014);
                        float dc2 = dot(dc, dc);
                        if (nx < 2 && px + 1 < Render.x)
                        {
                            ivec2 rIdx = cIdx + ivec2(1, 0);
                            vec4 hr = PrepHistDiff(rIdx);
                            float dTolR = 2.0 * zTol * max(1.0, float(max(abs(nx + 1), abs(ny))));
                            if (hr.w > 0.05 && abs(PrepZ(rIdx) - zSelf) <= dTolR && length(PrepVel(rIdx) - vel) <= lfVelTol)
                            {
                                vec3 dr = hr.xyz - hdMean;
                                covX += dot(dc, dr);
                                varX += 0.5 * (dc2 + dot(dr, dr));
                            }
                        }
                        if (ny < 2 && py + 1 < Render.y)
                        {
                            ivec2 bIdx = cIdx + ivec2(0, 1);
                            vec4 hb = PrepHistDiff(bIdx);
                            float dTolB = 2.0 * zTol * max(1.0, float(max(abs(nx), abs(ny + 1))));
                            if (hb.w > 0.05 && abs(PrepZ(bIdx) - zSelf) <= dTolB && length(PrepVel(bIdx) - vel) <= lfVelTol)
                            {
                                vec3 db = hb.xyz - hdMean;
                                covY += dot(dc, db);
                                varY += 0.5 * (dc2 + dot(db, db));
                            }
                        }
                    }
                }
                float r1Abs = max(varX > 1e-6 ? abs(covX) / varX : 1.0, varY > 1e-6 ? abs(covY) / varY : 1.0);
                float decorr = 1.0 - SStep(0.24, 0.46, r1Abs);
                float bipFrac = SStep(0.18, 0.30, min(posN, negN) * invN);
                motionNoise = SStep(0.028, 0.080, hdStd) *
                              bipFrac *
                              decorr *
                              SStep(0.25, 0.80, curSpd);
            }
        }
    }

    // 4) Pack NextObs: raw depth + 6-bit scrollMem [0..5], 7-bit mixMem [6..12], 10-bit qPeak [13..22],
    //    1-bit valid [23], 7-bit qSpd [24..30]. HLSL round() on these non-negative values = floor(x + 0.5).
    uint qPeak = min(1023u, uint(floor(Sat(nextPeak) * 1023.0 + 0.5)));
    // Preserve any real motion above the 0.003 px static deadzone at high refresh rates.
    uint qSpd  = curSpd > 0.003 ? max(1u, min(127u, uint(floor(16.0 * log2(1.0 + curSpd) + 0.5)))) : 0u;
    uint bits = (nextScroll & 63u) | ((nextMixMem & 127u) << 6) | (qPeak << 13) | (1u << 23) | (qSpd << 24);

    float auxW = translucent > 0.005 ? -translucent : (curSpd >= 0.25 ? motionNoise : staticMix);
    gl_FragData[0] = vec4(max(disocc, max(lightChg, scrollChg)), rawGap, contrastPeak, auxW);
    gl_FragData[1] = vec4(LoadInputDepth(p), float(bits & 65535u), float(bits >> 16), 0.0);
}

#elif defined(VISTA_RESOLVE)
// ===========================================================================
// PASS 2: ResolveCS (display resolution)
// ===========================================================================

// HLSL TileAccumZ/TileVel/TileEvid[slot of render cell r] == these at r (the tile staged clamp(r)).
vec4 TileAccumZ(ivec2 r) { return FETCH(StageAZ, ClampRender(r)); }
vec2 TileVel(ivec2 r)    { return FETCH(StageVel, ClampRender(r)).xy; }
vec4 TileEvid(ivec2 r)   { return FETCH(PrepEvidence, ClampRender(r)); }

float ToneLuma(vec3 acc)
{
    return ToYCoCg(AccumToTone(acc)).x;
}

float Pick3(vec3 v, int i) { return i == 0 ? v.x : (i == 1 ? v.y : v.z); }

// Sharpened 5-tap Catmull-Rom (c = HistorySharpness) + zero-extra-tap 1-texel
// fractional Laplacian blur compensation + 2x2 deringing clamp.
vec4 FetchHistorySharpened(vec2 pos, float noiseDamp, bool pureBilinear, out vec2 fracOffset)
{
    vec2 base = floor(pos - 0.5) + 0.5;
    vec2 f = pos - base;
    fracOffset = f;

    ivec2 b = ivec2(base);
    vec4 c00 = FETCH(HistColor, ClampDisplay(b + ivec2(0, 0)));
    vec4 c10 = FETCH(HistColor, ClampDisplay(b + ivec2(1, 0)));
    vec4 c01 = FETCH(HistColor, ClampDisplay(b + ivec2(0, 1)));
    vec4 c11 = FETCH(HistColor, ClampDisplay(b + ivec2(1, 1)));

    float mass = mix(mix(c00.a, c10.a, f.x), mix(c01.a, c11.a, f.x), f.y);
    if (all(lessThan(f, vec2(1e-4))))
        return vec4(c00.rgb, mass);
    // Pure bilinear on open sky domes skips 5-tap sharpening and prevents repeated
    // sharpening/BlurComp feedback from amplifying sky dither into Turing ripples.
    if (pureBilinear)
    {
        vec3 bil = mix(mix(c00.rgb, c10.rgb, f.x), mix(c01.rgb, c11.rgb, f.x), f.y);
        return vec4(max(vec3(0.0), bil), mass);
    }

    vec3 mn = min(min(c00.rgb, c10.rgb), min(c01.rgb, c11.rgb));
    vec3 mx = max(max(c00.rgb, c10.rgb), max(c01.rgb, c11.rgb));
    vec3 inner = 0.25 * (c00.rgb + c10.rgb + c01.rgb + c11.rgb);

    vec2 f2 = f * f;
    vec2 f3 = f2 * f;
    float c = mix(HistorySharpness, min(HistorySharpness, 0.20), noiseDamp);
    vec2 w0 = -c * f3 + 2.0 * c * f2 - c * f;
    vec2 w1 = (2.0 - c) * f3 - (3.0 - c) * f2 + 1.0;
    vec2 w2 = -(2.0 - c) * f3 + (3.0 - 2.0 * c) * f2 + c * f;
    vec2 w3 = c * f3 - c * f2;
    vec2 w12 = w1 + w2;

    vec2 tc0 = (base - 1.0) * InvDisplay;
    vec2 tc3 = (base + 2.0) * InvDisplay;
    vec2 tc12 = (base + w2 / w12) * InvDisplay;

    vec3 sMid = texture2D(HistColor, tc12).rgb;
    vec3 sTop = texture2D(HistColor, vec2(tc12.x, tc0.y)).rgb;
    vec3 sBot = texture2D(HistColor, vec2(tc12.x, tc3.y)).rgb;
    vec3 sLft = texture2D(HistColor, vec2(tc0.x, tc12.y)).rgb;
    vec3 sRgt = texture2D(HistColor, vec2(tc3.x, tc12.y)).rgb;

    float wm = w12.x * w12.y;
    float wt = w12.x * w0.y;
    float wb = w12.x * w3.y;
    float wl = w0.x * w12.y;
    float wr = w3.x * w12.y;
    vec3 rgb = (sMid * wm + sTop * wt + sBot * wb + sLft * wl + sRgt * wr) / (wm + wt + wb + wl + wr);

    float effBlurComp = BlurComp * (1.0 - noiseDamp);
    if (effBlurComp > 0.001)
    {
        vec3 outer = 0.25 * (sTop + sBot + sLft + sRgt);
        vec3 crossAvg = 0.5 * (inner + outer);
        float fracFactor = f.x * (1.0 - f.x) + f.y * (1.0 - f.y);
        rgb += effBlurComp * fracFactor * (rgb - crossAvg);
    }

    rgb = clamp(rgb, mn, mx);
    return vec4(max(vec3(0.0), rgb), mass);
}

// Fresh-pixel two-surface linear-separator sub-pixel edge seed (3x3 local support).
bool TryTwoSurfaceEdgeSeed(vec2 grid, ivec2 cell, vec2 scale, out vec3 edgeColor)
{
    edgeColor = vec3(0.0);
    float zLo = 1e30, zHi = 0.0;
    float yLo = 1e30, yHi = -1e30;
    vec4 az9[9];
    float y9[9];
    for (int j = 0; j < 9; ++j)
    {
        vec4 az = TileAccumZ(cell + ivec2(j % 3 - 1, j / 3 - 1));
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
    for (int k0 = 0; k0 < 9; ++k0)
    {
        float key = depthEdge ? az9[k0].w : y9[k0];
        if (key < split) nN += 1.0;
        else             nF += 1.0;
        s9[k0] = Sat((key - split) / (0.35 * span) + 0.5);
    }
    if (nN < 2.0 || nF < 2.0) return false;

    // Continuous 3x3 Sobel normal.
    float gx = (s9[2] + 2.0 * s9[5] + s9[8]) - (s9[0] + 2.0 * s9[3] + s9[6]);
    float gy = (s9[6] + 2.0 * s9[7] + s9[8]) - (s9[0] + 2.0 * s9[1] + s9[2]);
    vec2 n = vec2(gx, gy);
    float nLen = length(n);
    if (nLen < 1e-3) return false;
    n /= nLen;

    float nearMax = -1e9, farMin = 1e9;
    vec3 cN = vec3(0.0), cF = vec3(0.0);
    vec3 lN = vec3(1e9), hN = vec3(-1e9), lF = vec3(1e9), hF = vec3(-1e9);
    float wN = 0.0, wF = 0.0;
    float kLoN = 1e30, kHiN = -1e30, kLoF = 1e30, kHiF = -1e30;

    for (int k2 = 0; k2 < 9; ++k2)
    {
        int kx2 = k2 % 3 - 1;
        int ky2 = k2 / 3 - 1;
        vec2 d = vec2(cell + ivec2(kx2, ky2)) - grid;
        float t = dot(d, n);
        vec4 az = az9[k2];
        vec3 c = az.rgb;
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
    float farCover = Sat(0.5 - edgeAt / max(footprint, 1e-5));
    cN /= wN;
    cF /= wF;
    if (all(lessThanEqual(lN, hN))) cN = clamp(cN, lN, hN);
    if (all(lessThanEqual(lF, hF))) cF = clamp(cF, lF, hF);
    edgeColor = mix(cN, cF, farCover);
    return true;
}

void main()
{
    ivec2 p = ivec2(gl_FragCoord.xy);
    vec2 scale = vec2(Display) * InvRender;
    float area = scale.x * scale.y;
    float maxScale = max(scale.x, scale.y);

    vec2 grid = (vec2(p) + 0.5) / scale + Jitter - 0.5;
    ivec2 cell = ivec2(floor(grid + 0.5));
    ivec2 base = ivec2(floor(grid));
    vec2 f2 = grid - vec2(base);

    // -----------------------------------------------------------------------
    // 1) Single-pass separable 3x3 [0, 1) tonemapped YCoCg moments + 1D ridge detection.
    vec2 cellOff = vec2(cell) - grid;
    float inv2Mom = -0.5 / (0.85 * 0.85);
    vec3 mxD = vec3(cellOff.x - 1.0, cellOff.x, cellOff.x + 1.0);
    vec3 myD = vec3(cellOff.y - 1.0, cellOff.y, cellOff.y + 1.0);
    vec3 mxW = exp((mxD * mxD) * inv2Mom);
    vec3 myW = exp((myD * myD) * inv2Mom);

    vec4 azCenter = TileAccumZ(cell);
    vec3 centerYcc = ToYCoCg(AccumToTone(azCenter.rgb));
    float wC = mxW.y * myW.y;
    vec3 m1 = wC * centerYcc;
    vec3 m2 = wC * centerYcc * centerYcc;
    float mW = wC;
    vec3 min9 = centerYcc, max9 = centerYcc;
    float rawRidge = 0.0;

    for (int pr = 0; pr < 4; ++pr)
    {
        // PairOff = { (1, 0), (0, 1), (1, 1), (1, -1) }
        ivec2 po = pr == 0 ? ivec2(1, 0) : (pr == 1 ? ivec2(0, 1) : (pr == 2 ? ivec2(1, 1) : ivec2(1, -1)));
        vec3 yA = ToYCoCg(AccumToTone(TileAccumZ(cell - po).rgb));
        vec3 yB = ToYCoCg(AccumToTone(TileAccumZ(cell + po).rgb));
        float wA = Pick3(mxW, 1 - po.x) * Pick3(myW, 1 - po.y);
        float wB = Pick3(mxW, 1 + po.x) * Pick3(myW, 1 + po.y);
        m1 += wA * yA + wB * yB;
        m2 += wA * (yA * yA) + wB * (yB * yB);
        mW += wA + wB;
        min9 = min(min9, min(yA, yB));
        max9 = max(max9, max(yA, yB));
        vec3 d1 = centerYcc - yA;
        vec3 d2 = centerYcc - yB;
        if (dot(d1, d2) > 0.0)
            rawRidge = max(rawRidge, min(length(d1), length(d2)));
    }

    vec3 mu = m1 / max(mW, 1e-6);
    vec3 sd = sqrt(max(vec3(0.0), m2 / max(mW, 1e-6) - mu * mu));
    float ridge = SStep(0.012, 0.048, rawRidge);

    // 2x2 bracketing depths, motion & PrepEvidence.
    float z00 = TileAccumZ(base).w;
    float z10 = TileAccumZ(base + ivec2(1, 0)).w;
    float z01 = TileAccumZ(base + ivec2(0, 1)).w;
    float z11 = TileAccumZ(base + ivec2(1, 1)).w;

    float zNear2 = min(min(z00, z10), min(z01, z11));
    float zFar2  = max(max(z00, z10), max(z01, z11));
    vec2 v00 = TileVel(base);
    vec2 v10 = TileVel(base + ivec2(1, 0));
    vec2 v01 = TileVel(base + ivec2(0, 1));
    vec2 v11 = TileVel(base + ivec2(1, 1));
    vec2 velBilinear = mix(mix(v00, v10, f2.x), mix(v01, v11, f2.x), f2.y);
    vec2 vMin2 = min(min(v00, v10), min(v01, v11));
    vec2 vMax2 = max(max(v00, v10), max(v01, v11));
    float velShear = length(vMax2 - vMin2);

    vec4 ev00 = TileEvid(base);
    vec4 ev10 = TileEvid(base + ivec2(1, 0));
    vec4 ev01 = TileEvid(base + ivec2(0, 1));
    vec4 ev11 = TileEvid(base + ivec2(1, 1));
    vec4 evCenter = TileEvid(cell);
    vec4 evidBil = mix(mix(ev00, ev10, f2.x), mix(ev01, ev11, f2.x), f2.y);
    float zOwn = azCenter.w;
    float zTolOwn = DepthTol * zOwn + 0.03;
    float splitZ2 = sqrt(zNear2 * zFar2);
    bool depthEdge2x2 = (zFar2 - zNear2) > DepthTol * zNear2 + 0.02;
    bool solidTrailingEdge = false;
    vec2 velocity = velBilinear;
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
        vec2 velNear2 = v00;
        ivec2 qNear2 = base;
        float zN = z00;
        if (z10 < zN) { zN = z10; velNear2 = v10; qNear2 = base + ivec2(1, 0); }
        if (z01 < zN) { zN = z01; velNear2 = v01; qNear2 = base + ivec2(0, 1); }
        if (z11 < zN) { zN = z11; velNear2 = v11; qNear2 = base + ivec2(1, 1); }

        vec2 velFar2 = v00;
        float zF = z00;
        if (z10 > zF) { zF = z10; velFar2 = v10; }
        if (z01 > zF) { zF = z01; velFar2 = v01; }
        if (z11 > zF) { zF = z11; velFar2 = v11; }

        vec2 velOwn = TileVel(cell);
        vec2 relVel = velNear2 - velFar2;
        float ownGapPx = length(relVel);
        vec2 dFromNear = (grid - vec2(qNear2)) * scale;
        float nearDistPx = length(dFromNear);
        float fg00 = float(z00 < splitZ2), fg10 = float(z10 < splitZ2);
        float fg01 = float(z01 < splitZ2), fg11 = float(z11 < splitZ2);
        int nNear2 = int(fg00 + fg10 + fg01 + fg11);
        float fgCov = mix(mix(fg00, fg10, f2.x), mix(fg01, fg11, f2.x), f2.y);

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

    float translucentRaw = Sat(max(-evidBil.w, -evCenter.w * 0.75));
    float translucent = translucentRaw * mix(0.92, 0.55, Sat((maxScale - 1.0) * 0.5));
    float sm00 = (z00 <= zOwn + zTolOwn) ? max(0.0, ev00.w) : 0.0;
    float sm10 = (z10 <= zOwn + zTolOwn) ? max(0.0, ev10.w) : 0.0;
    float sm01 = (z01 <= zOwn + zTolOwn) ? max(0.0, ev01.w) : 0.0;
    float sm11 = (z11 <= zOwn + zTolOwn) ? max(0.0, ev11.w) : 0.0;
    float smBil = mix(mix(sm00, sm10, f2.x), mix(sm01, sm11, f2.x), f2.y);
    float staticMix = translucentRaw > 0.005 ? 0.0 : Sat(max(evCenter.w, smBil));

    // 2x2 sign coherence of gapCorr.
    float signCoh = SStep(0.20, 0.70, abs(gapSumSigned) / max(gapSumAbs, 1e-4));

    // Velocity selection: bilinear on smooth surfaces; tight 2x2 foreground dilation on depth edges.
    float speedPx = length(velocity);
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
            float mnBil = mix(mix(mn00, mn10, f2.x), mix(mn01, mn11, f2.x), f2.y);
            motionNoise = Sat(max(evCenter.w, mnBil)) * SStep(0.25, 0.80, speedPx);
        }
    }

    // -----------------------------------------------------------------------
    // 2) Separable narrow jittered splat.
    float sigmaBase = mix(SigmaMin, max(SigmaMin, SigmaUp), Sat(maxScale - 1.0));
    float sigmaMove = max(sigmaBase, 0.24 * maxScale);
    float sigmaSplat = mix(sigmaBase, sigmaMove, Sat(speedPx / 1.0));
    float inv2Sig2 = -0.5 / (sigmaSplat * sigmaSplat);
    vec3 sxD = mxD * scale.x;
    vec3 syD = myD * scale.y;
    vec3 sxW = exp((sxD * sxD) * inv2Sig2);
    vec3 syW = exp((syD * syD) * inv2Sig2);
    float sxSum = sxW.x + sxW.y + sxW.z;
    float splatW = sxSum * (syW.x + syW.y + syW.z);
    vec3 splatSum =
        syW.x * (sxW.x * TileAccumZ(cell + ivec2(-1, -1)).rgb + sxW.y * TileAccumZ(cell + ivec2(0, -1)).rgb + sxW.z * TileAccumZ(cell + ivec2(1, -1)).rgb) +
        syW.y * (sxW.x * TileAccumZ(cell + ivec2(-1, 0)).rgb  + sxW.y * azCenter.rgb                       + sxW.z * TileAccumZ(cell + ivec2(1, 0)).rgb) +
        syW.z * (sxW.x * TileAccumZ(cell + ivec2(-1, 1)).rgb  + sxW.y * TileAccumZ(cell + ivec2(0, 1)).rgb  + sxW.z * TileAccumZ(cell + ivec2(1, 1)).rgb);
    vec3 splatAccum = splatW > 1e-5 ? splatSum / splatW : azCenter.rgb;
    float frameWeight = 1.0 / area;
    float dep = min(splatW / (2.0 * PI * sigmaSplat * sigmaSplat), 1.05);

    // -----------------------------------------------------------------------
    // 3) History reprojection, bias-free staleness, adaptive clip & trust.
    vec2 prevPos = vec2(p) + 0.5 + velocity;
    bool valid = !Reset && all(greaterThanEqual(prevPos, vec2(0.5))) && all(lessThanEqual(prevPos, vec2(Display) - 0.5));

    vec3 histAccum = splatAccum;
    float effMass = 0.0;
    float nextBlur = 0.0;
    float lockStrength = ridge * 0.40 * (1.0 - disocc) * (1.0 - translucent);
    float nextBias = 0.0;
    float nextResidual = 0.0;
    float robust = 1.0;
    float calmBlend = 1.0;

    float maxSamples = FramesN0 * mix(1.0, 2.5, staticMix);
    vec3 dbgLoss = vec3(0.0); // OpenSO: VISTA_DEBUG == 2 (change, clip, blur history loss)

    bool isSky = (zOwn >= 0.98 * LIN_FAR) || (depthEdge2x2 && !onFgEdge && zFar2 >= 0.98 * LIN_FAR);
    if (isSky && disocc > 0.05) staticMix = 0.0;
    // Pure open sky (no nearby foreground geometry or thin-foliage staticMix): use pure-bilinear
    // reprojection and disable thin-feature lock here to stop sky Turing ripples and rotating star
    // trails, while keeping sharp Catmull-Rom on slow foreground pans and full lock on tree gaps.
    bool isPureSky = (zOwn >= 0.98 * LIN_FAR) && (zNear2 >= 0.98 * LIN_FAR) && (staticMix < 0.01);
    // Pure bilinear only on ultra-slow open-sky drift (<0.08 px/frame, e.g. rotating sky dome
    // at 240-360 Hz where blurTrust never decays and repeated sharpening grows Turing ripples);
    // fast camera pans across starry/cloudy skies keep sharp Catmull-Rom + BlurComp.
    bool skyDrift = isPureSky && speedPx < 0.08;

    if (valid && disocc < 0.98 && translucent < 0.98)
    {
        vec4 hRaw;
        vec4 hStat;
        vec2 fracOff = vec2(0.0);
        if (all(equal(velocity, vec2(0.0))))
        {
            hRaw = FETCH(HistColor, p);
            hStat = FETCH(HistStat, p);
        }
        else
        {
            hRaw = FetchHistorySharpened(prevPos, motionNoise, skyDrift, fracOff);
            hStat = texture2D(HistStat, prevPos * InvDisplay);
        }

        float storedM = max(0.0, hRaw.a);
        if (storedM > 1e-5)
        {
            vec3 histToneYcc = ToYCoCg(AccumToTone(max(vec3(0.0), hRaw.rgb)));

            float biasBound = 0.65 * contrastPeak;
            float activeBias = clamp(hStat.z, -biasBound, biasBound);
            float areaDecayExp = 4.0 / max(4.0, area);
            float fineRes = SStep(0.025, 0.075, contrastPeak) * (1.0 - signCoh);
            float resAlpha = mix(0.22, 0.22 * clamp(3.0 / max(3.0, area), 0.50, 1.0), fineRes);
            nextResidual = mix(hStat.w, gapCorr, resAlpha);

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

            float biasLearn = Sat(2.60 - changeScore) * (1.0 - disocc) * (1.0 - translucent) * Sat(storedM / 2.0);
            nextBias = clamp(mix(activeBias, gapCorr, min(0.15, BiasRate * 3.0) * biasLearn), -biasBound, biasBound);

            // OpenSO (moving silhouettes): restrict background-only clipping strictly to trailing wakes
            // (solidTrailingEdge or strong disocc) so smooth AA edges stay anti-aliased while trailing wakes flush cleanly.
            bool bgNextToMover = solidTrailingEdge || (depthEdge2x2 && !onFgEdge && disocc > 0.25);
            float moveEdgeMask = bgNextToMover ? (1.0 - max(SStep(0.003, 0.009, movingEdgeGap), SStep(0.25, 0.55, disocc))) : 1.0;

            float cutScore = max(0.0, changeScore - 0.24);
            float changeTrust = 1.0 / (1.0 + 1.25 * cutScore * cutScore);
            float steady = Sat(1.75 - changeScore) * (1.0 - disocc) * (1.0 - translucent);
            float clipSteady = Sat(1.35 - changeScore) * (1.0 - disocc) * (1.0 - translucent);
            float settled = Sat(storedM / 3.0);
            float stillW = exp(-dot(velocity, velocity) / 0.16) * moveEdgeMask;

            // Thin-feature lock with 2-hit temporal-gap confirmation + HDR-safe hold plateau.
            // OpenSO: also reject orphaned 1x1 locks left on flat road/sky (sdColor < 0.008 & ridge < 0.05)
            // after a moving character leaves, preventing floating 1x1 speckles in uniform backgrounds.
            bool orphanLock = (sdColor < 0.008) && (ridge < 0.05) && (length(histToneYcc - mu) > 0.05);
            float skyLockMask = ((isPureSky || orphanLock) ? 0.0 : 1.0) * moveEdgeMask;
            float lockContrast = SStep(0.005, 0.014, contrastPeak);
            float prevLockVal = hStat.y;
            bool wasConfirmed = prevLockVal >= 0.48;
            bool calmConfirmed = wasConfirmed && speedPx < 0.006;
            float lockChg = calmConfirmed ? sustainedChg : changeScore;
            float prevLockGate = Sat(1.35 - lockChg) * (1.0 - disocc) * (1.0 - translucent) * lockContrast * skyLockMask;
            float prevCalmChg = (calmConfirmed ? sustainedChg : changeScore) * (1.0 - max(staticMix, float(wasConfirmed) * prevLockGate) * 0.85);
            float lockCalm = (1.0 - SStep(0.003, 0.010, speedPx)) *
                             Sat(1.0 - max(0.0, prevCalmChg - 0.12) * 2.5) *
                             (1.0 - disocc) * (1.0 - translucent) * settled * skyLockMask;
            float obsWeight = mix(areaDecayExp, 1.0, Sat(dep / max(frameWeight, 0.05)));
            float confirmDecay = wasConfirmed ? pow(max(LockDecay, 0.990), obsWeight) : max(LockDecay, 0.92);
            float effLockDecay = mix(LockDecay, confirmDecay, lockCalm);
            float lockSurvive = (calmConfirmed ? (Sat(1.50 - sustainedChg) * (1.0 - disocc) * lockContrast)
                                               : (steady * (1.0 - disocc))) * skyLockMask;
            float decayedLock = prevLockVal * effLockDecay * lockSurvive;
            float ridgeHit = ridge * (1.0 - disocc) * (1.0 - translucent) * skyLockMask;
            float nextLock = decayedLock;
            if (ridgeHit > 0.15)
            {
                float confirmTarget = mix(0.86, 1.0, ridgeHit);
                if (decayedLock >= 0.48)
                    nextLock = max(decayedLock, confirmTarget);
                else if (decayedLock >= 0.08 && prevLockVal < 0.39)
                    nextLock = confirmTarget;
                else if (prevLockVal >= 0.39)
                    nextLock = (prevLockVal + 0.03 >= 0.48) ? confirmTarget : (prevLockVal + 0.03);
                else
                    nextLock = 0.40;
            }
            lockStrength = Sat(nextLock);
            float lockGate = prevLockGate;
            float lockConf = SStep(0.47, 0.62, lockStrength);
            float lockHold = lockConf * lockGate;
            changeTrust = mix(changeTrust, 1.0, lockConf * 0.92 * lockGate);

            float effCalmChg = ((lockHold > 0.5 && speedPx < 0.006) ? sustainedChg : changeScore) * (1.0 - max(staticMix, lockHold) * 0.85);
            float stillSteady = (1.0 - SStep(0.003, 0.010, speedPx)) *
                                Sat(1.0 - max(0.0, effCalmChg - 0.12) * 2.5) *
                                (1.0 - disocc) * (1.0 - translucent) * settled * moveEdgeMask;
            float deepHold = max(stillSteady, lockCalm * lockConf);
            float fineStillBoost = max(staticMix, stillSteady * lockConf);
            maxSamples = FramesN0 * mix(1.0, 2.2, deepHold) * mix(1.0, 1.8, fineStillBoost);

            // Adaptive variance clip box in [0, 1) tonemapped YCoCg.
            float moveRidgeSteady = ridge * Sat(1.20 - sustainedChg) * (1.0 - disocc) * (1.0 - translucent) * 0.72;
            float gamma = mix(GammaMin, GammaSteady, max(clipSteady, moveRidgeSteady) * settled);
            gamma = mix(gamma, GammaStill, max(stillW * clipSteady * settled, noiseIncoh * (1.0 - disocc) * (1.0 - translucent)));
            vec3 lo = mu - gamma * sd - 0.0002;
            vec3 hi = mu + gamma * sd + 0.0002;

            // OpenSO (Vista designer's patch for this game): the signCoh gate, so incoherent aliasing in camera motion is not snapped to the hull
            float boundWeight = max(Sat(speedPx / BoundSpeed) * Sat(1.0 - 1.5 * steady) * SStep(0.25, 0.70, signCoh) * (1.0 - noiseIncoh),
                                    SStep(0.85, 1.85, changeScore) * SStep(0.55, 0.85, signCoh));
            if (boundWeight > 0.01)
            {
                vec3 hullMargin = (max9 - min9) * HullMargin + 0.002;
                lo = mix(lo, max(lo, min9 - hullMargin), boundWeight);
                hi = mix(hi, min(hi, max9 + hullMargin), boundWeight);
            }

            // Background-only 3x3 clip box on bgNextToMover (<1% of pixels): clips stale foreground
            // Sim edge pixels left outside a moving silhouette straight onto the true background color.
            vec3 bgMinYcc = vec3(1e9), bgMaxYcc = vec3(-1e9);
            bool hasBgBox = false;
            if (bgNextToMover)
            {
                float zTolBg = DepthTol * zFar2 + 0.03;
                for (int by = -1; by <= 1; ++by)
                {
                    for (int bx = -1; bx <= 1; ++bx)
                    {
                        vec4 azb = TileAccumZ(cell + ivec2(bx, by));
                        if (abs(azb.w - zFar2) <= zTolBg)
                        {
                            vec3 yb = ToYCoCg(AccumToTone(azb.rgb));
                            bgMinYcc = min(bgMinYcc, yb);
                            bgMaxYcc = max(bgMaxYcc, yb);
                            hasBgBox = true;
                        }
                    }
                }
                if (hasBgBox)
                {
                    float bgTight = 1.0 - moveEdgeMask;
                    vec3 bgPad = (bgMaxYcc - bgMinYcc) * 0.10 + 0.008;
                    lo = mix(lo, max(lo, bgMinYcc - bgPad), bgTight);
                    hi = mix(hi, min(hi, bgMaxYcc + bgPad), bgTight);
                }
            }

            lo = min(lo, mix(lo, histToneYcc, lockHold));
            hi = max(hi, mix(hi, histToneYcc, lockHold));

            vec3 clipped = ClipToBox(histToneYcc, lo, hi);

            if (staticMix > 0.01 && !hasBgBox)
                clipped = mix(clipped, histToneYcc, staticMix * Sat(1.5 - 1.5 * changeScore) * (1.0 - disocc) * (1.0 - translucent));

            vec3 clipDenom = hasBgBox ? ((bgMaxYcc - bgMinYcc) * 0.5 + 0.012) : (sd + 0.012);
            float clipSteadyW = hasBgBox ? (steady * moveEdgeMask) : steady;
            float clipDist = length((histToneYcc - clipped) / clipDenom);
            float clipTrust = 1.0 / (1.0 + ClipTrustK * (1.0 - 0.85 * clipSteadyW) * clipDist * clipDist);

            // OpenSO (Vista designer's patch for this game): 0.04..0.45, so rigid zoom / orbit velocity gradients keep their history
            // (moving silhouettes): no shear boost across a depth edge, where the velocity gap is two surfaces, not shear
            float shearBoost = depthEdge2x2 ? 1.0 : mix(1.0, 2.5, SStep(0.35, 1.50, velShear));
            float stepBlur = (fracOff.x * (1.0 - fracOff.x) + fracOff.y * (1.0 - fracOff.y)) * ResampleBlur * shearBoost;
            float blur = hStat.x + stepBlur;
            float budget = BlurBudget * mix(1.0, area * maxScale, steady) * mix(1.0, 14.0, motionNoise);
            float blurTrust = exp(-blur / max(budget, 1e-4));

            float geoTrust = 1.0 - disocc;
            effMass = min(storedM, maxSamples) * geoTrust * changeTrust * clipTrust * blurTrust;

            float rejChg = (lockHold > 0.5 && speedPx < 0.006) ? sustainedChg : changeScore;
            float changeRej = SStep(1.35, 3.0, rejChg) * (1.0 - lockHold * 0.85) * 0.90;
            float disoccRej = solidTrailingEdge ? SStep(0.22, 0.72, disocc) : SStep(0.45, 0.92, disocc);
            float instantRej = max(max(translucent, disoccRej), changeRej);
            dbgLoss = vec3(max(1.0 - changeTrust, changeRej), 1.0 - clipTrust, 1.0 - blurTrust);
            if (instantRej > 0.005)
            {
                float oldFrames = (1.0 - instantRej) / max(instantRej, 1e-5);
                effMass = min(effMass, max(dep, frameWeight) * oldFrames);
            }

            bool wasClipped = any(greaterThan(abs(clipped - histToneYcc), vec3(1e-6)));
            histAccum = wasClipped ? ToneToAccum(max(vec3(0.0), FromYCoCg(clipped))) : max(vec3(0.0), hRaw.rgb);
            nextBlur = blur;

            float dev = gapErr / (0.45 * contrastPeak + 0.025);
            float glintGate = stillSteady * (1.0 - signCoh);
            robust = mix(1.0, 1.0 / (1.0 + (dev / 3.0) * (dev / 3.0)), glintGate);

            float mScale = sqrt(areaDecayExp);
            float hdrStill = SStep(0.80, 1.80, Peak(histAccum)) * stillSteady * Sat((storedM - 6.0 * mScale) / (8.0 * mScale));
            float calmFineHold = max(stillSteady * max(staticMix, lockConf) * Sat((storedM - 10.0 * mScale) / (10.0 * mScale)), hdrStill);
            float calmFloor = mix(0.52, 0.44, Sat((area - 4.0) / 5.0));
            calmBlend = mix(1.0, calmFloor, calmFineHold);
        }
    }

    // -----------------------------------------------------------------------
    // 4) Lazy spatial reconstruction (clamped 4x4 Lanczos-2 + two-surface edge seed).
    float maturity = Sat(effMass / mix(1.5, 2.5, Sat(maxScale - 1.0)));
    float splatMix = maturity * (1.0 - motionNoise);
    vec3 reconAccum = splatAccum;
    if (splatMix < 0.999)
    {
        vec3 lSum = vec3(0.0);
        float lW = 0.0;
        float wx[4];
        float wy[4];
        for (int li = 0; li < 4; ++li)
        {
            float ldx = float(base.x + li - 1) - grid.x;
            float ldy = float(base.y + li - 1) - grid.y;
            wx[li] = Lanczos2Sq(ldx * ldx);
            wy[li] = Lanczos2Sq(ldy * ldy);
        }
        float rowW = wx[0] + wx[1] + wx[2] + wx[3];
        for (int ly = 0; ly < 4; ++ly)
        {
            ivec2 rowBase = ivec2(base.x - 1, base.y + ly - 1);
            vec3 rowC = wx[0] * TileAccumZ(rowBase).rgb
                      + wx[1] * TileAccumZ(rowBase + ivec2(1, 0)).rgb
                      + wx[2] * TileAccumZ(rowBase + ivec2(2, 0)).rgb
                      + wx[3] * TileAccumZ(rowBase + ivec2(3, 0)).rgb;
            lSum += wy[ly] * rowC;
            lW += wy[ly] * rowW;
        }
        vec3 c00 = TileAccumZ(base).rgb;
        vec3 c10 = TileAccumZ(base + ivec2(1, 0)).rgb;
        vec3 c01 = TileAccumZ(base + ivec2(0, 1)).rgb;
        vec3 c11 = TileAccumZ(base + ivec2(1, 1)).rgb;
        vec3 lMin = min(min(c00, c10), min(c01, c11));
        vec3 lMax = max(max(c00, c10), max(c01, c11));
        reconAccum = lW > 1e-5 ? clamp(lSum / lW, lMin, lMax) : azCenter.rgb;

        if (EdgeSeed > 0.0 && area > 1.01 && maturity < 0.65 && translucent < 0.1)
        {
            vec3 edgeColor;
            if (TryTwoSurfaceEdgeSeed(grid, cell, scale, edgeColor))
            {
                float seedW = Sat(depthEdge2x2 ? EdgeSeed * 1.15 : EdgeSeed);
                reconAccum = mix(reconAccum, edgeColor, seedW * (1.0 - maturity));
            }
        }
    }

    // -----------------------------------------------------------------------
    // 5) Progressive blend & state update.
    vec3 feed = mix(reconAccum, splatAccum, splatMix);
    float wNoise = mix(frameWeight, max(dep, frameWeight), 1.0 - maturity);
    float wCur = mix(mix(max(dep, frameWeight), wNoise, motionNoise), dep, splatMix) * robust;
    float wBlend = wCur * calmBlend;
    float t = effMass > 1e-5 ? wBlend / (wBlend + effMass) : 1.0;

    vec3 resolved = effMass > 1e-5 ? mix(histAccum, feed, t) : reconAccum;
    float nextM = effMass > 1e-5 ? min(effMass + wCur, maxSamples) : frameWeight;
    nextBlur = effMass > 1e-5 ? mix(nextBlur, 0.0, t) : 0.0;
    if (effMass <= 1e-5) { nextResidual = 0.0; nextBias = 0.0; }

    // OpenSO: gamma-encoded RGBA8 output
    gl_FragData[0] = vec4(LinearToSrgb(Sat(FromAccum(resolved) * PreExposure)), 1.0);
#ifdef VISTA_DEBUG
    // OpenSO diagnostic (OPENSO_VISTA_DEBUG=1 or 2), over a dimmed grey image.
    // 1: red = little history kept (1 - effective mass / FramesN0), green = translucent, blue = disocclusion.
    // 2: why history is lost: red = change detection (trust + instant rejection), green = colour clip,
    //    blue = accumulated resampling blur.
    float dbgLuma = dot(gl_FragData[0].rgb, vec3(0.299, 0.587, 0.114)) * 0.35;
#if VISTA_DEBUG == 2
    gl_FragData[0] = vec4(Sat(vec3(dbgLuma) + 0.85 * dbgLoss), 1.0);
#else
    gl_FragData[0] = vec4(Sat(vec3(dbgLuma) + 0.85 * vec3(1.0 - Sat(effMass / FramesN0), translucent, disocc)), 1.0);
#endif
#endif
    gl_FragData[1] = vec4(resolved, nextM);
    gl_FragData[2] = vec4(nextBlur, lockStrength, nextBias, nextResidual);
}
#endif
