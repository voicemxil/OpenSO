using FSO.Common.Utils;
using FSO.Files.Formats.IFF;
using FSO.Files.Formats.IFF.Chunks;
using FSO.Files.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace FSO.Files.RC
{
    public struct DGRP3DTextureSource
    {
        public Texture2D Literal;
        public IDGRP3DTextureHolder Holder;
        public DGRPSprite Sprite;

        public DGRP3DTextureSource(Texture2D literal)
        {
            Literal = literal;
            Holder = null;
            Sprite = null;
        }

        public DGRP3DTextureSource(IDGRP3DTextureHolder holder)
        {
            Literal = null;
            Holder = holder;
            Sprite = null;
        }

        public DGRP3DTextureSource(DGRPSprite sprite)
        {
            Literal = null;
            Holder = null;
            Sprite = sprite;
        }

        public static DGRP3DTextureSource? WithDecoded(IDGRP3DTextureHolder holder, GraphicsDevice gd)
        {
            if (holder == null)
            {
                return null;
            }

            holder.Decode(gd);

            return new DGRP3DTextureSource(holder);
        }
    }

    public class DGRP3DGeometry
    {

        public bool Rendered = false;
        public Texture2D Pixel;
        private DGRP3DTextureSource PixelSource;
        public ushort PixelSPR;
        public ushort PixelDir;

        public ushort CustomTexture;
        public static Func<string, ushort, DGRP3DTextureSource?> ReplTextureProvider;

        public List<DGRP3DVert> SVerts; //simplified vertices
        public List<int> SIndices; //simplified indices

        /// <summary>
        /// Coarser levels of detail (LodVerts[0] is level 1). Freed with SVerts once uploaded.
        /// </summary>
        public List<List<DGRP3DVert>> LodVerts;
        public List<List<int>> LodIndices;

        public VertexBuffer Verts;
        public IndexBuffer Indices;
        /// <summary>Triangles in level 0.</summary>
        public int PrimCount;

        // Every level lives in the same buffers: level L is LodPrims[L] triangles from index LodStart[L].
        private int[] LodStart;
        private int[] LodPrims;
        public int LodCount => LodPrims?.Length ?? 1;

        // a level that reuses the previous level's lists (see GenerateLods)
        private bool IsRepeat(int level)
        {
            var prev = (level == 1) ? SIndices : LodIndices[level - 2];
            return ReferenceEquals(LodIndices[level - 1], prev);
        }

        /// <summary>Index range of a level of detail, clamped to the levels this geometry has.</summary>
        public void GetLod(int level, out int startIndex, out int primCount)
        {
            if (LodPrims == null || level <= 0)
            {
                startIndex = 0;
                primCount = PrimCount;
                return;
            }
            level = Math.Min(level, LodPrims.Length - 1);
            startIndex = LodStart[level];
            primCount = LodPrims[level];
        }

        // Lightweight positions-only copy of the simplified mesh, kept resident after the render buffers
        // are uploaded (unlike SVerts/SIndices, which are freed via DecrementDataRef) so mouse picking can
        // do real ray-triangle tests against the object's actual silhouette instead of just its AABB.
        public Vector3[] ColVerts;
        public int[] ColIndices;

        public int RefCount = 1;

        public void SComplete(GraphicsDevice gd)
        {
            Rendered = true;
            Verts?.Dispose();
            Indices?.Dispose();

            PrimCount = SIndices.Count / 3;
            LodStart = null;
            LodPrims = null;
            if (PrimCount > 0)
            {
                var levels = 1 + (LodVerts?.Count ?? 0);
                int vertTotal = SVerts.Count, indTotal = SIndices.Count;
                for (int l = 1; l < levels; l++)
                {
                    if (IsRepeat(l)) continue;
                    vertTotal += LodVerts[l - 1].Count;
                    indTotal += LodIndices[l - 1].Count;
                }

                var allVerts = new DGRP3DVert[vertTotal];
                var allInds = new int[indTotal];
                SVerts.CopyTo(allVerts, 0);
                SIndices.CopyTo(allInds, 0);
                if (levels > 1)
                {
                    LodStart = new int[levels];
                    LodPrims = new int[levels];
                    LodPrims[0] = PrimCount;
                    int vBase = SVerts.Count, iBase = SIndices.Count;
                    for (int l = 1; l < levels; l++)
                    {
                        if (IsRepeat(l))
                        {
                            LodStart[l] = LodStart[l - 1];
                            LodPrims[l] = LodPrims[l - 1];
                            continue;
                        }
                        var lv = LodVerts[l - 1];
                        var li = LodIndices[l - 1];
                        lv.CopyTo(allVerts, vBase);
                        for (int i = 0; i < li.Count; i++) allInds[iBase + i] = li[i] + vBase;
                        LodStart[l] = iBase;
                        LodPrims[l] = li.Count / 3;
                        if (LodPrims[l] == 0)
                        {
                            // too thin for this level's grid: keep drawing the finer one rather than nothing
                            LodStart[l] = LodStart[l - 1];
                            LodPrims[l] = LodPrims[l - 1];
                        }
                        vBase += lv.Count;
                        iBase += li.Count;
                    }
                }

                Verts = new VertexBuffer(gd, typeof(DGRP3DVert), vertTotal, BufferUsage.None);
                Verts.SetData(allVerts);
                Indices = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, indTotal, BufferUsage.None);
                Indices.SetData(allInds);

                ColVerts = new Vector3[SVerts.Count];
                for (int i = 0; i < SVerts.Count; i++) ColVerts[i] = SVerts[i].Position;
                ColIndices = SIndices.ToArray();
            }

            if (!IffFile.RETAIN_CHUNK_DATA)
            {
                DecrementDataRef();
            }
        }

        /// <summary>
        /// Ray-triangle intersection against the retained collision mesh, in the same local space the
        /// mesh vertices are authored in. A ray passing within <paramref name="tolerance"/> (local units)
        /// of a triangle also counts as a hit, giving small mesh islands (roaches, individual firefly
        /// lights) a click buffer around their silhouette. Returns the closest hit distance along the
        /// ray, or null if the ray misses every triangle (or no collision data is available).
        /// </summary>
        public float? IntersectsRay(Ray ray, float tolerance)
        {
            if (ColVerts == null || ColIndices == null) return null;
            float? best = null;
            for (int i = 0; i < ColIndices.Length - 2; i += 3)
            {
                var v0 = ColVerts[ColIndices[i]];
                var v1 = ColVerts[ColIndices[i + 1]];
                var v2 = ColVerts[ColIndices[i + 2]];
                var t = RayIntersectsTriangle(ray, v0, v1, v2);
                if (t == null && tolerance > 0) t = RayNearTriangle(ray, v0, v1, v2, tolerance);
                if (t != null && (best == null || t < best)) best = t;
            }
            return best;
        }

        // Near-miss test: closest approach between the ray and the triangle's boundary edges (when a ray
        // doesn't pierce a triangle, its closest point on the triangle lies on the boundary). Returns the
        // ray parameter at closest approach if within tolerance, else null.
        private static float? RayNearTriangle(Ray ray, Vector3 v0, Vector3 v1, Vector3 v2, float tolerance)
        {
            float? best = null;
            var bestDist = tolerance;
            for (int e = 0; e < 3; e++)
            {
                Vector3 a = (e == 0) ? v0 : (e == 1) ? v1 : v2;
                Vector3 b = (e == 0) ? v1 : (e == 1) ? v2 : v0;
                var dist = RaySegmentDistance(ray, a, b, out var rayT);
                if (rayT > 0 && dist <= bestDist)
                {
                    bestDist = dist;
                    best = rayT;
                }
            }
            return best;
        }

        // Closest distance between a ray (t >= 0, direction not necessarily normalized) and segment ab;
        // rayT is the ray parameter at the closest approach.
        private static float RaySegmentDistance(Ray ray, Vector3 a, Vector3 b, out float rayT)
        {
            var d1 = ray.Direction;
            var d2 = b - a;
            var w0 = ray.Position - a;
            var a11 = Vector3.Dot(d1, d1);
            var a22 = Vector3.Dot(d2, d2);
            var a12 = Vector3.Dot(d1, d2);
            var c1 = Vector3.Dot(w0, d1);
            var c2 = Vector3.Dot(w0, d2);
            var denom = a11 * a22 - a12 * a12;

            float s = (denom > 1e-9f) ? (a11 * c2 - a12 * c1) / denom : 0f;
            s = MathHelper.Clamp(s, 0f, 1f);
            rayT = (a11 > 1e-9f) ? Math.Max(0f, (s * a12 - c1) / a11) : 0f;

            return (w0 + d1 * rayT - d2 * s).Length();
        }

        // Moller-Trumbore ray-triangle intersection. Not backface culled, since reconstructed sprite
        // geometry can be one-sided in either winding depending on the source sprite.
        private static float? RayIntersectsTriangle(Ray ray, Vector3 v0, Vector3 v1, Vector3 v2)
        {
            const float EPSILON = 1e-6f;
            var edge1 = v1 - v0;
            var edge2 = v2 - v0;
            var h = Vector3.Cross(ray.Direction, edge2);
            var a = Vector3.Dot(edge1, h);
            if (a > -EPSILON && a < EPSILON) return null;

            var f = 1f / a;
            var s = ray.Position - v0;
            var u = f * Vector3.Dot(s, h);
            if (u < 0f || u > 1f) return null;

            var q = Vector3.Cross(s, edge1);
            var v = f * Vector3.Dot(ray.Direction, q);
            if (v < 0f || u + v > 1f) return null;

            var t = f * Vector3.Dot(edge2, q);
            return (t > EPSILON) ? t : (float?)null;
        }

        public DGRP3DGeometry() { }
        /// <summary>
        /// Initializes DGRP3DGeometry from an FSOM. CompleteFSOMLoad should be called from the GPU thread to make it renderable.
        /// </summary>
        /// <param name="io"></param>
        /// <param name="source"></param>
        /// <param name="Version"></param>
        public DGRP3DGeometry(IoBuffer io, DGRP source, GraphicsDevice gd, int Version)
        {
            PixelSPR = io.ReadUInt16();
            PixelDir = io.ReadUInt16();
            if (PixelDir == 65535)
            {
                CustomTexture = 1;
                if (source == null)
                {
                    //temporary system for models without DGRP
                    PixelSource = ReplTextureProvider("FSO", PixelSPR) ?? default;
                }
                else
                {
                    var name = source.ChunkParent.Filename.Replace('.', '_').Replace("spf", "iff").ToLowerInvariant();
                    var pxSource = ReplTextureProvider(name, PixelSPR) ?? DGRP3DTextureSource.WithDecoded(source.ChunkParent.Get<MTEX>(PixelSPR), gd);
                    PixelSource = pxSource ?? default;
                }
            }
            else
            {
                PixelSource = new DGRP3DTextureSource(source.GetImage(1, 3, PixelDir).Sprites[PixelSPR]);
            }

            var vertCount = io.ReadInt32();
            SVerts = new List<DGRP3DVert>();

            if (Version > 1)
            {
                var bytes = io.ReadBytes(vertCount * Marshal.SizeOf(typeof(DGRP3DVert)));
                var readVerts = new DGRP3DVert[vertCount];
                var pinnedHandle = GCHandle.Alloc(readVerts, GCHandleType.Pinned);
                Marshal.Copy(bytes, 0, pinnedHandle.AddrOfPinnedObject(), bytes.Length);
                pinnedHandle.Free();
                SVerts = readVerts.ToList();
            }
            else
            {
                for (int i = 0; i < vertCount; i++)
                {
                    var x = io.ReadFloat();
                    var y = io.ReadFloat();
                    var z = io.ReadFloat();
                    var u = io.ReadFloat();
                    var v = io.ReadFloat();
                    var normal = new Vector3();
                    SVerts.Add(new DGRP3DVert(new Vector3(x, y, z), normal, new Vector2(u, v)));
                }
            }
            var indexCount = io.ReadInt32();
            SIndices = ToTArray<int>(io.ReadBytes(indexCount * 4)).ToList();

            if (Version > 3)
            {
                var lodCount = io.ReadInt32();
                if (lodCount > 0)
                {
                    LodVerts = new List<List<DGRP3DVert>>(lodCount);
                    LodIndices = new List<List<int>>(lodCount);
                    for (int l = 0; l < lodCount; l++)
                    {
                        var lvCount = io.ReadInt32();
                        LodVerts.Add(ReadVerts(io, lvCount));
                        var liCount = io.ReadInt32();
                        LodIndices.Add(ToTArray<int>(io.ReadBytes(liCount * 4)).ToList());
                    }
                }
            }

            // bottom up triangle ordering. useful for trees.
            /*
            var triBase = new int[SIndices.Count / 3][];
            for (int i = 0; i < triBase.Length; i++) triBase[i] = new int[] { SIndices[i * 3], SIndices[i*3 + 1], SIndices[i * 3 + 2] };

            var ordered = triBase.OrderBy(x => SVerts[x[0]].Position.Y);
            SIndices.Clear();
            foreach (var item in ordered) SIndices.AddRange(item);
            */


            if (Version < 2) GenerateNormals(false);
        }

        private static List<DGRP3DVert> ReadVerts(IoBuffer io, int vertCount)
        {
            var bytes = io.ReadBytes(vertCount * Marshal.SizeOf(typeof(DGRP3DVert)));
            var readVerts = new DGRP3DVert[vertCount];
            var pinnedHandle = GCHandle.Alloc(readVerts, GCHandleType.Pinned);
            Marshal.Copy(bytes, 0, pinnedHandle.AddrOfPinnedObject(), bytes.Length);
            pinnedHandle.Free();
            return readVerts.ToList();
        }

        private void GetPixelFromSource(GraphicsDevice gd)
        {
            if (PixelSource.Holder != null)
            {
                Pixel = PixelSource.Holder.GetTexture(gd);
            }
            else if (PixelSource.Sprite != null)
            {
                Pixel = PixelSource.Sprite.GetTexture(gd);
            }

            PixelSource = default;
        }

        public void CompleteFSOMLoad(GraphicsDevice gd)
        {
            GetPixelFromSource(gd);

            SComplete(gd);
        }

        public DGRP3DGeometry(string[] splitName, OBJ obj, List<int[]> indices, DGRP source, GraphicsDevice gd)
        {
            if (splitName[1] == "SPR")
            {
                PixelSPR = ushort.Parse(splitName[3]);
                PixelDir = ushort.Parse(splitName[2].Substring(3));
                Pixel = source.GetImage(1, 3, PixelDir).Sprites[PixelSPR].GetTexture(gd);
            }
            else if (splitName[1] != "MASK")
            {
                PixelSPR = ushort.Parse(splitName[2]);
                CustomTexture = 1;
                PixelDir = 65535;

                var name = source.ChunkParent.Filename.Replace('.', '_').Replace("spf", "iff").ToLowerInvariant();
                var pxSource = ReplTextureProvider(name, PixelSPR);
                if (pxSource == null)
                {
                    pxSource = DGRP3DTextureSource.WithDecoded(source.ChunkParent.Get<MTEX>(PixelSPR), gd);
                }

                PixelSource = pxSource ?? default;
            }

            GetPixelFromSource(gd);

            SVerts = new List<DGRP3DVert>();
            SIndices = new List<int>();
            var dict = new Dictionary<Tuple<int, int, int>, int>();
            var hasNormals = false;

            foreach (var ind in indices)
            {
                var tup = new Tuple<int, int, int>(ind[0], ind[1], (ind.Length > 2) ? ind[2] : -1);
                int targ;
                if (!dict.TryGetValue(tup, out targ))
                {
                    //add a vertex
                    targ = SVerts.Count;
                    Vector3 normal = Vector3.Zero;
                    if (tup.Item3 > -1)
                    {
                        normal = obj.Normals[tup.Item3 - 1];
                        hasNormals = true;
                    }
                    var vert = new DGRP3DVert(obj.Vertices[ind[0] - 1], normal, obj.TextureCoords[ind[1] - 1]);
                    vert.TextureCoordinate.Y = 1 - vert.TextureCoordinate.Y;
                    SVerts.Add(vert);
                    dict[tup] = targ;
                }
                SIndices.Add(targ);
            }

            if (!hasNormals) GenerateNormals(false);
            
            /*
            var triBase = new int[SIndices.Count / 3][];
            for (int i = 0; i < triBase.Length; i++) triBase[i] = new int[] { SIndices[i * 3], SIndices[i * 3 + 1], SIndices[i * 3 + 2] };

            var ordered = triBase.OrderBy(x => SVerts[x[0]].Position.Y + SVerts[x[1]].Position.Y + SVerts[x[2]].Position.Y);
            SIndices.Clear();
            foreach (var item in ordered) SIndices.AddRange(item);
            */

            SComplete(gd);
        }

        public void GenerateNormals(bool invert)
        {
            DGRP3DVert.GenerateNormals(invert, SVerts, SIndices);
        }

        public void Save(IoWriter io, List<DGRP3DVert> verts = null, List<int> indices = null)
        {
            if (verts == null) verts = SVerts;
            if (indices == null) indices = SIndices;

            io.WriteUInt16(PixelSPR);
            io.WriteUInt16(PixelDir);
            io.WriteInt32(SVerts.Count);
            foreach (var vert in SVerts) WriteVert(io, vert);
            io.WriteInt32(SIndices.Count);
            io.WriteBytes(ToByteArray(SIndices.ToArray()));

            // version 4: coarser levels of detail
            var lodCount = LodVerts?.Count ?? 0;
            io.WriteInt32(lodCount);
            for (int l = 0; l < lodCount; l++)
            {
                io.WriteInt32(LodVerts[l].Count);
                foreach (var vert in LodVerts[l]) WriteVert(io, vert);
                io.WriteInt32(LodIndices[l].Count);
                io.WriteBytes(ToByteArray(LodIndices[l].ToArray()));
            }
        }

        private static void WriteVert(IoWriter io, DGRP3DVert vert)
        {
            io.WriteFloat(vert.Position.X);
            io.WriteFloat(vert.Position.Y);
            io.WriteFloat(vert.Position.Z);
            io.WriteFloat(vert.TextureCoordinate.X);
            io.WriteFloat(vert.TextureCoordinate.Y);
            io.WriteFloat(vert.Normal.X);
            io.WriteFloat(vert.Normal.Y);
            io.WriteFloat(vert.Normal.Z);
        }

        /// <summary>
        /// Levels of detail for a mesh that came without them (authored meshes: .fsom replacements,
        /// FSOM chunks, remesh packages), by quadric simplification of level 0 to each level's error
        /// bound. Texture seams are mesh borders, which the border planes keep in place. A level that
        /// doesn't save at least a quarter of the previous one's triangles is not worth a switch, and
        /// repeats it.
        /// </summary>
        public void GenerateLods(int levels, Func<int, float> levelError)
        {
            if (SVerts == null || SIndices == null || SIndices.Count < 3 || LodVerts != null) return;
            LodVerts = new List<List<DGRP3DVert>>();
            LodIndices = new List<List<int>>();
            var prevVerts = SVerts;
            var prevInds = SIndices;
            for (int l = 1; l < levels; l++)
            {
                var tol = levelError(l);
                var vertices = new global::FSO.Common.MeshSimplify.MSVertex[SVerts.Count];
                for (int i = 0; i < SVerts.Count; i++)
                    vertices[i] = new global::FSO.Common.MeshSimplify.MSVertex() { p = SVerts[i].Position, t = SVerts[i].TextureCoordinate, orig = i };
                var tris = new global::FSO.Common.MeshSimplify.MSTriangle[SIndices.Count / 3];
                for (int t = 0; t < tris.Length; t++)
                    tris[t] = new global::FSO.Common.MeshSimplify.MSTriangle()
                    { v = new global::FSO.Common.MeshSimplify.MSTriangleIndices(SIndices[t * 3], SIndices[t * 3 + 1], SIndices[t * 3 + 2]) };

                var simple = new global::FSO.Common.MeshSimplify.Simplify(tris, vertices);
                simple.BorderWeight = 2;
                simple.simplify_mesh(0, agressiveness: 3.5, iterations: 150, maxError: tol * tol * 6);

                if (simple.triangles.Length * 4 > (prevInds.Count / 3) * 3)
                {
                    // not worth it: repeat the previous level
                    LodVerts.Add(prevVerts);
                    LodIndices.Add(prevInds);
                    continue;
                }

                var verts = new List<DGRP3DVert>(simple.vertices.Length);
                foreach (var v in simple.vertices)
                {
                    // keep the authored normal of the vertex that survived (hard edges stay hard)
                    verts.Add(new DGRP3DVert(v.p, SVerts[v.orig].Normal, v.t));
                }
                var inds = new List<int>(simple.triangles.Length * 3);
                foreach (var t in simple.triangles)
                {
                    inds.Add(t.v.i0);
                    inds.Add(t.v.i1);
                    inds.Add(t.v.i2);
                }
                LodVerts.Add(verts);
                LodIndices.Add(inds);
                prevVerts = verts;
                prevInds = inds;
            }
        }

        private string GetOName(int dyn)
        {
            if (CustomTexture == 0)
            {
                return dyn + "_SPR_rot" + PixelDir + "_" + PixelSPR;
            }
            else
            {
                return dyn + "_TEX_" + PixelSPR;
            }
        }

        public void SaveOBJ(StreamWriter io, int dyn, ref int baseInd)
        {
            string o_name = GetOName(dyn);

            io.WriteLine("usemtl " + o_name);
            io.WriteLine("o " + o_name);
            foreach (var vert in SVerts)
            {
                io.WriteLine("v " + vert.Position.X.ToString(CultureInfo.InvariantCulture) + " " + vert.Position.Y.ToString(CultureInfo.InvariantCulture) + " " + vert.Position.Z.ToString(CultureInfo.InvariantCulture));
            }
            foreach (var vert in SVerts)
            {
                io.WriteLine("vt " + vert.TextureCoordinate.X.ToString(CultureInfo.InvariantCulture) + " " + (1 - vert.TextureCoordinate.Y).ToString(CultureInfo.InvariantCulture));
            }
            foreach (var vert in SVerts)
            {
                io.WriteLine("vn " + vert.Normal.X.ToString(CultureInfo.InvariantCulture) + " " + vert.Normal.Y.ToString(CultureInfo.InvariantCulture) + " " + vert.Normal.Z.ToString(CultureInfo.InvariantCulture));
            }

            io.Write("f ");
            var ticker = 0;
            var j = 0;
            foreach (var ind in SIndices)
            {
                var i = ind + baseInd;
                io.Write(i + "/" + i + "/" + i + " ");
                if (++ticker == 3)
                {
                    io.WriteLine("");
                    if (j < SIndices.Count - 1) io.Write("f ");
                    ticker = 0;
                }
                j++;
            }
            baseInd += SVerts.Count;
        }

        public void SaveMTL(StreamWriter io, int dyn, string path)
        {
            var oname = GetOName(dyn);
            if (Pixel != null)
            {
                Common.Utils.GameThread.NextUpdate(x =>
                {
                    try
                    {
                        using (var io2 = File.Open(Path.Combine(path, oname + ".png"), FileMode.Create))
                            Pixel.SaveAsPng(io2, Pixel.Width, Pixel.Height);
                    }
                    catch (Exception)
                    {

                    }
                });
            }
            io.WriteLine("newmtl " + oname);
            io.WriteLine("Ka 1.000 1.000 1.000");
            io.WriteLine("Kd 1.000 1.000 1.000");
            io.WriteLine("Ks 0.000 0.000 0.000");

            io.WriteLine("Ns 10.0000");
            io.WriteLine("illum 2");

            io.WriteLine("map_Kd " + oname + ".png");
            io.WriteLine("map_d " + oname + ".png");
        }

        public void Dispose()
        {
            Verts?.Dispose();
            Indices?.Dispose();
        }

        private static T[] ToTArray<T>(byte[] input)
        {
            var result = new T[input.Length / Marshal.SizeOf(typeof(T))];
            Buffer.BlockCopy(input, 0, result, 0, input.Length);
            return result;
        }

        private static byte[] ToByteArray<T>(T[] input)
        {
            var result = new byte[input.Length * Marshal.SizeOf(typeof(T))];
            Buffer.BlockCopy(input, 0, result, 0, result.Length);
            return result;
        }

        public void IncrementDataRef()
        {
            Interlocked.Increment(ref RefCount);
        }

        public void DecrementDataRef()
        {
            if (Interlocked.Decrement(ref RefCount) == 0)
            {
                SVerts = null;
                SIndices = null;
                LodVerts = null;
                LodIndices = null;
            }
        }
    }
}
