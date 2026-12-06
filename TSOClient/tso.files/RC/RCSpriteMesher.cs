using FSO.Common.MeshSimplify;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FSO.Files.RC
{
    /// <summary>
    /// One sprite of a DGRP, ready to be turned into geometry. Everything here is plain data, so the
    /// mesher runs on any thread and without a graphics device (see the offline harness in
    /// Other/tools/RCMeshBench).
    /// </summary>
    public struct RCSpriteInput
    {
        public int Width, Height;
        /// <summary>Depth per pixel, 0 = near, 255 = empty.</summary>
        public byte[] Depth;
        /// <summary>
        /// Optional fractional depth (same scale, 255 = empty), from <see cref="RCDepthRefine"/>. Used for
        /// vertex depth at full detail in place of the 8-bit steps.
        /// </summary>
        public float[] DepthF;
        /// <summary>The sprite's colour (optional): depth refinement follows its edges.</summary>
        public Color[] Colour;
        /// <summary>Sprite pixel space (x right, y down, z = depth units) to mesh space.</summary>
        public Matrix SprMat;
        /// <summary>Top left of the sprite in the sprite pixel space of SprMat.</summary>
        public Vector2 Pos;
        public bool Flip;
        public DGRPRCParams Config;
        /// <summary>DGRP index within the object (ChunkID - BaseGraphicID), for the fence/counter fixes.</summary>
        public int GraphicIndex;
        public uint Rotation;
        public float DepthFactor;
        public bool IsBack;
        /// <summary>All four rotations are reconstructed (so every surface faces one of them).</summary>
        public bool AllRotations;
    }

    public class RCLevelMesh
    {
        public List<DGRP3DVert> Verts;
        public List<int> Indices;
        public int TriangleCount => Indices.Count / 3;
    }

    /// <summary>
    /// Turns a sprite's depth buffer into a mesh, at several levels of detail.
    ///
    /// Level L samples the depth buffer on a grid of LevelSteps[L] pixels: a cell is covered when any of
    /// its pixels is, and takes the mean depth of those pixels. So coarse levels keep the sprite's full
    /// coverage, bridge the one pixel cracks between leaves at different depths, and merge the specks
    /// of foliage that a pixel grid leaves as thousands of tiny islands.
    ///
    /// Texture coordinates always come from projecting each final vertex back into the sprite along its
    /// view direction, so wherever a vertex ends up, the texel under it is the one the sprite shows
    /// there. The silhouette therefore comes from the texture's alpha (the object shader discards
    /// transparent texels), and the geometry only has to cover it: extruding the outline outwards costs
    /// nothing visible, and lets the simplifier move the outline by up to the extrusion distance without
    /// ever cutting into the object. Every level shares that alpha silhouette, which is why switching
    /// between them doesn't pop.
    /// </summary>
    public static class RCSpriteMesher
    {
        /// <summary>Grid step in sprite pixels for each level of detail.</summary>
        public static readonly int[] LevelSteps = { 1, 2, 4 };

        /// <summary>Discontinuity threshold between neighbouring samples (mesh units).</summary>
        public const float MaxAllowed = 0.065f;

        /// <summary>
        /// Sprite pixel size in mesh units (the far zoom sprites the reconstruction uses).
        /// </summary>
        public const float PixelSize = (1f / 128f) * 1.43f;

        /// <summary>
        /// Simplification tolerance for foliage, in sprite pixels at level 0 (scaled by the level's step).
        /// </summary>
        public static float FoliageTolerancePx = 1.5f;

        /// <summary>How far (sprite pixels, scaled by the level's step) foliage outlines are pushed out.</summary>
        public static float FoliageExtrudePx = 1.5f;

        public static float BorderWeight = 1f;

        /// <summary>
        /// Approximate geometric error of each level, in mesh units, for screen space selection.
        /// Levels that reuse the previous one's geometry keep its error.
        /// </summary>
        public static float LevelError(int level)
        {
            return LevelSteps[Math.Min(level, LevelSteps.Length - 1)] * PixelSize;
        }

        /// <summary>
        /// Solid objects: triangles this sprite sees more edge-on than this (|cos| between the triangle's
        /// normal and the view direction) are dropped. See DropGrazing.
        /// </summary>
        public static float SolidGrazingDot = 0.25f;

        /// <summary>
        /// A depth map can't tell a wall seen edge-on from the jump between a near and a far surface, so
        /// each sprite's mesh bridges such jumps with near-vertical "curtains" whose texture is a single
        /// smeared column of texels - the streaks inside open objects like showers, seen from above.
        /// Every surface of an object reconstructed from all four rotations faces one of them within
        /// 45 degrees of yaw (|cos| at least 0.6 at the 30 degree camera pitch), so a triangle that this
        /// rotation sees at a grazing angle is drawn better by another rotation's mesh, and goes.
        /// </summary>
        private static void DropGrazing(List<Vector3> verts, List<int> indices, Vector3 viewDir, float minDot)
        {
            int dst = 0;
            for (int t = 0; t < indices.Count; t += 3)
            {
                var a = verts[indices[t]];
                var n = Vector3.Cross(verts[indices[t + 1]] - a, verts[indices[t + 2]] - a);
                var len = n.Length();
                if (len > 1e-12f && Math.Abs(Vector3.Dot(n, viewDir)) < minDot * len) continue;
                indices[dst++] = indices[t];
                indices[dst++] = indices[t + 1];
                indices[dst++] = indices[t + 2];
            }
            indices.RemoveRange(dst, indices.Count - dst);
        }

        /// <summary>
        /// Comparison switch (RCMeshBench): build solid objects' coarser levels on a coarse grid, as
        /// foliage does, instead of decimating level 0.
        /// </summary>
        public static bool SolidLevelsFromGrid = false;

        /// <summary>Solid objects: tolerance of each coarser level, in sprite pixels times the level's step.</summary>
        public static float SolidTolerancePx = 0.75f;

        public static RCLevelMesh[] Build(in RCSpriteInput input, List<Vector3> boundPts, int levels)
        {
            var result = new RCLevelMesh[levels];
            bool foliage = input.Config.Flags.HasFlag(DGRPRCFlags.IncreaseDensity);
            if (foliage) return BuildLevels(input, boundPts, levels, result, true);

            var copy = input;
            if (StippleJump > 0) copy.Depth = Destipple(input.Depth, input.Width, input.Height);
            // 8 bit depth is a staircase: smooth it within each surface (edges kept) before meshing
            if (RefineDepth && copy.DepthF == null) copy = RCDepthRefine.Refine(copy, copy.Colour, 1);
            return BuildLevels(copy, boundPts, levels, result, false);
        }

        /// <summary>Solid objects: edge-aware smoothing of the depth before meshing (RCDepthRefine).</summary>
        public static bool RefineDepth = true;

        /// <summary>Depth steps a pixel must be behind both neighbours to count as a stipple gap.</summary>
        public static int StippleJump = 12;

        /// <summary>
        /// Some sprites draw translucent parts (shower doors, glass) as a stipple: every other pixel
        /// column or row carries the depth of whatever is behind. Meshed as is, that is a comb of
        /// edge-on triangles. A pixel well behind two opposite neighbours that agree with each other
        /// takes their depth, horizontally then vertically. Pixels are only ever pulled forward, so a
        /// thin part in front of the object (a nearer pixel) is left alone.
        /// </summary>
        public static byte[] Destipple(byte[] depth, int w, int h)
        {
            var result = (byte[])depth.Clone();
            for (int pass = 0; pass < 2; pass++)
            {
                var src = (byte[])result.Clone();
                int dx = pass == 0 ? 1 : 0, dy = pass == 0 ? 0 : 1;
                for (int y = dy; y < h - dy; y++)
                {
                    for (int x = dx; x < w - dx; x++)
                    {
                        int i = y * w + x;
                        int c = src[i];
                        if (c == 255) continue;
                        int a = src[i - dx - dy * w], b = src[i + dx + dy * w];
                        if (a == 255 || b == 255 || Math.Abs(a - b) > StippleJump / 2) continue;
                        if (c - Math.Max(a, b) > StippleJump) result[i] = (byte)((a + b) / 2);
                    }
                }
            }
            return result;
        }

        private static RCLevelMesh[] BuildLevels(in RCSpriteInput input, List<Vector3> boundPts, int levels, RCLevelMesh[] result, bool foliage)
        {
            List<Vector3> verts = null;
            List<int> indices = null;
            for (int l = 0; l < levels; l++)
            {
                if (foliage || l == 0 || SolidLevelsFromGrid)
                {
                    BuildPositions(input, LevelSteps[l], (l == 0) ? boundPts : null, out verts, out indices);
                }
                else
                {
                    // Solid objects: coarser levels only ever remove detail from level 0. A coarse grid
                    // would cover window openings, frames and other hollow parts with surfaces textured
                    // by whatever is behind them; decimation keeps their edges (mesh borders) in place.
                    Decimate(input, LevelSteps[l], ref verts, ref indices);
                }
                result[l] = Finish(input, verts, indices);
            }
            return result;
        }

        private static void Decimate(in RCSpriteInput input, int step, ref List<Vector3> verts, ref List<int> indices)
        {
            if (!input.Config.Simplify || indices.Count < 6) return;
            var pxLen = (Vector3.Transform(new Vector3(1, 0, 0), input.SprMat) - Vector3.Transform(Vector3.Zero, input.SprMat)).Length();
            var (wVerts, wIndices) = Weld(verts, indices);
            var vertices = new MSVertex[wVerts.Count];
            for (int i = 0; i < wVerts.Count; i++) vertices[i] = new MSVertex() { p = wVerts[i] };
            var triangles = new MSTriangle[wIndices.Count / 3];
            for (int t = 0; t < triangles.Length; t++)
                triangles[t] = new MSTriangle() { v = new MSTriangleIndices(wIndices[t * 3], wIndices[t * 3 + 1], wIndices[t * 3 + 2]) };

            var simple = new Simplify(triangles, vertices);
            simple.BorderWeight = BorderWeight * 2;
            var tol = SolidTolerancePx * step * pxLen;
            simple.simplify_mesh(0, agressiveness: 3.5, iterations: 150, maxError: tol * tol * 6);

            // not worth a switch: keep the finer geometry
            if (simple.triangles.Length * 4 > triangles.Length * 3) return;

            verts = new List<Vector3>(simple.vertices.Length);
            foreach (var v in simple.vertices) verts.Add(v.p);
            indices = new List<int>(simple.triangles.Length * 3);
            foreach (var t in simple.triangles)
            {
                indices.Add(t.v.i0);
                indices.Add(t.v.i1);
                indices.Add(t.v.i2);
            }
        }

        public static bool WeldBeforeDecimate = true;

        /// <summary>
        /// One vertex per position, without zero-area or repeated triangles. The tile edge fixes clamp
        /// outline vertices onto the same edge points; left separate, the simplifier sees every such
        /// stack as a seam and won't collapse across it.
        /// </summary>
        private static (List<Vector3>, List<int>) Weld(List<Vector3> verts, List<int> indices)
        {
            if (!WeldBeforeDecimate) return (verts, indices);
            var map = new int[verts.Count];
            var at = new Dictionary<Vector3, int>();
            var outVerts = new List<Vector3>();
            for (int i = 0; i < verts.Count; i++)
            {
                if (!at.TryGetValue(verts[i], out var k))
                {
                    k = outVerts.Count;
                    at[verts[i]] = k;
                    outVerts.Add(verts[i]);
                }
                map[i] = k;
            }
            var seen = new HashSet<(int, int, int)>();
            var outIndices = new List<int>(indices.Count);
            for (int t = 0; t + 2 < indices.Count; t += 3)
            {
                int a = map[indices[t]], b = map[indices[t + 1]], c = map[indices[t + 2]];
                if (a == b || b == c || a == c) continue;
                var cross = Vector3.Cross(outVerts[b] - outVerts[a], outVerts[c] - outVerts[a]);
                if (cross.LengthSquared() < 1e-14f) continue;
                // the same triangle either way round
                int lo = Math.Min(a, Math.Min(b, c)), hi = Math.Max(a, Math.Max(b, c)), mid = a + b + c - lo - hi;
                if (!seen.Add((lo, mid, hi))) continue;
                outIndices.Add(a); outIndices.Add(b); outIndices.Add(c);
            }
            return (outVerts, outIndices);
        }

        private static void BuildPositions(in RCSpriteInput input, int step, List<Vector3> boundPts, out List<Vector3> outVerts, out List<int> outIndices)
        {
            var config = input.Config;
            var w = input.Width;
            var h = input.Height;
            var depthB = input.Depth;
            var sprMat = input.SprMat;
            var inv = Matrix.Invert(sprMat);
            var pos = input.Pos;

            var tl = Vector3.Transform(new Vector3(pos, 0), sprMat);
            var tr = Vector3.Transform(new Vector3(pos + new Vector2(w, 0), 0), sprMat);
            var bl = Vector3.Transform(new Vector3(pos + new Vector2(0, h), 0), sprMat);
            var tlFront = Vector3.Transform(new Vector3(pos, 110.851251f), sprMat);

            var xInc = (tr - tl) / w;
            var yInc = (bl - tl) / h;
            var dFactor = (tlFront - tl) / input.DepthFactor;

            if (input.Flip)
            {
                tl = tr;
                xInc *= -1;
            }

            var pxLen = xInc.Length();
            var dLen = dFactor.Length() / 255f; // mesh units per depth step
            bool foliage = config.Flags.HasFlag(DGRPRCFlags.IncreaseDensity);

            if (boundPts != null) AddBoundPoints(input, tl, xInc, yInc, dFactor, boundPts);

            List<Vector3> verts;
            List<int> indices;
            if (foliage)
            {
                BuildCells(input, step, tl, xInc, yInc, dFactor, dLen, out verts, out indices);
                // simplification may move the outline in by up to its tolerance: start that far out
                Extrude(indices, verts, pxLen * FoliageExtrudePx * step);
            }
            else
            {
                BuildGrid(input, step, tl, xInc, yInc, dFactor, out verts, out indices, out var dict, out int gw);
                bool fixes = ApplyEdgeFixes(input, verts, dict, gw, step);
                if (!fixes && input.AllRotations && SolidGrazingDot > 0)
                    DropGrazing(verts, indices, Vector3.Normalize(dFactor), SolidGrazingDot);
                if (!fixes && step > 1)
                {
                    // the coarse grid's outline sits up to half a cell inside the fine one's: give it back
                    Extrude(indices, verts, pxLen * (step - 1) * 0.5f);
                }
            }

            outVerts = verts;
            outIndices = indices;

            if (config.Simplify)
            {
                var vertices = new MSVertex[verts.Count];
                for (int i = 0; i < verts.Count; i++) vertices[i] = new MSVertex() { p = verts[i] };
                var triangles = new MSTriangle[indices.Count / 3];
                for (int t = 0, ind = 0; t < indices.Count; t += 3)
                {
                    triangles[ind++] = new MSTriangle() { v = new MSTriangleIndices(indices[t], indices[t + 1], indices[t + 2]) };
                }

                var simple = new Simplify(triangles, vertices);
                if (foliage)
                {
                    // Error bound rather than a fixed ratio: noisy 8 bit depth flattens out, while the
                    // outline (extruded, so it has room) and real depth structure stay put.
                    var tol = FoliageTolerancePx * step * pxLen;
                    simple.BorderWeight = BorderWeight;
                    simple.simplify_mesh(0, agressiveness: 3.5, iterations: 150, maxError: tol * tol * 6);
                }
                else
                {
                    // the long standing setting for everything else (same look as before at level 0)
                    simple.simplify_mesh(triangles.Length / 100, agressiveness: 3.5, iterations: 125);
                }

                outVerts = new List<Vector3>(simple.vertices.Length);
                foreach (var v in simple.vertices) outVerts.Add(v.p);
                outIndices = new List<int>(simple.triangles.Length * 3);
                foreach (var t in simple.triangles)
                {
                    outIndices.Add(t.v.i0);
                    outIndices.Add(t.v.i1);
                    outIndices.Add(t.v.i2);
                }
            }

        }

        /// <summary>Texture coordinates (projected back into the sprite), normals and adjustments.</summary>
        private static RCLevelMesh Finish(in RCSpriteInput input, List<Vector3> outVerts, List<int> outIndicesIn)
        {
            var config = input.Config;
            var w = input.Width;
            var h = input.Height;
            var inv = Matrix.Invert(input.SprMat);
            var pos = input.Pos;
            var outIndices = new List<int>(outIndicesIn);

            // texture coordinates: project back into the sprite
            var result = new List<DGRP3DVert>(outVerts.Count);
            foreach (var p in outVerts)
            {
                var iv = Vector3.Transform(p, inv);
                var u = (iv.X - pos.X) / w;
                if (input.Flip) u = 1 - u;
                result.Add(new DGRP3DVert(p, Vector3.Zero, new Vector2(u, (iv.Y - pos.Y) / h)));
            }
            DGRP3DVert.GenerateNormals(!input.Flip, result, outIndices);
            if (DepthNormals && !config.Flags.HasFlag(DGRPRCFlags.IncreaseDensity))
                SmoothNormals(input, result, outIndices);

            if (config.Flags.HasFlag(DGRPRCFlags.BackfaceAdjust) && input.IsBack)
            {
                for (int j = 0; j < result.Count; j++)
                {
                    var vert = result[j];
                    vert.Position.Z += 0.01f;
                    result[j] = vert;
                }
            }

            return new RCLevelMesh() { Verts = result, Indices = outIndices };
        }

        /// <summary>Solid objects: normals from the sprite's depth rather than from the decimated triangles.</summary>
        public static bool DepthNormals = true;
        /// <summary>Radius (sprite pixels) of the plane fitted to the depth around a sample.</summary>
        public static int NormalRadius = 3;
        /// <summary>Depth steps from the sample within which a neighbour counts as the same surface.</summary>
        public static float NormalEdgeSteps = 6;
        /// <summary>Corners of one vertex whose normals differ by more than this (degrees) stay apart: a hard edge.</summary>
        public static float CreaseAngle = 40;
        /// <summary>A depth normal further than this (degrees) from its triangle's own is not trusted.</summary>
        public static float NormalTrustAngle = 60;

        /// <summary>
        /// Lighting and ambient occlusion read the vertex normals. Averaged from the decimated triangles,
        /// they are faceted on curved surfaces and blurred across hard edges (every vertex is shared).
        ///
        /// Instead each triangle corner takes the normal of a plane fitted to the sprite's depth just
        /// inside that triangle, from pixels on the same surface (no closer than a depth edge). Corners
        /// meeting at a vertex share one averaged normal when they agree within the crease angle; past it
        /// the vertex is split, so box edges stay crisp while curves shade smoothly. Where the depth says
        /// little (an edge-on or added side face) the triangle's own normal is kept.
        /// </summary>
        private static void SmoothNormals(in RCSpriteInput input, List<DGRP3DVert> verts, List<int> indices)
        {
            int w = input.Width, h = input.Height;
            if (indices.Count < 3 || w == 0 || h == 0) return;
            var sprMat = input.SprMat;
            var pos = input.Pos;
            var tl = Vector3.Transform(new Vector3(pos, 0), sprMat);
            var tr = Vector3.Transform(new Vector3(pos + new Vector2(w, 0), 0), sprMat);
            var bl = Vector3.Transform(new Vector3(pos + new Vector2(0, h), 0), sprMat);
            var tlFront = Vector3.Transform(new Vector3(pos, 110.851251f), sprMat);
            var xInc = (tr - tl) / w;
            var yInc = (bl - tl) / h;
            if (input.Flip) xInc *= -1;
            var dDir = -((tlFront - tl) / input.DepthFactor) / 255f; // position change per depth step

            var depthB = input.Depth;
            var depthF = input.DepthF;
            float D(int i) => depthF != null ? depthF[i] : depthB[i];
            var cache = new Vector3?[w * h];
            var done = new bool[w * h];
            int r = NormalRadius;
            float inv2s = 1f / (2 * MathF.Max(0.5f, r * 0.6f) * MathF.Max(0.5f, r * 0.6f));

            Vector3? PixelNormal(int px, int py)
            {
                int c = py * w + px;
                if (done[c]) return cache[c];
                done[c] = true;
                if (depthB[c] == 255) return null;
                float dc = D(c);
                double sw = 0, sx = 0, sy = 0, sd = 0, sxx = 0, syy = 0, sxy = 0, sxd = 0, syd = 0;
                for (int y = Math.Max(0, py - r); y <= Math.Min(h - 1, py + r); y++)
                {
                    for (int x = Math.Max(0, px - r); x <= Math.Min(w - 1, px + r); x++)
                    {
                        int i = y * w + x;
                        if (depthB[i] == 255) continue;
                        float d = D(i);
                        if (MathF.Abs(d - dc) > NormalEdgeSteps * (1 + MathF.Max(MathF.Abs(x - px), MathF.Abs(y - py)) * 0.5f)) continue;
                        float fx = x - px, fy = y - py;
                        double wt = Math.Exp(-(fx * fx + fy * fy) * inv2s);
                        sw += wt; sx += wt * fx; sy += wt * fy; sd += wt * d;
                        sxx += wt * fx * fx; syy += wt * fy * fy; sxy += wt * fx * fy;
                        sxd += wt * fx * d; syd += wt * fy * d;
                    }
                }
                if (sw <= 0) return null;
                // weighted least squares plane d = a + gx x + gy y (centred sums)
                double cxx = sxx - sx * sx / sw, cyy = syy - sy * sy / sw, cxy = sxy - sx * sy / sw;
                double cxd = sxd - sx * sd / sw, cyd = syd - sy * sd / sw;
                double det = cxx * cyy - cxy * cxy;
                if (det < 1e-3 * sw * sw) return null; // a line of pixels: no plane
                float gx = (float)((cxd * cyy - cyd * cxy) / det);
                float gy = (float)((cyd * cxx - cxd * cxy) / det);
                var n = Vector3.Cross(xInc + dDir * gx, yInc + dDir * gy);
                if (n.LengthSquared() < 1e-20f) return null;
                cache[c] = Vector3.Normalize(n);
                return cache[c];
            }

            bool invert = !input.Flip;
            float trust = MathF.Cos(NormalTrustAngle * MathF.PI / 180);
            int triCount = indices.Count / 3;
            var cn = new Vector3[indices.Count];
            var cw = new float[indices.Count];
            for (int t = 0; t < triCount; t++)
            {
                int i0 = indices[t * 3], i1 = indices[t * 3 + 1], i2 = indices[t * 3 + 2];
                var p0 = verts[i0].Position; var p1 = verts[i1].Position; var p2 = verts[i2].Position;
                var v1 = p1 - p0; var v2 = p2 - p1;
                var g = invert ? Vector3.Cross(v2, v1) : Vector3.Cross(v1, v2);
                float area = g.Length();
                if (area < 1e-12f) { for (int k = 0; k < 3; k++) { cn[t * 3 + k] = Vector3.Zero; cw[t * 3 + k] = 0; } continue; }
                g /= area;
                var uvC = (verts[i0].TextureCoordinate + verts[i1].TextureCoordinate + verts[i2].TextureCoordinate) / 3;
                for (int k = 0; k < 3; k++)
                {
                    var uv = verts[indices[t * 3 + k]].TextureCoordinate;
                    var s = uv + (uvC - uv) * 0.3f;
                    int px = Math.Clamp((int)MathF.Floor(s.X * w), 0, w - 1), py = Math.Clamp((int)MathF.Floor(s.Y * h), 0, h - 1);
                    var dn = PixelNormal(px, py);
                    var n = g;
                    if (dn is Vector3 d)
                    {
                        if (Vector3.Dot(d, g) < 0) d = -d;
                        if (Vector3.Dot(d, g) >= trust) n = d;
                    }
                    cn[t * 3 + k] = n;
                    cw[t * 3 + k] = area;
                }
            }

            // group the corners of each vertex by crease angle; extra groups become new vertices
            float crease = MathF.Cos(CreaseAngle * MathF.PI / 180);
            var corners = new List<int>[verts.Count];
            for (int c = 0; c < indices.Count; c++) (corners[indices[c]] ??= new List<int>(6)).Add(c);
            var groups = new List<(Vector3 sum, List<int> cs)>();
            for (int v = 0; v < corners.Length; v++)
            {
                var list = corners[v];
                if (list == null) continue;
                groups.Clear();
                foreach (var c in list)
                {
                    if (cw[c] == 0) continue;
                    int best = -1; float bestDot = crease;
                    for (int gi = 0; gi < groups.Count; gi++)
                    {
                        float dot = Vector3.Dot(Vector3.Normalize(groups[gi].sum), cn[c]);
                        if (dot >= bestDot) { bestDot = dot; best = gi; }
                    }
                    if (best < 0) groups.Add((cn[c] * cw[c], new List<int> { c }));
                    else { var gr = groups[best]; gr.cs.Add(c); groups[best] = (gr.sum + cn[c] * cw[c], gr.cs); }
                }
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    var n = Vector3.Normalize(groups[gi].sum);
                    int target = v;
                    if (gi > 0)
                    {
                        target = verts.Count;
                        verts.Add(verts[v]);
                    }
                    var vert = verts[target];
                    vert.Normal = n;
                    verts[target] = vert;
                    foreach (var c in groups[gi].cs) indices[c] = target;
                }
            }
        }

        /// <summary>
        /// Median depth (0-255, 255 = empty) of the opaque pixels in a cell, or 255 if there are none.
        /// A cell across a depth edge takes the layer most of it shows, rather than a surface between the
        /// two that exists in neither.
        /// </summary>
        private static byte CellDepth(byte[] depthB, int w, int h, int x0, int y0, int step, Span<byte> scratch)
        {
            int count = 0;
            int x1 = Math.Min(w, x0 + step), y1 = Math.Min(h, y0 + step);
            for (int y = y0; y < y1; y++)
            {
                int row = y * w;
                for (int x = x0; x < x1; x++)
                {
                    var b = depthB[row + x];
                    if (b < 255) scratch[count++] = b; // d < 0.999
                }
            }
            if (count == 0) return 255;
            if (count == 1) return scratch[0];
            var c = scratch.Slice(0, count);
            c.Sort();
            return c[count / 2];
        }

        /// <summary>The leftmost and rightmost opaque pixel of each row, for the mesh bounds.</summary>
        private static void AddBoundPoints(in RCSpriteInput input, Vector3 tl, Vector3 xInc, Vector3 yInc, Vector3 dFactor, List<Vector3> boundPts)
        {
            var w = input.Width;
            var depthB = input.Depth;
            for (int y = 0; y < input.Height; y++)
            {
                int row = y * w;
                int first = -1, last = -1;
                for (int x = 0; x < w; x++)
                {
                    if (depthB[row + x] < 255)
                    {
                        if (first < 0) first = x;
                        last = x;
                    }
                }
                if (first < 0) continue;
                boundPts.Add(tl + xInc * first + yInc * y + (1f - depthB[row + first] / 255f) * dFactor);
                boundPts.Add(tl + xInc * last + yInc * y + (1f - depthB[row + last] / 255f) * dFactor);
            }
        }

        /// <summary>
        /// The reconstruction for solid objects: a vertex per cell (per pixel at step 1), joined to its
        /// neighbours unless they are too far apart in 3D. The limit grows with the step, so a coarse
        /// grid still spans the steep sides that a fine one does.
        /// </summary>
        private static void BuildGrid(in RCSpriteInput input, int step, Vector3 tl, Vector3 xInc, Vector3 yInc, Vector3 dFactor,
            out List<Vector3> verts, out List<int> indices, out Dictionary<int, int> dict, out int gw)
        {
            var w = input.Width;
            var h = input.Height;
            gw = (w + step - 1) / step;
            int gh = (h + step - 1) / step;
            dict = new Dictionary<int, int>();
            verts = new List<Vector3>();
            Span<byte> scratch = stackalloc byte[step * step];

            for (int gy = 0; gy < gh; gy++)
            {
                for (int gx = 0; gx < gw; gx++)
                {
                    int x0 = gx * step, y0 = gy * step;
                    var db = CellDepth(input.Depth, w, h, x0, y0, step, scratch);
                    if (db == 255) continue;
                    // sample point: the cell centre (the pixel itself at step 1)
                    float sx = x0 + (Math.Min(w, x0 + step) - x0 - 1) * 0.5f;
                    float sy = y0 + (Math.Min(h, y0 + step) - y0 - 1) * 0.5f;
                    dict.Add(gy * gw + gx, verts.Count);
                    float dv = (step == 1 && input.DepthF != null) ? input.DepthF[y0 * w + x0] : db;
                    verts.Add(tl + xInc * sx + yInc * sy + (1f - dv / 255f) * dFactor);
                }
            }

            var maxAllowedSq = (MaxAllowed * step) * (MaxAllowed * step);
            indices = Triangulate(dict, verts, gw, gh, maxAllowedSq);
        }

        /// <summary>
        /// The reconstruction for foliage: every covered cell becomes a quad over exactly its pixels, at
        /// its median depth. Quads share a corner only with neighbours at a similar depth (the same
        /// depth-edge limit at every level), so leaf layers stay separate - no texture-smeared curtains
        /// hung between them - and a coarse level still covers every pixel the sprite shows.
        /// </summary>
        private static void BuildCells(in RCSpriteInput input, int step, Vector3 tl, Vector3 xInc, Vector3 yInc, Vector3 dFactor,
            float dLen, out List<Vector3> verts, out List<int> indices)
        {
            var w = input.Width;
            var h = input.Height;
            int gw = (w + step - 1) / step;
            int gh = (h + step - 1) / step;
            var cellDepth = new byte[gw * gh];
            Span<byte> scratch = stackalloc byte[step * step];
            for (int gy = 0; gy < gh; gy++)
                for (int gx = 0; gx < gw; gx++)
                    cellDepth[gy * gw + gx] = CellDepth(input.Depth, w, h, gx * step, gy * step, step, scratch);

            var pxLen = xInc.Length();
            // the long standing 3D limit between neighbouring pixels, less their in-plane diagonal
            var maxJump = MathF.Sqrt(MaxAllowed * MaxAllowed - 2 * pxLen * pxLen) / dLen; // in depth steps

            // vertex of each cell corner: corner k (0 tl, 1 tr, 2 br, 3 bl) of cell c at cellCorner[c * 4 + k]
            var cellCorner = new int[gw * gh * 4];
            verts = new List<Vector3>();
            Span<int> cells = stackalloc int[4];
            Span<int> corners = stackalloc int[4];
            Span<int> cluster = stackalloc int[4];

            for (int cy = 0; cy <= gh; cy++)
            {
                for (int cx = 0; cx <= gw; cx++)
                {
                    // the up to four cells around this corner, and which of their corners it is
                    int n = 0;
                    void add(int x, int y, int k, Span<int> cells, Span<int> corners)
                    {
                        if (x < 0 || y < 0 || x >= gw || y >= gh) return;
                        var c = y * gw + x;
                        if (cellDepth[c] == 255) return;
                        cells[n] = c;
                        corners[n++] = k;
                    }
                    add(cx - 1, cy - 1, 2, cells, corners);
                    add(cx, cy - 1, 3, cells, corners);
                    add(cx, cy, 0, cells, corners);
                    add(cx - 1, cy, 1, cells, corners);
                    if (n == 0) continue;

                    // cluster by depth: sort, then split where the next is too far from the cluster's first
                    for (int i = 1; i < n; i++)
                    {
                        for (int j = i; j > 0 && cellDepth[cells[j]] < cellDepth[cells[j - 1]]; j--)
                        {
                            (cells[j], cells[j - 1]) = (cells[j - 1], cells[j]);
                            (corners[j], corners[j - 1]) = (corners[j - 1], corners[j]);
                        }
                    }
                    var px = Math.Min(w, cx * step);
                    var py = Math.Min(h, cy * step);
                    int start = 0;
                    while (start < n)
                    {
                        int end = start + 1;
                        float sum = cellDepth[cells[start]];
                        while (end < n && cellDepth[cells[end]] - cellDepth[cells[start]] <= maxJump)
                        {
                            sum += cellDepth[cells[end]];
                            end++;
                        }
                        float d = (sum / (end - start)) / 255f;
                        int vi = verts.Count;
                        verts.Add(tl + xInc * px + yInc * py + (1f - d) * dFactor);
                        for (int i = start; i < end; i++) cellCorner[cells[i] * 4 + corners[i]] = vi;
                        start = end;
                    }
                }
            }

            indices = new List<int>();
            for (int c = 0; c < cellDepth.Length; c++)
            {
                if (cellDepth[c] == 255) continue;
                int v0 = cellCorner[c * 4], v1 = cellCorner[c * 4 + 1], v2 = cellCorner[c * 4 + 2], v3 = cellCorner[c * 4 + 3];
                // split along the diagonal with the smaller depth change
                if (Vector3.DistanceSquared(verts[v0], verts[v2]) <= Vector3.DistanceSquared(verts[v1], verts[v3]))
                {
                    indices.Add(v0); indices.Add(v1); indices.Add(v2);
                    indices.Add(v0); indices.Add(v2); indices.Add(v3);
                }
                else
                {
                    indices.Add(v0); indices.Add(v1); indices.Add(v3);
                    indices.Add(v1); indices.Add(v2); indices.Add(v3);
                }
            }
        }

        private static List<int> Triangulate(Dictionary<int, int> dict, List<Vector3> verts, int w, int h, float maxAllowedSq)
        {
            var indices = new List<int>();
            Span<int> quad = stackalloc int[4];
            bool near(int a, int b) => Vector3.DistanceSquared(verts[a], verts[b]) <= maxAllowedSq;
            for (int y = 0; y < h - 1; y++)
            {
                for (int x = 0; x < w - 1; x++)
                {
                    int total = 0;
                    quad[0] = Get(dict, x + y * w, ref total);
                    quad[1] = Get(dict, x + 1 + y * w, ref total);
                    quad[2] = Get(dict, x + 1 + (y + 1) * w, ref total);
                    quad[3] = Get(dict, x + (y + 1) * w, ref total);

                    if (total == 4)
                    {
                        if (!near(quad[0], quad[2]) || !near(quad[1], quad[3])) continue;

                        indices.Add(quad[0]);
                        indices.Add(quad[1]);
                        indices.Add(quad[2]);

                        indices.Add(quad[0]);
                        indices.Add(quad[2]);
                        indices.Add(quad[3]);
                    }
                    else if (total == 3)
                    {
                        //clockwise anyways. we can only make one
                        int last = -1;
                        int first = -1;
                        bool exit = false;
                        foreach (var v in quad)
                        {
                            if (v >= 0)
                            {
                                if (last >= 0 && !near(last, v))
                                {
                                    exit = true;
                                    break;
                                }
                                last = v;
                                if (first < 0) first = last;
                            }
                        }

                        if (!exit && !near(last, first)) exit = true;
                        if (exit) continue;

                        foreach (var v in quad)
                        {
                            if (v >= 0) indices.Add(v);
                        }
                    }
                }
            }
            return indices;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Get(Dictionary<int, int> dict, int pt, ref int count)
        {
            if (dict.TryGetValue(pt, out int result))
            {
                count++;
                return result;
            }
            return -1;
        }

        /// <summary>
        /// The per-IFF fixes that stretch counters, fences and tiles to the tile edge. True if any applied.
        /// </summary>
        private static bool ApplyEdgeFixes(in RCSpriteInput input, List<Vector3> verts, Dictionary<int, int> dict, int w, int step)
        {
            var flags = input.Config.Flags;
            var index = input.GraphicIndex;
            var rotation = input.Rotation;

            if (flags.HasFlag(DGRPRCFlags.CounterFixBasic) || (flags.HasFlag(DGRPRCFlags.CounterFix) && index == 0))
            {
                ExtrapolateEdges(verts, dict, rotation, w, step, true, false, true, false, false);
                return true;
            }
            else if (flags.HasFlag(DGRPRCFlags.CounterFix) && index == 1)
            {
                ExtrapolateEdges(verts, dict, rotation, w, step, true, false, false, true, false);
                return true;
            }
            else if (flags.HasFlag(DGRPRCFlags.TileFix) || flags.HasFlag(DGRPRCFlags.ObjectFenceFix))
            {
                ExtrapolateEdges(verts, dict, rotation, w, step, true, true, true, true, flags.HasFlag(DGRPRCFlags.ObjectFenceFix));
                return true;
            }
            else if (flags.HasFlag(DGRPRCFlags.ObjectFence6Graphic))
            {
                bool xp = false, yp = false, xn = false, yn = false;
                switch (index)
                {
                    case 1: xn = true; break;
                    case 2: xn = true; xp = true; break;
                    case 3: xp = true; yp = true; break;
                    case 4: xp = true; xn = true; yp = true; break;
                    case 5: xp = true; xn = true; yp = true; yn = true; break;
                }
                ExtrapolateEdges(verts, dict, rotation, w, step, xp, yp, xn, yn, true);
                return true;
            }
            return false;
        }

        private static void ExtrapolateEdges(List<Vector3> verts, Dictionary<int, int> dict, uint rotation, int w, int step,
            bool xp, bool yp, bool xn, bool yn, bool noEdge)
        {
            //axis extrapolation: vertices beyond the clipping range (-0.4 to 0.4) take the depth of the
            //closest border vertex in image space, and are clipped to the tile edge.
            var clip = 0.4;
            var bWidth = 0.02 * step;
            var pxScale = step / 71.55f;

            for (int axis = 0; axis < 2; axis++)
            {
                bool pos = (axis == 0) ? xp : yp;
                bool neg = (axis == 0) ? xn : yn;
                if (!pos && !neg) continue;

                var border1 = new List<(Vector2, Vector3)>();
                var invalid1 = new List<KeyValuePair<int, int>>();
                var border2 = new List<(Vector2, Vector3)>();
                var invalid2 = new List<KeyValuePair<int, int>>();

                foreach (var vert in dict)
                {
                    var vpos = verts[vert.Value];
                    var c = (axis == 0) ? vpos.X : vpos.Z;
                    var dist = Math.Abs(c);
                    if (dist > clip)
                    {
                        if (c > 0) invalid1.Add(vert);
                        else invalid2.Add(vert);
                    }
                    else if (dist > (clip - bWidth))
                    {
                        var item = (new Vector2(vert.Key % w, vert.Key / w), vpos);
                        if (c > 0) border1.Add(item);
                        else border2.Add(item);
                    }
                }

                var edge = 0.499f + 0.001f * ((axis == 0) ? (rotation % 2) : (rotation / 2));

                void fix(List<(Vector2, Vector3)> border, List<KeyValuePair<int, int>> invalid, float sign)
                {
                    foreach (var vert in invalid)
                    {
                        var pos2d = new Vector2(vert.Key % w, vert.Key / w);
                        var vpos = verts[vert.Value];
                        (Vector2, Vector3) closest = default;
                        float best = float.MaxValue;
                        foreach (var b in border)
                        {
                            var d = Vector2.DistanceSquared(b.Item1, pos2d);
                            if (d < best) { best = d; closest = b; }
                        }

                        var off = MathF.Sqrt(best) * pxScale * sign;
                        if (axis == 0)
                        {
                            vpos.X = closest.Item2.X + off;
                            if (noEdge || Math.Abs(vpos.X) <= 0.5f)
                            {
                                vpos.Y = closest.Item2.Y;
                                vpos.Z = closest.Item2.Z;
                            }
                            if (Math.Abs(vpos.X) > 0.5f) vpos.X = edge * sign;
                        }
                        else
                        {
                            vpos.Z = closest.Item2.Z + off;
                            if (noEdge || Math.Abs(vpos.Z) <= 0.5f)
                            {
                                vpos.Y = closest.Item2.Y;
                                vpos.X = closest.Item2.X;
                            }
                            if (Math.Abs(vpos.Z) > 0.5f) vpos.Z = edge * sign;
                        }
                        verts[vert.Value] = vpos;
                    }
                }

                if (border1.Count > 0 && pos) fix(border1, invalid1, 1);
                if (border2.Count > 0 && neg) fix(border2, invalid2, -1);
            }
        }

        private static ulong EdgeID(int i1, int i2)
        {
            return (((ulong)Math.Min((uint)i1, (uint)i2)) << 32) | ((ulong)Math.Max((uint)i1, (uint)i2));
        }

        /// <summary>
        /// Pushes each outline vertex outwards (away from its interior neighbours) by dist.
        /// </summary>
        public static void Extrude(List<int> indices, List<Vector3> vertices, float dist)
        {
            if (dist <= 0) return;
            var edgeCount = new Dictionary<ulong, int>();
            var inds = CollectionsMarshal.AsSpan(indices);

            void addEdge(int i1, int i2)
            {
                ulong id = EdgeID(i1, i2);
                edgeCount.TryGetValue(id, out int count);
                edgeCount[id] = count + 1;
            }

            for (int i = 0; i < inds.Length; i += 3)
            {
                addEdge(inds[i], inds[i + 1]);
                addEdge(inds[i + 1], inds[i + 2]);
                addEdge(inds[i + 2], inds[i]);
            }

            var borderVertices = new Dictionary<int, (int, Vector3)>();
            foreach (var pair in edgeCount)
            {
                if (pair.Value == 1)
                {
                    var id = pair.Key;
                    borderVertices[(int)id] = default;
                    borderVertices[(int)(id >> 32)] = default;
                }
            }

            var verts = CollectionsMarshal.AsSpan(vertices);
            static void offsetBorder(ref (int, Vector3) accumulator, int iFrom, int iTo, Span<Vector3> verts)
            {
                var dir = verts[iTo] - verts[iFrom];
                dir.Normalize();
                if (!float.IsNaN(dir.X))
                {
                    accumulator.Item1++;
                    accumulator.Item2 += dir;
                }
            }

            for (int i = 0; i < inds.Length; i += 3)
            {
                int i0 = inds[i], i1 = inds[i + 1], i2 = inds[i + 2];

                bool border0 = borderVertices.TryGetValue(i0, out var accumulator0);
                bool border1 = borderVertices.TryGetValue(i1, out var accumulator1);
                bool border2 = borderVertices.TryGetValue(i2, out var accumulator2);

                if (border0)
                {
                    if (!border1) offsetBorder(ref accumulator0, i1, i0, verts);
                    if (!border2) offsetBorder(ref accumulator0, i2, i0, verts);
                    borderVertices[i0] = accumulator0;
                }
                if (border1)
                {
                    if (!border0) offsetBorder(ref accumulator1, i0, i1, verts);
                    if (!border2) offsetBorder(ref accumulator1, i2, i1, verts);
                    borderVertices[i1] = accumulator1;
                }
                if (border2)
                {
                    if (!border1) offsetBorder(ref accumulator2, i1, i2, verts);
                    if (!border0) offsetBorder(ref accumulator2, i0, i2, verts);
                    borderVertices[i2] = accumulator2;
                }
            }

            foreach (var pair in borderVertices)
            {
                var accumulator = pair.Value;
                if (accumulator.Item1 > 0)
                {
                    var dir = accumulator.Item2;
                    dir.Normalize();
                    if (!float.IsNaN(dir.X)) verts[pair.Key] += dir * dist;
                }
            }
        }
    }
}
