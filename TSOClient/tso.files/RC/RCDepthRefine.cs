using Microsoft.Xna.Framework;
using System;

namespace FSO.Files.RC
{
    /// <summary>
    /// A better depth map for reconstruction than the sprite's own 8-bit z-buffer.
    ///
    /// The z-buffer stores 256 depth steps, so every slope becomes a staircase of flat bands (the stripes
    /// on a shower panel) and curved surfaces come out as noise. Meshed directly, that is what makes fine
    /// detail look garbled.
    ///
    /// Joint bilateral filtering (optionally upsampling): each pixel's depth becomes a weighted mean of
    /// nearby pixels' depths, weighted by distance, by how alike their colour is (so depth edges follow
    /// the sprite's colour edges) and by how alike their depth is (so separate surfaces never blend).
    /// Within one surface the steps average out to a smooth fractional depth; edges, gaps and thin
    /// parts stay where they were.
    /// </summary>
    public static class RCDepthRefine
    {
        public static int Radius = 2;
        /// <summary>Spatial falloff, in source pixels.</summary>
        public static float SigmaSpace = 1.2f;
        /// <summary>Colour falloff (0-255 per channel).</summary>
        public static float SigmaColour = 18f;
        /// <summary>Depth falloff, in depth steps.</summary>
        public static float SigmaDepth = 6f;

        /// <summary>
        /// The input at <paramref name="factor"/> times the resolution, with fractional depth in DepthF
        /// (Depth keeps the coverage, rounded). Sprite space is scaled to match, so the mesh comes out in
        /// the same place and texture coordinates still address the original sprite. Without
        /// colour (the game may have released it once the texture is uploaded) only depth and distance
        /// weigh.
        /// </summary>
        public static RCSpriteInput Refine(in RCSpriteInput input, Color[] colour, int factor)
        {
            int w = input.Width, h = input.Height;
            int wo = w * factor, ho = h * factor;
            var depth = input.Depth;
            var outF = new float[wo * ho];
            var outB = new byte[wo * ho];
            float inv2s = 1f / (2 * SigmaSpace * SigmaSpace);
            float inv2c = 1f / (2 * SigmaColour * SigmaColour);
            float inv2d = 1f / (2 * SigmaDepth * SigmaDepth);
            int r = Radius;

            for (int y = 0; y < ho; y++)
            {
                float ly = (y + 0.5f) / factor - 0.5f;
                int ny = Math.Clamp((int)MathF.Round(ly), 0, h - 1);
                for (int x = 0; x < wo; x++)
                {
                    float lx = (x + 0.5f) / factor - 0.5f;
                    int nx = Math.Clamp((int)MathF.Round(lx), 0, w - 1);
                    int ni = ny * w + nx;
                    int o = y * wo + x;
                    var dref = depth[ni];
                    if (dref == 255)
                    {
                        outF[o] = 255;
                        outB[o] = 255;
                        continue;
                    }
                    var gc = colour != null ? colour[ni] : default;
                    bool useColour = colour != null;
                    float acc = 0, wsum = 0;
                    for (int sy = Math.Max(0, ny - r); sy <= Math.Min(h - 1, ny + r); sy++)
                    {
                        for (int sx = Math.Max(0, nx - r); sx <= Math.Min(w - 1, nx + r); sx++)
                        {
                            int si = sy * w + sx;
                            var ds = depth[si];
                            if (ds == 255) continue;
                            float dy = sy - ly, dx = sx - lx;
                            float cr = 0, cg = 0, cb = 0;
                            if (useColour)
                            {
                                var c = colour[si];
                                cr = c.R - gc.R; cg = c.G - gc.G; cb = c.B - gc.B;
                            }
                            float dd = ds - dref;
                            float wgt = MathF.Exp(-(dx * dx + dy * dy) * inv2s
                                - (cr * cr + cg * cg + cb * cb) * inv2c
                                - dd * dd * inv2d);
                            acc += wgt * ds;
                            wsum += wgt;
                        }
                    }
                    var d = wsum > 1e-6f ? acc / wsum : dref;
                    outF[o] = d;
                    outB[o] = (byte)Math.Clamp((int)MathF.Round(d), 0, 254);
                }
            }

            var result = input;
            result.Width = wo;
            result.Height = ho;
            result.Depth = outB;
            result.DepthF = outF;
            if (factor != 1)
            {
                result.Pos = input.Pos * factor;
                result.SprMat = Matrix.CreateScale(1f / factor, 1f / factor, 1) * input.SprMat;
            }
            return result;
        }
    }
}
