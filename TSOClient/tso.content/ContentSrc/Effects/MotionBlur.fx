// MotionBlur.fx — McGuire et al. 2012 reconstruction-filter motion blur (TileMax -> NeighborMax -> reconstruction).
// Velocity buffer (HalfVector4, MRT1): .rg = per-frame screen-space velocity (UV units), .b = normalized
// linear view distance (clip.w / far=800), .a = valid mask. Unwritten pixels clear to (0,0,1,0) = static far bg.
// The a = 1 - 0.5*r reactive band (a in [0.5, 0.75], e.g. rain streaks) is SELF-DEPICTING content: it
// already draws its own motion trail, so motion blur must treat it as static — reconstruction-smearing
// it along its (very fast) fall velocity double-blurs the streak and drags whole tiles with it.

#define TILEK 20          // tile size in velocity-buffer texels
#define SAMPLES 15        // reconstruction taps along the dominant velocity
#define SOFT_Z 0.0125     // depth-compare softness in normalized-linear-depth units (~10 world units / far 800)
#define HALF_PI 1.5707963

float2 SourceTexel;       // 1 / velocity-buffer resolution      (TileMax)
float2 TileCount;         // TileMax resolution: ceil(velocity resolution / TILEK)
float2 TileTexel;         // 1 / TileMax resolution              (NeighborMax)
float2 TileUVScale;       // screen uv -> tile uv: velocity resolution / (TILEK * TileCount). The last tile row and
                          // column overhang the screen, so the tile grid is slightly larger than the screen.
float2 ScreenSizePx;      // reconstruction output resolution in px
float  ShutterScale;      // shutter fraction (0..1): velocity is per-frame, * this = exposure motion
float  SubPx;             // "sub" dead zone: per-frame motion below this many output px produces no blur
float  MaxBlurPx;         // longest blur, in output px. Keeps the taps close together (see BlurVel)
float  TileJitter;        // NeighborMax lookup dither in tiles (hides the tile-grid seams on fast rotation)

texture colorTex;
sampler colorSampler = sampler_state {
    texture = <colorTex>;
    AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = LINEAR; MAGFILTER = LINEAR;
};

texture velocityTex;
sampler velocitySampler = sampler_state {
    texture = <velocityTex>;
    AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};

texture tileMaxTex;
sampler tileMaxSampler = sampler_state {
    texture = <tileMaxTex>;
    AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};

texture neighborMaxTex;
sampler neighborMaxSampler = sampler_state {
    texture = <neighborMaxTex>;
    AddressU = CLAMP; AddressV = CLAMP;
    MIPFILTER = NONE; MINFILTER = POINT; MAGFILTER = POINT;
};

struct VSIn  { float4 Position : SV_Position0; float2 Coord : TEXCOORD0; };
struct VSOut { float4 Position : SV_Position0; float2 Coord : TEXCOORD0; };

VSOut VS(VSIn input)
{
    VSOut o = (VSOut)0;
    o.Position = input.Position;
    o.Coord = input.Coord;
    o.Coord.y = 1 - o.Coord.y; // match SSAA/FXAA/FSR fullscreen convention
    return o;
}

// ----------------------------------------------------------------------------- Pass 1: TileMax
// Reduce velocity to KxK tiles, keeping the max-magnitude velocity. Output .b = magnitude (UV units).
// Separable: a horizontal pass (TileMaxX: tiles wide, velocity high) then a vertical one (TileMaxY), each
// K taps per pixel. Tile i covers velocity texels [i*K, i*K + K). Taps sit on texel centres: a point
// sample on a texel boundary may land on either neighbour.
float4 TileMaxTap(float2 uv, float4 best)
{
    float4 s = tex2Dlod(velocitySampler, float4(uv, 0, 0));
    // unwritten OR reactive-band (self-depicting) = skip
    float m = (s.a < 0.9) ? 0.0 : length(s.rg);
    return (m > best.b) ? float4(s.rg, m, 1) : best;
}

float4 TileMaxX_PS(VSOut input) : COLOR0
{
    float x0 = floor(input.Coord.x * TileCount.x) * TILEK + 0.5;
    float4 best = float4(0, 0, 0, 1);
    [unroll] for (int k = 0; k < TILEK; k++)
        best = TileMaxTap(float2((x0 + k) * SourceTexel.x, input.Coord.y), best);
    return best;
}

float4 TileMaxY_PS(VSOut input) : COLOR0
{
    float y0 = floor(input.Coord.y * TileCount.y) * TILEK + 0.5;
    float4 best = float4(0, 0, 0, 1);
    [unroll] for (int k = 0; k < TILEK; k++)
    {
        float4 s = tex2Dlod(tileMaxSampler, float4(input.Coord.x, (y0 + k) * SourceTexel.y, 0, 0));
        best = (s.b > best.b) ? s : best;
    }
    return best;
}

// ----------------------------------------------------------------------------- Pass 2: NeighborMax
// 3x3 dilation of TileMax so streaks from adjacent tiles are still reconstructed here.
float4 NeighborMax_PS(VSOut input) : COLOR0
{
    float2 best = float2(0, 0);
    float bestMag = 0;
    [unroll] for (int dx = -1; dx <= 1; dx++)
    {
        [unroll] for (int dy = -1; dy <= 1; dy++)
        {
            float4 s = tex2Dlod(tileMaxSampler, float4(input.Coord + float2(dx, dy) * TileTexel, 0, 0));
            if (s.b > bestMag) { bestMag = s.b; best = s.rg; }
        }
    }
    return float4(best, bestMag, 1);
}

// ----------------------------------------------------------------------------- Pass 3: Reconstruction
// Interleaved gradient noise (Jimenez) — per-pixel jitter to break up tap banding.
float IGN(float2 p)
{
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

// McGuire soft depth compare: ~1 when za is clearly in front of zb (smaller = nearer).
float SoftDepth(float za, float zb) { return saturate(1.0 - (za - zb) / SOFT_Z); }
// Cone: a blurry sample covers points up to its velocity magnitude away, falling off.
float Cone(float distPx, float magPx) { return saturate(1.0 - distPx / magPx); }
// Cylinder: ~1 inside the blur extent — for two mutually-blurry samples.
float Cylinder(float distPx, float magPx) { return 1.0 - smoothstep(0.95 * magPx, 1.05 * magPx + 1e-3, distPx); }
// "Sub" dead zone: shrink a per-frame velocity's magnitude by SubPx output pixels, clamping at zero —
// idle/micro motion produces NO blur instead of a faint smear, and real motion loses only the sub
// amount. Applied at every velocity read in reconstruction; TileMax/NeighborMax only select the
// max-magnitude vector and the shrink preserves that ordering, so they stay untouched.
float2 SubVel(float2 v)
{
    float magPx = length(v * ScreenSizePx);
    return v * (max(magPx - SubPx, 0.0) / max(magPx, 1e-4));
}

// The exposure-time motion the reconstruction blurs along: dead zone, shutter, then a length cap.
// Without the cap a fast camera move (the lot-to-city zoom moves every pixel by a large part of the
// screen) spreads the taps over hundreds of pixels: slow, because every fetch misses the texture
// cache, and wrong, because NeighborMax only knows about motion from the adjacent tiles.
float2 BlurVel(float2 v)
{
    float2 e = SubVel(v) * ShutterScale;
    float magPx = length(e * ScreenSizePx);
    return e * (min(magPx, MaxBlurPx) / max(magPx, 1e-4));
}

float4 Reconstruction_PS(VSOut input) : COLOR0
{
    float2 uv = input.Coord;
    float4 centerColor = tex2D(colorSampler, uv);

    float jitter = IGN(uv * ScreenSizePx) - 0.5;

    // Jittered NeighborMax lookup (McGuire): the tile grid's dominant-velocity discontinuities read
    // as blocky seams where adjacent tiles disagree — visible on fast rotations. Dithering the
    // lookup by up to +/-TileJitter tiles per pixel turns the seam into noise the reconstruction
    // filter absorbs. Second IGN decorrelates the axes so the dither isn't a diagonal streak.
    float2 tileOfs = float2(jitter, IGN(uv * ScreenSizePx + 59.0) - 0.5) * (2.0 * TileJitter) * TileTexel;
    float4 nm = tex2Dlod(neighborMaxSampler, float4(uv * TileUVScale + tileOfs, 0, 0));
    float2 nmVel = BlurVel(nm.rg);
    float nmMagPx = length(nmVel * ScreenSizePx);

    if (nmMagPx < 0.5) return centerColor;

    float4 cVel4 = tex2Dlod(velocitySampler, float4(uv, 0, 0));
    float2 cVel = BlurVel((cVel4.a < 0.9) ? float2(0.0, 0.0) : cVel4.rg); // reactive band = static
    float cDepth = (cVel4.a < 0.5) ? 1.0 : cVel4.b;          // unwritten center = far bg
    float cMagPx = max(length(cVel * ScreenSizePx), 0.5);

    // McGuire center-tap weighting: 1/velocity keeps slow/static pixels crisp.
    float weight = 1.0 / cMagPx;
    float4 sum = centerColor * weight;

    [loop] for (int i = 0; i < SAMPLES; i++)
    {
        // t spans [-1, 1]; the depth+cone weights make the trail one-sided despite symmetric sampling.
        float t = lerp(-1.0, 1.0, (float(i) + jitter + 1.0) / (float(SAMPLES) + 1.0));
        float2 sampUV = uv + nmVel * t;

        float4 sVel4 = tex2Dlod(velocitySampler, float4(sampUV, 0, 0));
        float2 sVel = BlurVel((sVel4.a < 0.9) ? float2(0.0, 0.0) : sVel4.rg); // reactive band = static
        float sDepth = (sVel4.a < 0.5) ? 1.0 : sVel4.b;     // unwritten sample = far bg
        float sMagPx = max(length(sVel * ScreenSizePx), 0.5);

        float distPx = abs(t) * nmMagPx;

        float front = SoftDepth(cDepth, sDepth);  // center in front of sample
        float back  = SoftDepth(sDepth, cDepth);  // sample in front of center

        float w = 0;
        // (a) blurry foreground sample smearing over the center.
        w += back  * Cone(distPx, sMagPx);
        // (b) blurry center streaking across the background.
        w += front * Cone(distPx, cMagPx);
        // (c) both blurry in the same depth range.
        w += 2.0 * Cylinder(distPx, sMagPx) * Cylinder(distPx, cMagPx);

        sum += tex2Dlod(colorSampler, float4(sampUV, 0, 0)) * w;
        weight += w;
    }

    return sum / max(weight, 1e-4);
}

technique TileMaxX
{
    pass MainPass
    {
#if SM4
        VertexShader = compile vs_4_0 VS();
        PixelShader  = compile ps_4_0 TileMaxX_PS();
#else
        VertexShader = compile vs_3_0 VS();
        PixelShader  = compile ps_3_0 TileMaxX_PS();
#endif
    }
}

technique TileMaxY
{
    pass MainPass
    {
#if SM4
        VertexShader = compile vs_4_0 VS();
        PixelShader  = compile ps_4_0 TileMaxY_PS();
#else
        VertexShader = compile vs_3_0 VS();
        PixelShader  = compile ps_3_0 TileMaxY_PS();
#endif
    }
}

technique NeighborMax
{
    pass MainPass
    {
#if SM4
        VertexShader = compile vs_4_0 VS();
        PixelShader  = compile ps_4_0 NeighborMax_PS();
#else
        VertexShader = compile vs_3_0 VS();
        PixelShader  = compile ps_3_0 NeighborMax_PS();
#endif
    }
}

technique Reconstruction
{
    pass MainPass
    {
#if SM4
        VertexShader = compile vs_4_0 VS();
        PixelShader  = compile ps_4_0 Reconstruction_PS();
#else
        VertexShader = compile vs_3_0 VS();
        PixelShader  = compile ps_3_0 Reconstruction_PS();
#endif
    }
}
