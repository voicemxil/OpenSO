using FSO.Files.FAR1;
using FSO.Files.Formats.IFF;
using FSO.Files.Formats.IFF.Chunks;
using FSO.Files.RC;
using FSO.Files.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Diagnostics;
using System.IO.Compression;

// Offline bench for RCSpriteMesher. See RCMeshBench.csproj for usage.

if (args.Length < 2)
{
    Console.WriteLine("usage: RCMeshBench <objectdata/objects dir> <name e.g. trees3> [out dir] [old MeshCache dir] [dgrp id filter]");
    return;
}

if (args[0] == "authored")
{
    // levels of detail for authored meshes (.fsom files), as DGRP3DMesh does at load
    long[] tot = new long[3];
    foreach (var file in args.Skip(1))
    {
        var parts0 = ReadFsom(file);
        var line = new long[3];
        var sw0 = Stopwatch.StartNew();
        foreach (var (v, i) in parts0)
        {
            var geom = new DGRP3DGeometry() { SVerts = v.ToList(), SIndices = i.ToList() };
            geom.GenerateLods(3, RCSpriteMesher.LevelError);
            line[0] += i.Length / 3;
            for (int l = 1; l < 3; l++) line[l] += geom.LodIndices[l - 1].Count / 3;
        }
        for (int l = 0; l < 3; l++) tot[l] += line[l];
        Console.WriteLine($"{Path.GetFileName(file)} tris {string.Join(" / ", line)} ({sw0.Elapsed.TotalMilliseconds:0} ms)");
    }
    Console.WriteLine($"TOTAL {string.Join(" / ", tot)}");
    return;
}

if (args[0] == "survey")
{
    // survey <objDir> <outCsv> <maxDgrpsPerFile> <oldCacheDir> names...
    Survey(args[1], args[2], int.Parse(args[3]), args[4], args.Skip(5).ToArray());
    return;
}

var objDir = args[0];
var name = args[1].ToLowerInvariant();
var outDir = args.Length > 2 && args[2] != "" ? args[2] : null;
var oldCache = args.Length > 3 ? args[3] : null;
var filter = args.Length > 4 ? args[4] : null;
if (outDir != null) Directory.CreateDirectory(outDir);

// optional tuning overrides
if (Environment.GetEnvironmentVariable("RC_TOL") is string tolS) RCSpriteMesher.FoliageTolerancePx = float.Parse(tolS);
if (Environment.GetEnvironmentVariable("RC_EXTRUDE") is string exS) RCSpriteMesher.FoliageExtrudePx = float.Parse(exS);
if (Environment.GetEnvironmentVariable("RC_UPSTREAM") == "1") { RCSpriteMesher.SolidGrazingDot = 0; RCSpriteMesher.StippleJump = 0; }
if (Environment.GetEnvironmentVariable("RC_GRAZE") is string gzS) RCSpriteMesher.SolidGrazingDot = float.Parse(gzS);
if (Environment.GetEnvironmentVariable("RC_BORDER") is string bwS) RCSpriteMesher.BorderWeight = float.Parse(bwS);
if (Environment.GetEnvironmentVariable("RC_SIGD") is string sdS) RCDepthRefine.SigmaDepth = float.Parse(sdS);
if (Environment.GetEnvironmentVariable("RC_SIGC") is string scS) RCDepthRefine.SigmaColour = float.Parse(scS);
if (Environment.GetEnvironmentVariable("RC_NOREFINE") == "1") RCSpriteMesher.RefineDepth = false;
if (Environment.GetEnvironmentVariable("RC_NONORM") == "1") RCSpriteMesher.DepthNormals = false;
if (Environment.GetEnvironmentVariable("RC_CREASE") is string crS) RCSpriteMesher.CreaseAngle = float.Parse(crS);
if (Environment.GetEnvironmentVariable("RC_NRADIUS") is string nrS) RCSpriteMesher.NormalRadius = int.Parse(nrS);

byte[] FindInFars(string pattern, string file)
{
    foreach (var far in Directory.GetFiles(objDir, pattern))
    {
        var arc = new FAR1Archive(far, true);
        foreach (var e in arc.GetAllFarEntries())
        {
            if (string.Equals(e.Filename, file, StringComparison.OrdinalIgnoreCase)) return arc.GetEntry(e);
        }
    }
    return null;
}

IffFile LoadIff(byte[] data, string filename)
{
    var iff = new IffFile();
    iff.Read(new MemoryStream(data));
    iff.Filename = filename;
    return iff;
}

var iff = LoadIff(FindInFars("objiff.far", name + ".iff") ?? throw new Exception("no iff"), name + ".iff");
var spf = LoadIff(FindInFars("objspf*.far", name + ".spf") ?? throw new Exception("no spf"), name + ".spf");

int levels = RCSpriteMesher.LevelSteps.Length;
long[] totalLevel = new long[levels];
long totalOld = 0;
var sw = new Stopwatch();
var done = new HashSet<ushort>();

foreach (var obj in iff.List<OBJD>())
{
    for (int g = 0; g < obj.NumGraphics; g++)
    {
        var id = (ushort)(obj.BaseGraphicID + g);
        if (done.Contains(id)) continue;
        var dgrp = spf.Get<DGRP>(id);
        if (dgrp == null) continue;
        if (filter != null && !filter.Split(',').Contains(id.ToString())) continue;
        done.Add(id);

        var config = DGRP3DMesh.GetConfig(dgrp, obj);
        var parts = new List<(RCLevelMesh[] meshes, SPR2Frame frame)>();
        sw.Restart();
        for (uint rotation = 0; rotation < 4; rotation++)
        {
            if (!DGRP3DMesh.UseRotation(config, obj, rotation)) continue;
            var img = dgrp.GetImage(1, 3, rotation);
            if (img == null) continue;
            foreach (var sprite in img.Sprites)
            {
                if (config.Flags.HasFlag(DGRPRCFlags.DisableFlip) && sprite.Flip) continue;
                var frame = Frame(sprite);
                if (frame == null || frame.ZBufferData == null) continue;
                if (Environment.GetEnvironmentVariable("RC_DUMPDEPTH") is string dd)
                {
                    Directory.CreateDirectory(dd);
                    using var f = File.Create(Path.Combine(dd, $"{name}_{id}_r{rotation}_s{sprite.SpriteID}.pgm"));
                    f.Write(System.Text.Encoding.ASCII.GetBytes($"P5\n{frame.Width} {frame.Height}\n255\n"));
                    f.Write(frame.ZBufferData);
                    using var c = File.Create(Path.Combine(dd, $"{name}_{id}_r{rotation}_s{sprite.SpriteID}.ppm"));
                    c.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{frame.Width} {frame.Height}\n255\n"));
                    foreach (var px in frame.PixelData) { c.WriteByte(px.R); c.WriteByte(px.G); c.WriteByte(px.B); }
                    using var a = File.Create(Path.Combine(dd, $"{name}_{id}_r{rotation}_s{sprite.SpriteID}_a.pgm"));
                    a.Write(System.Text.Encoding.ASCII.GetBytes($"P5\n{frame.Width} {frame.Height}\n255\n"));
                    foreach (var px in frame.PixelData) a.WriteByte(px.A);
                }
                var input = DGRP3DMesh.MakeSpriteInput(config, dgrp, obj, rotation, sprite, frame.Width, frame.Height);
                input.Depth = frame.ZBufferData;
                input.Colour = Environment.GetEnvironmentVariable("RC_NOCOLOUR") == "1" ? null : frame.PixelData;
                var meshes = RCSpriteMesher.Build(input, new List<Vector3>(), levels);
                parts.Add((meshes, frame));
            }
        }
        var ms = sw.Elapsed.TotalMilliseconds;

        var tris = new long[levels];
        for (int l = 0; l < levels; l++) foreach (var p in parts) tris[l] += p.meshes[l].TriangleCount;
        for (int l = 0; l < levels; l++) totalLevel[l] += tris[l];

        string oldInfo = "";
        List<(DGRP3DVert[] v, int[] i, SPR2Frame frame)> oldParts = null;
        if (oldCache != null)
        {
            var path = Path.Combine(oldCache, name + "_iff_" + id + ".fsom");
            if (File.Exists(path))
            {
                oldParts = ReadOld(path, dgrp);
                long ot = oldParts.Sum(x => (long)x.i.Length / 3);
                totalOld += ot;
                oldInfo = " old " + ot;
            }
        }

        Console.WriteLine($"{name}_iff_{id} [{obj.ChunkLabel}] flags={config.Flags} sprites={parts.Count} tris {string.Join(" / ", tris)}{oldInfo}  ({ms:0} ms)");

        if (outDir != null)
        {
            var bounds = Bounds(parts.SelectMany(p => p.meshes[0].Verts).Select(v => v.Position));
            Console.WriteLine($"  bounds L0 {bounds.Min} {bounds.Max}" + (oldParts != null ? $" old {Bounds(oldParts.SelectMany(p => p.v).Select(v => v.Position))}" : ""));
            foreach (var (yaw, tag) in new[] { (float.Parse(Environment.GetEnvironmentVariable("RC_YAW") ?? "0"), "iso"), (float.Parse(Environment.GetEnvironmentVariable("RC_YAW") ?? "0") + 0.4f, "turn") })
            {
                var view = Matrix.CreateRotationY(MathF.PI / 4 + yaw) * Matrix.CreateRotationX(float.Parse(Environment.GetEnvironmentVariable("RC_PITCH") ?? "0.5236"));
                for (int l = 0; l < levels; l++)
                {
                    Render(parts.Select(p => (p.meshes[l].Verts.ToArray(), p.meshes[l].Indices.ToArray(), p.frame)).ToList(),
                        view, bounds, Path.Combine(outDir, $"{name}_{id}_{tag}_L{l}"));
                }
                if (oldParts != null) Render(oldParts, view, bounds, Path.Combine(outDir, $"{name}_{id}_{tag}_old"));
            }
        }
    }
}

Console.WriteLine($"TOTAL tris per level {string.Join(" / ", totalLevel)}" + (oldCache != null ? $" old {totalOld}" : ""));

SPR2Frame Frame(DGRPSprite sprite)
{
    var spr2 = spf.Get<SPR2>((ushort)sprite.SpriteID);
    if (spr2 == null || sprite.SpriteFrameIndex >= spr2.Frames.Length) return null;
    var frame = spr2.Frames[sprite.SpriteFrameIndex];
    frame.DecodeIfRequired(true);
    frame.DecodeIfRequired(false);
    return frame;
}

List<(DGRP3DVert[] v, int[] i, SPR2Frame frame)> ReadOld(string path, DGRP dgrp)
{
    var result = new List<(DGRP3DVert[], int[], SPR2Frame)>();
    using var src = File.OpenRead(path);
    using var gz = new GZipStream(src, CompressionMode.Decompress);
    using var io = IoBuffer.FromStream(gz, ByteOrder.LITTLE_ENDIAN);
    io.ReadCString(4);
    var version = io.ReadInt32();
    io.ReadInt32();
    io.ReadPascalString();
    var geomCount = io.ReadInt32();
    for (int g = 0; g < geomCount; g++)
    {
        var sub = io.ReadInt32();
        for (int s = 0; s < sub; s++)
        {
            var spr = io.ReadUInt16();
            var dir = io.ReadUInt16();
            var vc = io.ReadInt32();
            var verts = new DGRP3DVert[vc];
            for (int i = 0; i < vc; i++)
            {
                var p = new Vector3(io.ReadFloat(), io.ReadFloat(), io.ReadFloat());
                var t = new Vector2(io.ReadFloat(), io.ReadFloat());
                var n = new Vector3(io.ReadFloat(), io.ReadFloat(), io.ReadFloat());
                verts[i] = new DGRP3DVert(p, n, t);
            }
            var ic = io.ReadInt32();
            var inds = new int[ic];
            for (int i = 0; i < ic; i++) inds[i] = io.ReadInt32();
            if (version > 3)
            {
                var lc = io.ReadInt32();
                for (int l = 0; l < lc; l++)
                {
                    io.ReadBytes(io.ReadInt32() * 32);
                    io.ReadBytes(io.ReadInt32() * 4);
                }
            }
            var frame = Frame(dgrp.GetImage(1, 3, dir).Sprites[spr]);
            result.Add((verts, inds, frame));
        }
    }
    return result;
}

static BoundingBox Bounds(IEnumerable<Vector3> pts)
{
    var list = pts.ToList();
    return list.Count == 0 ? new BoundingBox() : BoundingBox.CreateFromPoints(list);
}

// RC_BG=green shows holes against a colour no object uses

static byte[] Render(List<(DGRP3DVert[] v, int[] i, SPR2Frame frame)> parts, Matrix view, BoundingBox fit, string path)
{
    int size = int.Parse(Environment.GetEnvironmentVariable("RC_SIZE") ?? "360");
    var corners = fit.GetCorners().Select(c => Vector3.Transform(c, view)).ToArray();
    float minX = corners.Min(c => c.X), maxX = corners.Max(c => c.X);
    float minY = corners.Min(c => c.Y), maxY = corners.Max(c => c.Y);
    float scale = (size - 20) / Math.Max(maxX - minX, maxY - minY);
    float cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;

    var color = new byte[size * size * 3];
    var depth = new float[size * size];
    Array.Fill(depth, float.MinValue);
    for (int i = 0; i < color.Length; i++) color[i] = 90;
    var light = Vector3.Normalize(new Vector3(-0.4f, 0.8f, 0.45f));
    var shadeMode = Environment.GetEnvironmentVariable("RC_SHADE"); // clay | lit | normal

    foreach (var (verts, inds, frame) in parts)
    {
        if (frame == null || frame.PixelData == null) continue;
        var sv = verts.Select(v =>
        {
            var p = Vector3.Transform(v.Position, view);
            return new Vector3((p.X - cx) * scale + size / 2, (cy - p.Y) * scale + size / 2, p.Z);
        }).ToArray();
        for (int t = 0; t + 2 < inds.Length; t += 3)
        {
            int a = inds[t], b = inds[t + 1], c = inds[t + 2];
            var p0 = sv[a]; var p1 = sv[b]; var p2 = sv[c];
            float area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
            if (Math.Abs(area) < 1e-6f) continue;
            int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(p0.X, Math.Min(p1.X, p2.X))));
            int x1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(p0.X, Math.Max(p1.X, p2.X))));
            int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(p0.Y, Math.Min(p1.Y, p2.Y))));
            int y1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(p0.Y, Math.Max(p1.Y, p2.Y))));
            var n = Vector3.Normalize(Vector3.TransformNormal(verts[a].Normal + verts[b].Normal + verts[c].Normal, Matrix.Identity));
            float shade = 0.6f + 0.4f * Math.Abs(Vector3.Dot(float.IsNaN(n.X) ? Vector3.Up : n, light));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float w0 = ((p1.X - px) * (p2.Y - py) - (p2.X - px) * (p1.Y - py)) / area;
                    float w1 = ((p2.X - px) * (p0.Y - py) - (p0.X - px) * (p2.Y - py)) / area;
                    float w2 = 1 - w0 - w1;
                    if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                    float z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z;
                    int idx = y * size + x;
                    if (z <= depth[idx]) continue;
                    var uv = verts[a].TextureCoordinate * w0 + verts[b].TextureCoordinate * w1 + verts[c].TextureCoordinate * w2;
                    int tx = (int)(uv.X * frame.Width), ty = (int)(uv.Y * frame.Height);
                    if (tx < 0 || ty < 0 || tx >= frame.Width || ty >= frame.Height) continue;
                    var texel = frame.PixelData[ty * frame.Width + tx];
                    if (texel.A < 3) continue;
                    depth[idx] = z;
                    if (shadeMode != null)
                    {
                        // per pixel, from the interpolated vertex normals (as the game's shader does)
                        var pn = verts[a].Normal * w0 + verts[b].Normal * w1 + verts[c].Normal * w2;
                        pn = pn.LengthSquared() > 1e-12f ? Vector3.Normalize(pn) : Vector3.Up;
                        if (shadeMode == "normal")
                        {
                            var vn = Vector3.TransformNormal(pn, view);
                            color[idx * 3] = (byte)(127.5f + 127 * vn.X);
                            color[idx * 3 + 1] = (byte)(127.5f + 127 * vn.Y);
                            color[idx * 3 + 2] = (byte)(127.5f + 127 * vn.Z);
                        }
                        else
                        {
                            float lit = 0.25f + 0.75f * Math.Max(0, Vector3.Dot(pn, light));
                            bool clay = shadeMode == "clay";
                            color[idx * 3] = (byte)Math.Min(255, (clay ? 210 : texel.R) * lit);
                            color[idx * 3 + 1] = (byte)Math.Min(255, (clay ? 205 : texel.G) * lit);
                            color[idx * 3 + 2] = (byte)Math.Min(255, (clay ? 195 : texel.B) * lit);
                        }
                        continue;
                    }
                    color[idx * 3] = (byte)(texel.R * shade);
                    color[idx * 3 + 1] = (byte)(texel.G * shade);
                    color[idx * 3 + 2] = (byte)(texel.B * shade);
                }
            }
        }
    }

    for (int i = 0; i < depth.Length; i++) if (depth[i] == float.MinValue) { bool g = Environment.GetEnvironmentVariable("RC_BG") == "green"; color[i * 3] = (byte)(g ? 0 : 90); color[i * 3 + 1] = (byte)(g ? 255 : 90); color[i * 3 + 2] = (byte)(g ? 0 : 91); }
    if (path == null) return color;
    var ppm = path + ".ppm";
    using (var f = File.Create(ppm))
    {
        var header = System.Text.Encoding.ASCII.GetBytes($"P6\n{size} {size}\n255\n");
        f.Write(header);
        f.Write(color);
    }
    return color;
}

// Coverage mismatch (pixels covered in one image but not the other, over the union) and mean colour
// difference where both are covered.
static (double cov, double col) Diff(byte[] a, byte[] b)
{
    long union = 0, mismatch = 0, both = 0; double colSum = 0;
    for (int i = 0; i < a.Length; i += 3)
    {
        bool ca = !(a[i] == 90 && a[i + 1] == 90 && a[i + 2] == 91);
        bool cb = !(b[i] == 90 && b[i + 1] == 90 && b[i + 2] == 91);
        if (ca || cb) union++;
        if (ca != cb) mismatch++;
        if (ca && cb)
        {
            both++;
            colSum += (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2])) / 3.0;
        }
    }
    return (union == 0 ? 0 : (double)mismatch / union, both == 0 ? 0 : colSum / both);
}

static List<(DGRP3DVert[] v, int[] i)> ReadFsom(string path)
{
    var result = new List<(DGRP3DVert[], int[])>();
    using var src = File.OpenRead(path);
    using var gz = new GZipStream(src, CompressionMode.Decompress);
    using var io = IoBuffer.FromStream(gz, ByteOrder.LITTLE_ENDIAN);
    io.ReadCString(4);
    var version = io.ReadInt32();
    io.ReadInt32();
    io.ReadPascalString();
    var geomCount = io.ReadInt32();
    for (int g = 0; g < geomCount; g++)
    {
        var sub = io.ReadInt32();
        for (int s = 0; s < sub; s++)
        {
            io.ReadUInt16(); io.ReadUInt16();
            var vc = io.ReadInt32();
            var verts = new DGRP3DVert[vc];
            for (int i = 0; i < vc; i++)
            {
                var p = new Vector3(io.ReadFloat(), io.ReadFloat(), io.ReadFloat());
                var t = new Vector2(io.ReadFloat(), io.ReadFloat());
                var n = version > 1 ? new Vector3(io.ReadFloat(), io.ReadFloat(), io.ReadFloat()) : Vector3.Up;
                verts[i] = new DGRP3DVert(p, n, t);
            }
            var ic = io.ReadInt32();
            var inds = new int[ic];
            for (int i = 0; i < ic; i++) inds[i] = io.ReadInt32();
            if (version > 3)
            {
                var lc = io.ReadInt32();
                for (int l = 0; l < lc; l++) { io.ReadBytes(io.ReadInt32() * 32); io.ReadBytes(io.ReadInt32() * 4); }
            }
            result.Add((verts, inds));
        }
    }
    return result;
}

static void Survey(string objDir, string outCsv, int maxPer, string oldCache, string[] names)
{
    Environment.SetEnvironmentVariable("RC_SIZE", "200");
    var views = new List<Matrix>();
    foreach (var yaw in new[] { 0.4f, 1.9f, 3.5f, 5.0f })
        views.Add(Matrix.CreateRotationY(MathF.PI / 4 + yaw) * Matrix.CreateRotationX(0.5236f));
    views.Add(Matrix.CreateRotationY(0.9f) * Matrix.CreateRotationX(1.2f)); // from above

    var csv = new System.Text.StringBuilder();
    csv.AppendLine("object,label,foliage,tris_up,tris_new0,tris_dec1,tris_dec2,tris_grid1,tris_grid2,up_cov,up_col,dec1_cov,dec1_col,dec2_cov,dec2_col,grid1_cov,grid1_col,grid2_cov,grid2_col,old_cov,old_col,tris_old");
    var farCache = new Dictionary<string, byte[]>();
    foreach (var name in names)
    {
        IffFile iff, spf;
        try
        {
            iff = LoadIffS(FindS(objDir, "objiff.far", name + ".iff"), name + ".iff");
            spf = LoadIffS(FindS(objDir, "objspf*.far", name + ".spf"), name + ".spf");
        }
        catch { Console.WriteLine("skip " + name); continue; }
        int count = 0;
        var done = new HashSet<ushort>();
        foreach (var obj in iff.List<OBJD>())
        {
            for (int g = 0; g < obj.NumGraphics && count < maxPer; g++)
            {
                var id = (ushort)(obj.BaseGraphicID + g);
                if (!done.Add(id)) continue;
                var dgrp = spf.Get<DGRP>(id);
                if (dgrp == null) continue;
                try
                {
                    var config = DGRP3DMesh.GetConfig(dgrp, obj);
                    bool foliage = config.Flags.HasFlag(DGRPRCFlags.IncreaseDensity);
                    // what upstream did: only tree files (by its Contains("tree")) were foliage; those
                    // can only be compared through old caches
                    bool upstreamFoliage = name.Contains("tree");
                    var newConfig = config;

                    List<(RCLevelMesh[] m, SPR2Frame f)> run(bool grid, bool upstream)
                    {
                        config = newConfig;
                        if (upstream && !upstreamFoliage)
                        {
                            config = new DGRPRCParams(newConfig);
                            config.Flags &= ~DGRPRCFlags.IncreaseDensity;
                        }
                        RCSpriteMesher.SolidLevelsFromGrid = grid;
                        var graze = RCSpriteMesher.SolidGrazingDot; var stip = RCSpriteMesher.StippleJump;
                        if (upstream) { RCSpriteMesher.SolidGrazingDot = 0; RCSpriteMesher.StippleJump = 0; }
                        var parts = new List<(RCLevelMesh[], SPR2Frame)>();
                        for (uint rotation = 0; rotation < 4; rotation++)
                        {
                            if (!DGRP3DMesh.UseRotation(config, obj, rotation)) continue;
                            var img = dgrp.GetImage(1, 3, rotation);
                            if (img == null) continue;
                            foreach (var sprite in img.Sprites)
                            {
                                if (config.Flags.HasFlag(DGRPRCFlags.DisableFlip) && sprite.Flip) continue;
                                var spr2 = spf.Get<SPR2>((ushort)sprite.SpriteID);
                                if (spr2 == null || sprite.SpriteFrameIndex >= spr2.Frames.Length) continue;
                                var frame = spr2.Frames[sprite.SpriteFrameIndex];
                                frame.DecodeIfRequired(true); frame.DecodeIfRequired(false);
                                if (frame.ZBufferData == null) continue;
                                var input = DGRP3DMesh.MakeSpriteInput(config, dgrp, obj, rotation, sprite, frame.Width, frame.Height);
                                input.Depth = frame.ZBufferData;
                                parts.Add((RCSpriteMesher.Build(input, new List<Vector3>(), 3), frame));
                            }
                        }
                        RCSpriteMesher.SolidLevelsFromGrid = false;
                        RCSpriteMesher.SolidGrazingDot = graze; RCSpriteMesher.StippleJump = stip;
                        return parts;
                    }

                    var dec = run(false, false);
                    if (dec.Count == 0) continue;
                    var grid = foliage ? dec : run(true, false);
                    var up = upstreamFoliage ? null : run(false, true);
                    long tris(List<(RCLevelMesh[] m, SPR2Frame f)> p, int l) => p.Sum(x => (long)x.m[l].TriangleCount);
                    List<(DGRP3DVert[], int[], SPR2Frame)> lv(List<(RCLevelMesh[] m, SPR2Frame f)> p, int l) =>
                        p.Select(x => (x.m[l].Verts.ToArray(), x.m[l].Indices.ToArray(), x.f)).ToList();

                    var bounds = Bounds(dec.SelectMany(p => p.m[0].Verts).Select(v => v.Position));
                    var refImgs = views.Select(v => Render(lv(dec, 0), v, bounds, null)).ToList();
                    (double, double) score(List<(DGRP3DVert[], int[], SPR2Frame)> parts, List<byte[]> against)
                    {
                        double c = 0, k = 0;
                        for (int v = 0; v < views.Count; v++) { var d = Diff(Render(parts, views[v], bounds, null), against[v]); c += d.cov; k += d.col; }
                        return (c / views.Count, k / views.Count);
                    }
                    // the upstream mesh is the reference for the new level 0; new level 0 for the coarser levels
                    var upImgs = up != null ? views.Select(v => Render(lv(up, 0), v, bounds, null)).ToList() : null;
                    var upS = upImgs != null ? score(lv(dec, 0), upImgs) : (0, 0);
                    var d1 = score(lv(dec, 1), refImgs); var d2 = score(lv(dec, 2), refImgs);
                    var g1 = foliage ? d1 : score(lv(grid, 1), refImgs); var g2 = foliage ? d2 : score(lv(grid, 2), refImgs);

                    (double, double) oldS = (-1, -1); long oldT = -1;
                    var path = Path.Combine(oldCache, name + "_iff_" + id + ".fsom");
                    if (File.Exists(path))
                    {
                        var old = ReadOldS(path, dgrp, spf);
                        oldT = old.Sum(x => (long)x.Item2.Length / 3);
                        oldS = score(old, refImgs);
                    }

                    csv.AppendLine(string.Join(",", $"{name}_{id}", "\"" + obj.ChunkLabel.Replace("\"", "") + "\"", foliage ? 1 : 0,
                        up != null ? tris(up, 0) : -1, tris(dec, 0), tris(dec, 1), tris(dec, 2), tris(grid, 1), tris(grid, 2),
                        upS.Item1.ToString("0.0000"), upS.Item2.ToString("0.00"), d1.Item1.ToString("0.0000"), d1.Item2.ToString("0.00"),
                        d2.Item1.ToString("0.0000"), d2.Item2.ToString("0.00"), g1.Item1.ToString("0.0000"), g1.Item2.ToString("0.00"),
                        g2.Item1.ToString("0.0000"), g2.Item2.ToString("0.00"), oldS.Item1.ToString("0.0000"), oldS.Item2.ToString("0.00"), oldT));
                    count++;
                }
                catch (Exception e) { Console.WriteLine($"{name}_{id}: {e.GetType().Name} {e.Message}"); }
            }
        }
        Console.WriteLine($"{name}: {count}");
        File.WriteAllText(outCsv, csv.ToString());
    }
}

static byte[] FindS(string objDir, string pattern, string file)
{
    foreach (var far in Directory.GetFiles(objDir, pattern))
    {
        var arc = new FAR1Archive(far, true);
        foreach (var e in arc.GetAllFarEntries())
            if (string.Equals(e.Filename, file, StringComparison.OrdinalIgnoreCase)) return arc.GetEntry(e);
    }
    throw new FileNotFoundException(file);
}

static IffFile LoadIffS(byte[] data, string filename)
{
    var iff = new IffFile();
    iff.Read(new MemoryStream(data));
    iff.Filename = filename;
    return iff;
}

static List<(DGRP3DVert[], int[], SPR2Frame)> ReadOldS(string path, DGRP dgrp, IffFile spf)
{
    var result = new List<(DGRP3DVert[], int[], SPR2Frame)>();
    var geoms = ReadFsomWithTex(path);
    foreach (var (v, i, spr, dir) in geoms)
    {
        if (dir == 65535) continue;
        var sprite = dgrp.GetImage(1, 3, dir)?.Sprites[spr];
        if (sprite == null) continue;
        var spr2 = spf.Get<SPR2>((ushort)sprite.SpriteID);
        var frame = spr2.Frames[sprite.SpriteFrameIndex];
        frame.DecodeIfRequired(false);
        result.Add((v, i, frame));
    }
    return result;
}

static List<(DGRP3DVert[], int[], ushort, ushort)> ReadFsomWithTex(string path)
{
    var result = new List<(DGRP3DVert[], int[], ushort, ushort)>();
    using var src = File.OpenRead(path);
    using var gz = new GZipStream(src, CompressionMode.Decompress);
    using var io = IoBuffer.FromStream(gz, ByteOrder.LITTLE_ENDIAN);
    io.ReadCString(4);
    var version = io.ReadInt32();
    io.ReadInt32();
    io.ReadPascalString();
    var geomCount = io.ReadInt32();
    for (int g = 0; g < geomCount; g++)
    {
        var sub = io.ReadInt32();
        for (int s = 0; s < sub; s++)
        {
            var spr = io.ReadUInt16(); var dir = io.ReadUInt16();
            var vc = io.ReadInt32();
            var verts = new DGRP3DVert[vc];
            for (int i = 0; i < vc; i++)
            {
                var p = new Vector3(io.ReadFloat(), io.ReadFloat(), io.ReadFloat());
                var t = new Vector2(io.ReadFloat(), io.ReadFloat());
                var n = version > 1 ? new Vector3(io.ReadFloat(), io.ReadFloat(), io.ReadFloat()) : Vector3.Up;
                verts[i] = new DGRP3DVert(p, n, t);
            }
            var ic = io.ReadInt32();
            var inds = new int[ic];
            for (int i = 0; i < ic; i++) inds[i] = io.ReadInt32();
            if (version > 3)
            {
                var lc = io.ReadInt32();
                for (int l = 0; l < lc; l++) { io.ReadBytes(io.ReadInt32() * 32); io.ReadBytes(io.ReadInt32() * 4); }
            }
            result.Add((verts, inds, spr, dir));
        }
    }
    return result;
}
