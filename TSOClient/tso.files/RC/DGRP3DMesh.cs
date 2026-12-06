using FSO.Common;
using FSO.Common.MeshSimplify;
using FSO.Common.Rendering;
using FSO.Common.Utils;
using FSO.Files.Formats.IFF.Chunks;
using FSO.Files.RC.Utils;
using FSO.Files.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FSO.Files.RC
{
    public class DGRP3DMesh
    {
        //1: initial 3d format
        //2: normals
        //3: depth mask (for sinks, fireplaces)
        //4: levels of detail (per geometry) and their error bounds (per mesh)
        public static int CURRENT_VERSION = 4;
        // 23: multi-resolution reconstruction with levels of detail, error bounded foliage simplification
        // 24: solid objects take their coarser levels from decimating level 0 (hollow parts stay open)
        // 25: solid objects drop the triangles each rotation sees edge-on (smeared curtains)
        // 26: solid objects fill stippled translucency in depth before meshing
        // 27: foliage by name and label (shrubs, plants, flowers, lamps with trees), no tree exclusions
        // 28: solid coarse levels weld coincident vertices before decimating (they barely reduced)
        // 29: solid objects smooth their depth within surfaces before meshing; normals from that depth with hard edges kept
        public static int CURRENT_RECONSTRUCT = 29; // above any prior fork value so stale caches regenerate

        /// <summary>
        /// Where reconstructions are cached. Version 4 files (with levels of detail) get their own folder:
        /// builds before them would take a newer ReconstructVersion as current and misread the layout.
        /// </summary>
        public static string CacheFolder = "MeshCache4/";

        public static DGRPRCParams DefaultParams = new DGRPRCParams();
        public static Dictionary<string, DGRPRCParams> ParamsByIff = new Dictionary<string, DGRPRCParams>()
        {
            {"windows2.iff", new DGRPRCParams() { Rotations = new bool[] {true, true, false, false } } },
            {"windows.iff", new DGRPRCParams() { Rotations = new bool[] {true, true, false, false } } },
            {"windows5.iff", new DGRPRCParams() { DoorFix = true } },

            {"windowslodge.iff", new DGRPRCParams() { DoorFix = true } },
            {"doors.iff", new DGRPRCParams() { DoorFix = true, Flags = DGRPRCFlags.DisableFlip } },
            {"doors5.iff", new DGRPRCParams() { DoorFix = true } },
            {"doorsmagic.iff", new DGRPRCParams() { DoorFix = true } },

            {"phones.iff", new DGRPRCParams() { Rotations = new bool[] {true, true, false, false }, StartDGRP = 200, EndDGRP = 207 } },

            {"countercasino.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counters.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counters2.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counters3.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counters4.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counters5.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counters6.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"counterwall.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"oj-rest-counters.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"oj-rest-pickup-counters.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFix } },
            {"dishwashers.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFixBasic } },
            {"trashcompactor.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFixBasic } },
            {"3tileclock.iff", new DGRPRCParams() { BlenderTweak = true } },

            {"fencessuperstar.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },
            {"fencesnowbank.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },
            {"fencesunleashed.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },
            {"fencelodgestone.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },
            {"fencecarnival.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },
            {"fencesspellbound.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },
            {"columnarchmagic.iff", new DGRPRCParams() { Flags = DGRPRCFlags.ObjectFenceFix } },

            {"awnings.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFixBasic } },
            {"awnings3.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFixBasic } },
            {"awnings4.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFixBasic } },
            {"awningthatch.iff", new DGRPRCParams() { Flags = DGRPRCFlags.CounterFixBasic } },

            {"plantboxfenceunleashed.iff", new DGRPRCParams() { Flags = DGRPRCFlags.TileFix } },
            {"fenceflowersnow.iff", new(DGRPRCFlags.ObjectFenceFix) },
            {"conveyorbelt.iff", new(DGRPRCFlags.TileFix) },
            {"castlefence.iff", new(DGRPRCFlags.ObjectFenceFix) },
            {"fenceshd.iff", new(DGRPRCFlags.ObjectFenceFix) },
            {"flowersoutdoor.iff", new(DGRPRCFlags.TileFix) },
            {"columnarchscifi.iff", new(DGRPRCFlags.ObjectFenceFix) },

            {"fenceparty.iff", new(DGRPRCFlags.ObjectFenceFix) },
            {"fences.iff", new(DGRPRCFlags.ObjectFenceFix) },

            // depends on dgrp # (box left mid l t x)
            {"fencesstonevacation.iff", new(DGRPRCFlags.ObjectFence6Graphic) },
            {"plantboxfence.iff", new(DGRPRCFlags.ObjectFence6Graphic) },

            // needs one flip to complete the other side?
            // tablesend5
            
            {"elevatorfreight.iff", new(DGRPRCFlags.TileFix) { Rotations = [true, false, true, false] } },
            {"elevatorhotel.iff", new(DGRPRCFlags.TileFix) { Rotations = [true, false, true, false] } },
            {"elevatormodern.iff", new(DGRPRCFlags.TileFix) { Rotations = [true, false, true, false] } },
            {"paintings2.iff", new(DGRPRCFlags.DisableFlip | DGRPRCFlags.BackfaceAdjust) },
            {"paintings3.iff", new(DGRPRCFlags.DisableFlip | DGRPRCFlags.BackfaceAdjust) },
            {"paintings4.iff", new(DGRPRCFlags.DisableFlip | DGRPRCFlags.BackfaceAdjust) },
            {"paintings7.iff", new(DGRPRCFlags.DisableFlip | DGRPRCFlags.BackfaceAdjust) },
            {"mirrors2.iff", new(DGRPRCFlags.DisableFlip | DGRPRCFlags.BackfaceAdjust) },
            {"windows4.iff", new(DGRPRCFlags.DisableFlip) },

            {"timer.iff", new(DGRPRCFlags.DisableFlip) },
            {"fso_fireball.iff", new(DGRPRCFlags.IncreaseDensity) },
        };

        public static Queue<Action> QueuedRC = new Queue<Action>();
        public static AutoResetEvent NewRecon = new AutoResetEvent(false);

        public static bool Sync;
        public static void InitRCWorkers()
        {
            var cores = Math.Max(1, Environment.ProcessorCount-1); //maybe detect hyperthreading somehow
            for (int i=0; i<cores; i++)
            {
                var thread = new Thread(RCWorkerLoop);
                thread.Priority = ThreadPriority.BelowNormal;
                //todo: priority below normal, so we dont disrupt the game?
                thread.Start();
            }
        }

        public static void QueueWork(Action work)
        {
            if (Sync) work();
            else
            {
                lock (QueuedRC) QueuedRC.Enqueue(work);
                NewRecon.Set();
            }
        }

        public static int GetWorkCount()
        {
            lock (QueuedRC) return QueuedRC.Count;
        }

        public static void RCWorkerLoop()
        {
            while (!GameThread.Killed)
            {
                Action item = null;
                while (true)
                {
                    lock (QueuedRC)
                    {
                        if (QueuedRC.Count > 0) item = QueuedRC.Dequeue();
                        else break;
                    }
                    item?.Invoke();
                }
                WaitHandle.WaitAny(new WaitHandle[] { NewRecon, GameThread.OnKilled });
            }
        }

        public static void SaveAsync(DGRP3DMesh mesh)
        {
            mesh.IncrementDataRef();
            QueueWork(() =>
            {
                mesh.Save();
                mesh.DecrementDataRef();
            });
        }

        //END STATIC

        public int Version = CURRENT_VERSION;
        public int ReconstructVersion;
        public string Name;
        public List<Dictionary<Texture2D, DGRP3DGeometry>> Geoms;
        public DGRP3DMaskType MaskType = DGRP3DMaskType.None;
        public DGRP3DGeometry DepthMask;
        public BoundingBox? Bounds;

        /// <summary>
        /// Geometric error of each level of detail, in mesh units (see RCSpriteMesher.LevelError).
        /// Null or a single entry: no levels beyond 0.
        /// </summary>
        public float[] LodError;
        public int LodCount => LodError?.Length ?? 1;

        /// <summary>Levels of detail generated for meshes that come without them.</summary>
        public static int AuthoredLodLevels = 3;

        /// <summary>
        /// True if any geometry group retained collision triangles. When false (e.g. bounds-only stubs),
        /// picking should fall back to the AABB rather than treating every ray as a miss.
        /// </summary>
        public bool HasCollisionMesh
        {
            get
            {
                foreach (var g in Geoms)
                    foreach (var e in g)
                        if (e.Value.ColIndices != null && e.Value.ColIndices.Length > 0) return true;
                return false;
            }
        }

        /// <summary>
        /// Closest ray hit distance against the retained collision meshes (mesh-local space), counting
        /// near-misses within <paramref name="tolerance"/> local units as hits, or null.
        /// </summary>
        public float? IntersectsRay(Ray ray, float tolerance)
        {
            float? best = null;
            foreach (var g in Geoms)
                foreach (var e in g)
                {
                    var t = e.Value.IntersectsRay(ray, tolerance);
                    if (t != null && (best == null || t < best)) best = t;
                }
            return best;
        }


        //for internal use
        private int TotalSprites;
        private int CompletedCount;
        public List<Vector3> BoundPts = new List<Vector3>();

        private List<List<DGRP3DGeometry>> UnloadedGeoms;

        /// <summary>
        /// Create a DGRP3DMesh from FSOM data.
        /// </summary>
        /// <remarks>The source stream will be disposed by this method, either immediately or when asset streaming completes.</remarks>
        /// <param name="dgrp">The DGRP this mesh represents</param>
        /// <param name="source">Source stream containing FSOM mesh data</param>
        /// <param name="gd">Graphics device</param>
        public DGRP3DMesh(DGRP dgrp, OBJD obj, Stream source, GraphicsDevice gd)
        {
            Geoms = new List<Dictionary<Texture2D, DGRP3DGeometry>>();
            if (AssetStreaming.LoadingType > AssetStreamingMode.None)
            {
                ReconstructVersion = CURRENT_RECONSTRUCT;
                Name = "Loading";

                AssetStreaming.AddLoadingResource();

                Task.Run(() =>
                {
                    try
                    {
                        LoadData(dgrp, source, gd);
                    }
                    catch
                    {
                        AssetStreaming.InStreamUpdate(() =>
                        {
                            CleanupFailedLoad(dgrp, obj, gd, null);
                            AssetStreaming.RemoveLoadingResource();
                        });
                    }
                    finally
                    {
                        source.Dispose();
                    }

                    AssetStreaming.InStreamUpdate(() =>
                    {
                        CompleteFSOMLoad(gd);

                        AssetStreaming.RemoveLoadingResource();
                    });
                });
            }
            else
            {
                try
                {
                    LoadData(dgrp, source, gd);
                }
                catch (Exception e)
                {

                }
                finally
                {
                    source.Dispose();
                }

                CompleteFSOMLoad(gd);
            }
        }

        /// <summary>
        /// Create a DGRP3DMesh from FSOM data.
        /// </summary>
        /// <param name="dgrp">The DGRP this mesh represents</param>
        /// <param name="filePath">Path to a file containing FSOM mesh data</param>
        /// <param name="gd">Graphics device</param>
        public DGRP3DMesh(DGRP dgrp, OBJD obj, string filePath, GraphicsDevice gd)
        {
            Geoms = new List<Dictionary<Texture2D, DGRP3DGeometry>>();
            if (AssetStreaming.LoadingType > AssetStreamingMode.None)
            {
                ReconstructVersion = CURRENT_RECONSTRUCT;
                Name = "Loading";

                AssetStreaming.AddLoadingResource();

                Task.Run(() =>
                {
                    // Open the stream in the task, as the file ctor can be a bit expensive.
                    try
                    {
                        using (var source = File.OpenRead(filePath))
                        {
                            LoadData(dgrp, source, gd);
                        }
                    }
                    catch
                    {
                        AssetStreaming.InStreamUpdate(() =>
                        {
                            CleanupFailedLoad(dgrp, obj, gd, filePath);
                            AssetStreaming.RemoveLoadingResource();
                        });
                    }

                    AssetStreaming.InStreamUpdate(() =>
                    {
                        CompleteFSOMLoad(gd);

                        AssetStreaming.RemoveLoadingResource();
                    });
                });
            }
            else
            {
                using (var source = File.OpenRead(filePath))
                {
                    LoadData(dgrp, source, gd);
                }

                CompleteFSOMLoad(gd);
            }
        }

        private void CleanupFailedLoad(DGRP dgrp, OBJD obj, GraphicsDevice gd, string filePath)
        {
            UnloadedGeoms?.Clear();

            if (obj != null)
            {
                GenerateMesh(dgrp, obj, gd);
            }
            else
            {
                CompleteFSOMLoad(gd);
            }
        }

        /// <summary>
        /// Header-only check that a cached .fsom has geometry and a current ReconstructVersion, so the
        /// async streaming path never hits LoadData's "outdated" throw. 0 = replacement mesh, never outdated.
        /// False on any read error.
        /// </summary>
        public static bool FileMeshCurrent(string filePath)
        {
            try
            {
                using (var source = File.OpenRead(filePath))
                using (var cstream = new GZipStream(source, CompressionMode.Decompress))
                using (var io = IoBuffer.FromStream(cstream, ByteOrder.LITTLE_ENDIAN))
                {
                    io.ReadCString(4);                // "FSOm"
                    io.ReadInt32();                   // Version
                    var reconstruct = io.ReadInt32(); // ReconstructVersion
                    if (reconstruct != 0 && reconstruct < CURRENT_RECONSTRUCT) return false; // outdated -> regenerate
                    io.ReadPascalString();            // Name
                    return io.ReadInt32() > 0;        // geomCount
                }
            }
            catch { return false; }
        }

        private void LoadData(DGRP dgrp, Stream source, GraphicsDevice gd)
        {
            using (var cstream = new GZipStream(source, CompressionMode.Decompress))
            {
                using (var io = IoBuffer.FromStream(cstream, ByteOrder.LITTLE_ENDIAN))
                {

                    var fsom = io.ReadCString(4);
                    Version = io.ReadInt32();
                    ReconstructVersion = io.ReadInt32();
                    if (ReconstructVersion != 0 && ReconstructVersion < CURRENT_RECONSTRUCT)
                        throw new Exception("Reconstruction outdated, must be rerun!");
                    Name = io.ReadPascalString();

                    var geomCount = io.ReadInt32();
                    UnloadedGeoms = new List<List<DGRP3DGeometry>>();
                    for (int i = 0; i < geomCount; i++)
                    {
                        var d = new List<DGRP3DGeometry>();
                        var subCount = io.ReadInt32();
                        for (int j = 0; j < subCount; j++)
                        {
                            var geom = new DGRP3DGeometry(io, dgrp, gd, Version);
                            //if (geom.Pixel == null && geom.PrimCount > 0) throw new Exception("Invalid Mesh! (old format)"); //TODO?
                            d.Add(geom);
                        }
                        UnloadedGeoms.Add(d);
                    }

                    if (Version > 2)
                    {
                        MaskType = (DGRP3DMaskType)io.ReadInt32();
                        if (MaskType > DGRP3DMaskType.None)
                            DepthMask = new DGRP3DGeometry(io, dgrp, gd, Version);
                    }

                    var x = io.ReadFloat();
                    var y = io.ReadFloat();
                    var z = io.ReadFloat();
                    var x2 = io.ReadFloat();
                    var y2 = io.ReadFloat();
                    var z2 = io.ReadFloat();
                    Bounds = new BoundingBox(new Vector3(x, y, z), new Vector3(x2, y2, z2));

                    if (Version > 3)
                    {
                        var lodCount = io.ReadInt32();
                        if (lodCount > 1)
                        {
                            LodError = new float[lodCount];
                            for (int i = 0; i < lodCount; i++) LodError[i] = io.ReadFloat();
                        }
                    }
                }
            }

            if (LodError == null) GenerateAuthoredLods();
        }

        /// <summary>
        /// Levels of detail for a mesh that was loaded without any (an authored mesh, or one saved by an
        /// older version), by simplifying each geometry to the same error bounds the reconstruction uses.
        /// Runs wherever the mesh data was read (the asset streaming task, normally).
        /// </summary>
        private void GenerateAuthoredLods()
        {
            if (UnloadedGeoms == null || AuthoredLodLevels < 2) return;
            try
            {
                foreach (var group in UnloadedGeoms)
                    foreach (var geom in group) geom.GenerateLods(AuthoredLodLevels, RCSpriteMesher.LevelError);
                LodError = new float[AuthoredLodLevels];
                for (int i = 0; i < LodError.Length; i++) LodError[i] = RCSpriteMesher.LevelError(i);
            }
            catch
            {
                // a mesh that doesn't simplify still draws at level 0
                foreach (var group in UnloadedGeoms)
                    foreach (var geom in group) { geom.LodVerts = null; geom.LodIndices = null; }
                LodError = null;
            }
        }

        private void CompleteFSOMLoad(GraphicsDevice gd)
        {
            if (UnloadedGeoms != null)
            {
                foreach (var group in UnloadedGeoms)
                {
                    var d = new Dictionary<Texture2D, DGRP3DGeometry>();
                    foreach (var geom in group)
                    {
                        geom.CompleteFSOMLoad(gd);

                        if (geom.Pixel != null)
                        {
                            d[geom.Pixel] = geom;
                        }
                    }

                    Geoms.Add(d);
                }
            }

            DepthMask?.CompleteFSOMLoad(gd);
        }

        public string SaveDirectory;

        public DGRP3DMesh(DGRP dgrp, OBJD obj, GraphicsDevice gd)
        {
            Geoms = new List<Dictionary<Texture2D, DGRP3DGeometry>>();

            GenerateMesh(dgrp, obj, gd);
        }

        /// <summary>
        /// The reconstruction settings for a DGRP: an FSOR chunk in the object, the per-IFF table, or
        /// the defaults; trees get foliage treatment.
        /// </summary>
        public static DGRPRCParams GetConfig(DGRP dgrp, OBJD obj)
        {
            var lower = obj.ChunkParent.Filename.ToLowerInvariant();
            var config = obj.ChunkParent.List<FSOR>()?.FirstOrDefault()?.Params;
            if (config == null)
            {
                if (!ParamsByIff.TryGetValue(lower, out config)) config = DefaultParams;
            }
            if (!config.InRange(dgrp.ChunkID)) config = DefaultParams;

            // Foliage gets the cell mesher (see RCSpriteMesher): every leaf pixel covered, no curtains
            // between leaf layers, simplified to an error bound. Objects that rely on the tile edge fixes
            // or door handling keep the regular mesher.
            if (IsFoliage(lower, obj.ChunkLabel) && !config.DoorFix && (config.Flags & EdgeFixFlags) == 0)
            {
                config = new DGRPRCParams(config);
                config.Flags |= DGRPRCFlags.IncreaseDensity;
            }
            return config;
        }

        private const DGRPRCFlags EdgeFixFlags = DGRPRCFlags.CounterFix | DGRPRCFlags.CounterFixBasic | DGRPRCFlags.TileFix
            | DGRPRCFlags.ObjectFenceFix | DGRPRCFlags.ObjectFence6Graphic;

        // anywhere in the file name (christmastree.iff, shrubs4.iff, plantboxfence.iff...)
        private static readonly string[] FoliageFileWords = { "tree", "shrub", "plant", "flower", "cactus" };
        // at the start of a word of the object label
        private static readonly string[] FoliageLabelWords =
        {
            "tree", "shrub", "bush", "plant", "flower", "cactus", "palm", "grass", "fern", "ivy",
            "topiary", "cattail", "cat tail", "weed", "leaves", "bonsai", "vine", "saguaro", "agave",
            "prickly", "tumbleweed", "foliage"
        };

        private static readonly string[] NotFoliageLabelWords =
            { "hedge", "door", "window", "table", "chair", "painting", "sofa", "counter", "fence", "wallpaper" };

        /// <summary>
        /// Foliage, by object file name or object label: trees (trees3.iff, christmastree.iff, the street
        /// lamps with trees...), shrubs, plants, flowers. "street" doesn't count as a tree.
        /// </summary>
        public static bool IsFoliage(string lowerFilename, string label)
        {
            var l = " " + (label ?? "").ToLowerInvariant().Replace("street", "");
            // shaped like furniture: box hedges, bamboo furniture, flower paintings, doors and windows
            foreach (var w in NotFoliageLabelWords) if (HasWordStart(l, w)) return false;
            var file = lowerFilename.Replace("street", "");
            foreach (var w in FoliageFileWords) if (file.Contains(w)) return true;
            foreach (var w in FoliageLabelWords) if (HasWordStart(l, w)) return true;
            return false;
        }

        // l starts with a space
        private static bool HasWordStart(string l, string w)
        {
            for (int i = l.IndexOf(w); i >= 0; i = l.IndexOf(w, i + 1))
                if (!char.IsLetter(l[i - 1])) return true;
            return false;
        }

        /// <summary>
        /// Everything the mesher needs for one sprite of a DGRP image (rotation), apart from its depth.
        /// </summary>
        public static RCSpriteInput MakeSpriteInput(DGRPRCParams config, DGRP dgrp, OBJD obj, uint rotation, DGRPSprite sprite, int w, int h)
        {
            var zOff = (config.BlenderTweak) ? -57.5f : -55f;

            var mat = Matrix.CreateTranslation(new Vector3(-72, -344, zOff));
            mat *= Matrix.CreateScale((1f / (128)) * 1.43f);//1.4142135623730f);
            mat *= Matrix.CreateScale(1, -1, 1);

            mat *= Matrix.CreateRotationX((float)Math.PI / -6);
            mat *= Matrix.CreateRotationY(((float)Math.PI / 4) * (1 + rotation * 2));

            var sprMat = mat * Matrix.CreateTranslation(new Vector3(sprite.ObjectOffset.X, sprite.ObjectOffset.Z, sprite.ObjectOffset.Y) * new Vector3(1f / 16f, 1f / 5f, 1f / 16f));

            return new RCSpriteInput()
            {
                Width = w,
                Height = h,
                SprMat = sprMat,
                Pos = sprite.SpriteOffset + new Vector2(72, 348 - h),
                Flip = sprite.Flip,
                Config = config,
                GraphicIndex = dgrp.ChunkID - obj.BaseGraphicID,
                Rotation = rotation,
                DepthFactor = (config.BlenderTweak) ? 0.40f : 0.39f,
                IsBack = (rotation == 0 || rotation == 3),
                AllRotations = !config.DoorFix && config.Rotations.All(x => x)
                    && !config.Flags.HasFlag(DGRPRCFlags.DisableFlip),
            };
        }

        /// <summary>True if this rotation of the DGRP is reconstructed at all.</summary>
        public static bool UseRotation(DGRPRCParams config, OBJD obj, uint rotation)
        {
            if (config.DoorFix)
            {
                if ((obj.SubIndex & 0xFF) == 1) return (rotation + 1) % 4 <= 1;
                else return (rotation + 1) % 4 >= 2;
            }
            return config.Rotations[rotation];
        }

        private void GenerateMesh(DGRP dgrp, OBJD obj, GraphicsDevice gd)
        {
            var saveDirectory = Path.Combine(FSOEnvironment.UserDir, DGRP3DMesh.CacheFolder);
            ReconstructVersion = CURRENT_RECONSTRUCT;
            SaveDirectory = saveDirectory;
            if (dgrp == null) return;
            Name = obj.ChunkParent.Filename.Replace('.', '_') + "_" + dgrp.ChunkID;
            var config = GetConfig(dgrp, obj);

            bool disableFlip = config.Flags.HasFlag(DGRPRCFlags.DisableFlip);
            var levels = RCSpriteMesher.LevelSteps.Length;
            LodError = new float[levels];
            for (int l = 0; l < levels; l++) LodError[l] = RCSpriteMesher.LevelError(l);

            int totalSpr = 0;
            for (uint rotation = 0; rotation < 4; rotation++)
            {
                if (!UseRotation(config, obj, rotation)) continue;
                var img = dgrp.GetImage(1, 3, rotation);

                int curSpr = 0;
                foreach (var sprite in img.Sprites)
                {
                    if (disableFlip && sprite.Flip)
                    {
                        continue;
                    }

                    // before the texture: uploading it may release the colour
                    var colour = sprite.GetColour();
                    var tex = sprite.GetTexture(gd);

                    if (tex == null)
                    {
                        curSpr++;
                        continue;
                    }
                    var isDynamic = sprite.SpriteID >= obj.DynamicSpriteBaseId && sprite.SpriteID < (obj.DynamicSpriteBaseId + obj.NumDynamicSprites);
                    var dynid = (isDynamic) ? (int)(1 + sprite.SpriteID - obj.DynamicSpriteBaseId) : 0;

                    while (Geoms.Count <= dynid) Geoms.Add(new Dictionary<Texture2D, DGRP3DGeometry>());

                    DGRP3DGeometry geom = null;
                    if (!Geoms[dynid].TryGetValue(tex, out geom))
                    {
                        geom = new DGRP3DGeometry() { Pixel = tex };
                        Geoms[dynid][geom.Pixel] = geom;
                    }
                    geom.PixelDir = (ushort)rotation;
                    geom.PixelSPR = (ushort)(curSpr++);
                    totalSpr++;

                    var depthB = sprite.GetDepth();

                    if (depthB == null) continue;

                    var size = ((TextureInfo)tex.Tag).Size;
                    var input = MakeSpriteInput(config, dgrp, obj, rotation, sprite, size.X, size.Y);
                    input.Depth = depthB;
                    if (colour != null && colour.Length == depthB.Length) input.Colour = colour;

                    QueueWork(() =>
                    {
                        var boundPts = new List<Vector3>();
                        var meshes = RCSpriteMesher.Build(input, boundPts, levels);
                        lock (BoundPts) BoundPts.AddRange(boundPts);

                        AssetStreaming.InStreamUpdate(() =>
                        {
                            if (geom.SVerts == null)
                            {
                                geom.SVerts = new List<DGRP3DVert>();
                                geom.SIndices = new List<int>();
                                geom.LodVerts = new List<List<DGRP3DVert>>();
                                geom.LodIndices = new List<List<int>>();
                                for (int l = 1; l < levels; l++)
                                {
                                    geom.LodVerts.Add(new List<DGRP3DVert>());
                                    geom.LodIndices.Add(new List<int>());
                                }
                            }

                            for (int l = 0; l < levels; l++)
                            {
                                var verts = (l == 0) ? geom.SVerts : geom.LodVerts[l - 1];
                                var inds = (l == 0) ? geom.SIndices : geom.LodIndices[l - 1];
                                var bID = verts.Count;
                                foreach (var id in meshes[l].Indices) inds.Add(id + bID);
                                verts.AddRange(meshes[l].Verts);
                            }

                            lock (this)
                            {
                                if (++CompletedCount == TotalSprites) Complete(gd);
                            }
                        });

                    });
                }
            }
            TotalSprites = totalSpr;

        }

        /// <summary>
        /// Create a DGRPMesh from a .OBJ file.
        /// </summary>
        public DGRP3DMesh(DGRP dgrp, OBJ source, GraphicsDevice gd)
        {
            Bounds = source.Vertices.Count>0?BoundingBox.CreateFromPoints(source.Vertices):new BoundingBox();
            Geoms = new List<Dictionary<Texture2D, DGRP3DGeometry>>();
            if (dgrp == null) return;
            Name = dgrp.ChunkParent.Filename.Replace('.', '_').Replace("spf", "iff") + "_" + dgrp.ChunkID;

            foreach (var obj in source.FacesByObjgroup.OrderBy(x => x.Key))
            {
                if (obj.Key == "_default") continue;
                var split = obj.Key.Split('_');
                if (split[0] == "DEPTH")
                {
                    DepthMask = new DGRP3DGeometry(split, source, obj.Value, dgrp, gd);
                    if (split.Length > 2 && split[2] == "PORTAL")
                    {
                        MaskType = DGRP3DMaskType.Portal;

                        var verts = new List<Vector3>();
                        var objs = source.FacesByObjgroup.Where(x => !x.Key.StartsWith("DEPTH_MASK_PORTAL")).Select(x => x.Value);
                        foreach (var obj2 in objs)
                        {
                            foreach (var tri in obj2)
                            {
                                verts.Add(source.Vertices[tri[0] - 1]);
                            }
                        }
                        
                        Bounds = BoundingBox.CreateFromPoints(verts);
                    }
                    else
                        MaskType = DGRP3DMaskType.Normal;
                }
                else
                {
                    //0: dynsprite id, 1: SPR or custom, 2: rotation, 3: index
                    var id = int.Parse(split[0]);
                    while (Geoms.Count <= id) Geoms.Add(new Dictionary<Texture2D, DGRP3DGeometry>());
                    var dict = Geoms[id];
                    var geom = new DGRP3DGeometry(split, source, obj.Value, dgrp, gd);
                    dict[geom.Pixel] = geom;
                }
            }
        }

        private void Complete(GraphicsDevice gd)
        {
            Bounds = (BoundPts.Count == 0) ? new BoundingBox() : BoundingBox.CreateFromPoints(BoundPts);
            BoundPts = null;
            SaveAsync(this);
            foreach (var g in Geoms)
                foreach (var e in g)
                {
                    e.Value.SComplete(gd);
                }
        }

        public void Save()
        {
            if (SaveDirectory == null) return;
            var dir = Path.Combine(SaveDirectory, Name + ".fsom");
            Directory.CreateDirectory(SaveDirectory);
            using (var stream = File.Open(dir, FileMode.Create))
            {
                using (var memstream = new MemoryStream())
                {
                    Save(memstream);

                    memstream.Position = 0;
                    using (var cstream = new GZipStream(stream, CompressionMode.Compress))
                        memstream.CopyTo(cstream);
                }
            }
        }

        public void Save(Stream stream)
        {
            using (var io = IoWriter.FromStream(stream, ByteOrder.LITTLE_ENDIAN))
            {
                io.WriteCString("FSOm", 4);
                io.WriteInt32(CURRENT_VERSION);
                io.WriteInt32(ReconstructVersion);
                io.WritePascalString(Name);

                io.WriteInt32(Geoms.Count);
                foreach (var g in Geoms)
                {
                    io.WriteInt32(g.Count);
                    foreach (var m in g.Values)
                    {
                        m.Save(io);
                    }
                }

                io.WriteInt32((int)MaskType);
                if (DepthMask != null)
                {
                    DepthMask.Save(io);
                }

                var b = Bounds.Value;
                io.WriteFloat(b.Min.X);
                io.WriteFloat(b.Min.Y);
                io.WriteFloat(b.Min.Z);
                io.WriteFloat(b.Max.X);
                io.WriteFloat(b.Max.Y);
                io.WriteFloat(b.Max.Z);

                // version 4
                var lodCount = LodError?.Length ?? 0;
                io.WriteInt32(lodCount);
                for (int i = 0; i < lodCount; i++) io.WriteFloat(LodError[i]);
            }
        }

        public void SaveOBJ(Stream stream, string filename)
        {
            using (var io = new StreamWriter(stream))
            {
                io.WriteLine("# Generated by the FreeSO FSOm Exporter tool.");
                io.WriteLine("# Meshes can be cleaned up then re-imported via Volcanic.");
                io.WriteLine("# One material per object... Note that material names must follow this format:");
                io.WriteLine("# - '$_SPR_rot#_#': uses the texture from the SPR this DGRP would normally use, ");
                io.WriteLine("#                   at the given rotation and index.");
                io.WriteLine("# - '$_TEX_#': import a custom PNG texture at the given chunk ID. Textures can be ");
                io.WriteLine("#              shared across multiple DGRPs by using the same ID.");
                io.WriteLine("# Replace $ with the dynamic sprite index. 0 means base. (untoggleable)");
                io.WriteLine("# Textures are assumed to have a filename equivalent to their material name, plus png.");


                io.WriteLine("mtllib "+filename+".mtl");
                io.WriteLine("s 1");

                int dyn = 0;
                int indCount = 1;
                foreach (var g in Geoms)
                {
                    foreach (var m in g.Values)
                    {
                        m.SaveOBJ(io, dyn, ref indCount);
                    }
                    dyn++;
                }
            }
        }

        public void SaveMTL(Stream stream, string path)
        {
            using (var io = new StreamWriter(stream))
            {
                io.WriteLine("# Generated by the FreeSO FSOm Exporter tool.");
                io.WriteLine("# Contains material information for exported objects.");
                io.WriteLine("# See the associated .obj file for more information.");

                int dyn = 0;
                foreach (var g in Geoms)
                {
                    foreach (var m in g.Values)
                    {
                        m.SaveMTL(io, dyn, path);
                    }
                    dyn++;
                }
            }
        }

        public void IncrementDataRef()
        {
            foreach (var geom in Geoms)
            {
                foreach (var texGeom in geom.Values)
                {
                    texGeom.IncrementDataRef();
                }
            }
        }

        public void DecrementDataRef()
        {
            foreach (var geom in Geoms)
            {
                foreach (var texGeom in geom.Values)
                {
                    texGeom.DecrementDataRef();
                }
            }
        }


    }

    public enum DGRP3DMaskType
    {
        None = 0,
        Normal = 1,
        Portal = 2
    }
}
