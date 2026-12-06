using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using FSO.Common.Utils;
using FSO.Common.Rendering.Framework.Camera;

namespace FSO.LotView.Utils
{
    /// <summary>
    /// Ambient occlusion: a pixel-shader port of Intel's XeGTAO (XeGTAO.fx). Runs at PPXDepthEngine.AOFunc,
    /// the first stage of the post chain (before the temporal resolve and upscaler). Passes: depth MIP prefilter
    /// (levels 1-4 into small targets, then everything copied into one
    /// atlas), the horizon search, one or two edge-aware denoise passes, and the composite.
    /// </summary>
    public static class AOPass
    {
        // The reference's default final power. The game's intensity setting (0..2, default 1) scales it.
        private const float FINAL_VALUE_POWER = 2.2f;
        private const float DENOISE_BLUR_BETA = 1.2f;

        // debug: 0 = normal, 1 = final AO grayscale, 2 = reconstructed normals, 3 = depth
        public static int DebugMode;

        // velocity .b is view-space depth / 800 (PackDepth in VelocityCommon.fxh), whatever the camera's far plane
        private const float FarPlane = 800.0f;
        // camera projection, set by World.PreDraw each frame
        public static Matrix InvProjection = Matrix.Identity;

        private static int _Frame;

        // 64x64 Hilbert-curve-ordered R2 noise, the reference's SpatioTemporalNoise for noise index 0. Other
        // indices only add a constant to the R2 index, which the shader applies as NoiseOffset.
        private static Texture2D _NoiseTex;
        private const int HILBERT_WIDTH = 64;
        private const double R2_X = 0.75487766624669276005, R2_Y = 0.5698402909980532659114;

        private static uint HilbertIndex(uint posX, uint posY)
        {
            uint index = 0;
            for (uint curLevel = HILBERT_WIDTH / 2; curLevel > 0; curLevel /= 2)
            {
                uint regionX = (posX & curLevel) > 0 ? 1u : 0u;
                uint regionY = (posY & curLevel) > 0 ? 1u : 0u;
                index += curLevel * curLevel * ((3 * regionX) ^ regionY);
                if (regionY == 0)
                {
                    if (regionX == 1)
                    {
                        posX = HILBERT_WIDTH - 1 - posX;
                        posY = HILBERT_WIDTH - 1 - posY;
                    }
                    uint temp = posX;
                    posX = posY;
                    posY = temp;
                }
            }
            return index;
        }

        private static double Frac(double x) => x - Math.Floor(x);

        private static void EnsureNoise(GraphicsDevice gd)
        {
            if (_NoiseTex != null && !_NoiseTex.IsDisposed) return;
            var noise = new Vector4[HILBERT_WIDTH * HILBERT_WIDTH];
            for (uint y = 0; y < HILBERT_WIDTH; y++)
                for (uint x = 0; x < HILBERT_WIDTH; x++)
                {
                    uint index = HilbertIndex(x, y);
                    noise[y * HILBERT_WIDTH + x] = new Vector4((float)Frac(0.5 + index * R2_X), (float)Frac(0.5 + index * R2_Y), 0f, 0f);
                }
            _NoiseTex?.Dispose();
            _NoiseTex = new Texture2D(gd, HILBERT_WIDTH, HILBERT_WIDTH, false, SurfaceFormat.Vector4);
            _NoiseTex.SetData(noise);
        }

        private static void PassThrough(GraphicsDevice gd, RenderTarget2D src)
        {
            gd.BlendState = BlendState.Opaque;
            using (var sb = new SpriteBatch(gd))
            {
                sb.Begin(blendState: BlendState.Opaque);
                sb.Draw(src, new Rectangle(0, 0, gd.Viewport.Width, gd.Viewport.Height), Color.White);
                sb.End();
            }
        }

        public static void Draw(GraphicsDevice gd, RenderTarget2D src)
        {
            var effect = WorldContent.GTAO;
            var velRT = PPXDepthEngine.GetVelocityTarget();
            var normalRT = PPXDepthEngine.GetNormalTarget();
            var ao = PPXDepthEngine.GetAOTarget();
            var ao2 = PPXDepthEngine.GetAOTarget2();
            var atlas = PPXDepthEngine.GetAODepthAtlas();
            if (effect == null || velRT == null || normalRT == null || ao == null || ao2 == null || atlas == null)
            {
                PassThrough(gd, src); // missing dependencies
                return;
            }

            var cfg = WorldConfig.Current;
            var dst = gd.GetRenderTargets();
            var verts = WorldContent.GetTextureVerts(gd);
            gd.BlendState = BlendState.Opaque;

            EnsureNoise(gd);

            int w = ao.Width, h = ao.Height;
            var atlasBase = PPXDepthEngine.AODepthBase;

            // View-space x/z and y/z (x right, y UP, z forward, as in the reference: its slice maths pairs a screen
            // step of (cos, -sin) with the view direction (cos, sin)) as affine functions of the screen uv, from the
            // inverse projection, so any FOV, aspect, zoom or off-centre projection is handled.
            var add = ViewRatio(0f, 0f);
            var mul = new Vector2(ViewRatio(1f, 0f).X - add.X, ViewRatio(0f, 1f).Y - add.Y);
            var pixelSize = new Vector2(1f / w, 1f / h);

            // AO is the first stage of the post chain (PPXDepthEngine.DrawBackbuffer), so a temporal resolve after it
            // integrates both the noise and the prepass's camera jitter. With one, vary the noise every frame (the
            // reference's setup: noise index % 64, one "sharp" denoise). Without one, keep the noise fixed and denoise
            // twice ("medium"), or it would shimmer.
            bool temporal = PPXDepthEngine.TAAFunc != null;
            int noiseIndex = temporal ? (_Frame++ % 64) : 0;
            int denoisePasses = temporal ? 1 : 2;

            var p = effect.Parameters;
            p["ViewportSize"]?.SetValue(new Vector2(w, h));
            p["ViewportPixelSize"]?.SetValue(pixelSize);
            p["NDCToViewMul"]?.SetValue(mul);
            p["NDCToViewAdd"]?.SetValue(add);
            p["NDCToViewMul_x_PixelSize"]?.SetValue(mul * pixelSize);
            p["FarPlane"]?.SetValue(FarPlane);
            p["EffectRadius"]?.SetValue(Math.Max(cfg.AORadius, 0.01f));
            p["FinalValuePower"]?.SetValue(FINAL_VALUE_POWER * Math.Max(cfg.AOIntensity, 0f));
            p["DenoiseBlurBeta"]?.SetValue(DENOISE_BLUR_BETA);
            p["NoiseScale"]?.SetValue(new Vector2(w / (float)HILBERT_WIDTH, h / (float)HILBERT_WIDTH));
            p["NoiseOffset"]?.SetValue(new Vector2((float)Frac(288.0 * noiseIndex * R2_X), (float)Frac(288.0 * noiseIndex * R2_Y)));
            p["AtlasBase"]?.SetValue(new Vector2(atlasBase.X, atlasBase.Y));
            p["AtlasInvSize"]?.SetValue(new Vector2(1f / atlas.Width, 1f / atlas.Height));
            p["velocityTex"]?.SetValue(velRT);
            p["normalTex"]?.SetValue(normalRT);
            p["noiseTex"]?.SetValue(_NoiseTex);

            // ---- depth MIP chain: level 1 from the velocity target's depth, 2-4 each from the level above
            for (int level = 1; level < PPXDepthEngine.AO_DEPTH_MIPS; level++)
            {
                var mip = PPXDepthEngine.GetAODepthMip(level);
                gd.SetRenderTarget(mip);
                p["PrefilterDstPx2"]?.SetValue(new Vector2(mip.Width * 2, mip.Height * 2));
                if (level == 1)
                {
                    // level 0 is the AO grid (the velocity target is sampled at AO-grid texel centres)
                    p["PrefilterSrcInvPx"]?.SetValue(pixelSize);
                    ApplyDraw(gd, effect, "PrefilterFromVelocity", verts);
                }
                else
                {
                    var above = PPXDepthEngine.GetAODepthMip(level - 1);
                    p["PrefilterSrcInvPx"]?.SetValue(new Vector2(1f / above.Width, 1f / above.Height));
                    p["mipSrcTex"]?.SetValue(above);
                    ApplyDraw(gd, effect, "PrefilterMip", verts);
                }
            }

            // ---- the atlas: level 0 at the origin, levels 1-4 stacked in the column to its right
            gd.SetRenderTarget(atlas);
            gd.Viewport = new Viewport(0, 0, w, h);
            ApplyDraw(gd, effect, "CopyVelocityDepth", verts);
            int y = 0;
            for (int level = 1; level < PPXDepthEngine.AO_DEPTH_MIPS; level++)
            {
                var mip = PPXDepthEngine.GetAODepthMip(level);
                gd.Viewport = new Viewport(atlasBase.X, y, mip.Width, mip.Height);
                p["mipSrcTex"]?.SetValue(mip);
                ApplyDraw(gd, effect, "CopyMip", verts);
                y += mip.Height;
            }
            GfxStats.Mark("ao-depth");

            if (DebugMode == 2 || DebugMode == 3)
            {
                gd.SetRenderTargets(dst);
                p["depthAtlasTex"]?.SetValue(atlas);
                ApplyDraw(gd, effect, DebugMode == 2 ? "DebugNormal" : "DebugDepth", verts);
                return;
            }

            // ---- horizon search
            gd.SetRenderTarget(ao);
            p["depthAtlasTex"]?.SetValue(atlas);
            ApplyDraw(gd, effect, "MainPass", verts);
            GfxStats.Mark("ao-main");

            // ---- denoise: intermediate passes keep the working scale, the last applies it
            var read = ao;
            var write = ao2;
            for (int i = 0; i < denoisePasses; i++)
            {
                gd.SetRenderTarget(write);
                p["aoTex"]?.SetValue(read);
                ApplyDraw(gd, effect, (i == denoisePasses - 1) ? "DenoiseFinal" : "DenoisePass", verts);
                var t = read; read = write; write = t;
            }
            GfxStats.Mark("ao-denoise");

            // ---- composite onto the scene
            gd.SetRenderTargets(dst);
            p["aoFinalTex"]?.SetValue(read);
            if (DebugMode == 1)
            {
                ApplyDraw(gd, effect, "DebugAO", verts);
                return;
            }
            p["colorTex"]?.SetValue(src);
            ApplyDraw(gd, effect, "Composite", verts);
        }

        // view-space (x/z, y/z) with y up and z forward, at screen uv (u, v)
        private static Vector2 ViewRatio(float u, float v)
        {
            var ndc = new Vector4(2f * u - 1f, 1f - 2f * v, 0f, 1f);
            var q = Vector4.Transform(ndc, InvProjection);
            if (Math.Abs(q.W) > 1e-8f) q /= q.W;
            float depth = -q.Z; // right-handed view space looks down -z
            if (Math.Abs(depth) < 1e-8f) depth = 1e-8f;
            return new Vector2(q.X / depth, q.Y / depth);
        }

        /// <summary>
        /// Snapshot the active camera's projection for the AO shader. Called from World.PreDraw.
        /// </summary>
        public static void SetCamera(BasicCamera cam, float viewportAspect)
        {
            if (cam == null) return;
            InvProjection = Matrix.Invert(cam.Projection);
        }

        private static void ApplyDraw(GraphicsDevice gd, Effect effect, string technique, VertexBuffer verts)
        {
            var tech = effect.Techniques[technique];
            if (tech == null) return;
            effect.CurrentTechnique = tech;
            effect.CurrentTechnique.Passes[0].Apply();
            gd.SetVertexBuffer(verts);
            gd.DrawPrimitives(PrimitiveType.TriangleStrip, 0, 2);
        }
    }
}
