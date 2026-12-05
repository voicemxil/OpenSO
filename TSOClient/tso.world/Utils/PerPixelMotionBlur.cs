using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using FSO.Common.Utils;

namespace FSO.LotView.Utils
{
    /// <summary>
    /// Per-pixel motion blur (McGuire 2012): TileMax -> NeighborMax -> depth-aware reconstruction.
    /// Velocity buffer packs .rg = per-frame UV velocity, .b = linear depth, .a = valid mask.
    /// Runs at PPXDepthEngine.MotionBlurFunc, between scale-resolve and post-AA.
    /// </summary>
    public static class PerPixelMotionBlur
    {
        // Code tunables (deliberately not in the graphics menu).
        // "Sub" dead zone (Xenoblade-style): per-frame motion below this many output px produces no
        // blur at all — idle animations and micro camera drift stay crisp; larger motions lose only
        // the sub amount off their blur length.
        public static float SubPx = 0.5f;
        // NeighborMax lookup dither, in tiles (0 = off, 0.5 = up to half a tile): the velocity tile
        // grid's discontinuities read as blocky seams during fast rotation; dithering the lookup
        // turns the seam into noise the reconstruction filter absorbs.
        public static float TileJitter = 0.5f;

        public static void Draw(GraphicsDevice gd, RenderTarget2D src)
        {
            var effect = WorldContent.MotionBlur;
            var velocity = PPXDepthEngine.GetVelocityTarget();
            var tileMax = PPXDepthEngine.GetMBTileMax();
            var neighborMax = PPXDepthEngine.GetMBNeighborMax();
            if (effect == null || velocity == null || tileMax == null || neighborMax == null || PPXDepthEngine.GetMBTileMaxX() == null)
            {
                // anything missing - plain blit
                gd.BlendState = BlendState.Opaque;
                using (var sb = new SpriteBatch(gd))
                {
                    sb.Begin(blendState: BlendState.Opaque);
                    sb.Draw(src, new Rectangle(0, 0, gd.Viewport.Width, gd.Viewport.Height), Color.White);
                    sb.End();
                }
                return;
            }

            // save the chain's bound destination; the tile passes rebind targets
            var dst = gd.GetRenderTargets();
            var verts = WorldContent.GetTextureVerts(gd);
            gd.BlendState = BlendState.Opaque;

            // TileMax, separable: K taps across into TileMaxX, then K taps down into TileMax
            var tileMaxX = PPXDepthEngine.GetMBTileMaxX();
            var sourceTexel = new Vector2(1f / velocity.Width, 1f / velocity.Height);
            var tileCount = new Vector2(tileMax.Width, tileMax.Height);
            effect.Parameters["SourceTexel"]?.SetValue(sourceTexel);
            effect.Parameters["TileCount"]?.SetValue(tileCount);
            gd.SetRenderTarget(tileMaxX);
            effect.Parameters["velocityTex"]?.SetValue(velocity);
            ApplyAndDraw(gd, effect, "TileMaxX", verts);

            gd.SetRenderTarget(tileMax);
            effect.Parameters["tileMaxTex"]?.SetValue(tileMaxX);
            ApplyAndDraw(gd, effect, "TileMaxY", verts);

            gd.SetRenderTarget(neighborMax);
            effect.Parameters["tileMaxTex"]?.SetValue(tileMax);
            effect.Parameters["TileTexel"]?.SetValue(new Vector2(1f / tileMax.Width, 1f / tileMax.Height));
            ApplyAndDraw(gd, effect, "NeighborMax", verts);

            gd.SetRenderTargets(dst);
            effect.Parameters["colorTex"]?.SetValue(src);
            effect.Parameters["velocityTex"]?.SetValue(velocity);
            effect.Parameters["neighborMaxTex"]?.SetValue(neighborMax);
            effect.Parameters["ScreenSizePx"]?.SetValue(new Vector2(gd.Viewport.Width, gd.Viewport.Height));
            // shutter fraction 0..1; velocity is per-frame, so blur length tracks frame time
            effect.Parameters["ShutterScale"]?.SetValue(WorldConfig.Current.MotionBlurAmount);
            effect.Parameters["SubPx"]?.SetValue(SubPx);
            // cap the blur length at 4% of the screen height (never under two tiles' worth of pixels)
            effect.Parameters["MaxBlurPx"]?.SetValue(System.Math.Max(2f * PPXDepthEngine.MB_TILE_SIZE, 0.04f * gd.Viewport.Height));
            effect.Parameters["TileJitter"]?.SetValue(TileJitter);
            // the tile grid overhangs the velocity buffer by up to K-1 texels; map screen uv onto it
            effect.Parameters["TileUVScale"]?.SetValue(new Vector2(
                velocity.Width / (float)(PPXDepthEngine.MB_TILE_SIZE * tileMax.Width),
                velocity.Height / (float)(PPXDepthEngine.MB_TILE_SIZE * tileMax.Height)));
            ApplyAndDraw(gd, effect, "Reconstruction", verts);
        }

        private static void ApplyAndDraw(GraphicsDevice gd, Effect effect, string technique, VertexBuffer verts)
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
