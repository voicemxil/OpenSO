using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using FSO.Files.Formats.IFF.Chunks;
using FSO.LotView.Model;
using FSO.Common.Rendering;
using Microsoft.Xna.Framework.Graphics;
using FSO.Files.RC;
using FSO.LotView.Effects;
using FSO.Common.Utils;

namespace FSO.LotView.Utils
{
    public class DGRPRendererItem 
    {
        public _2DStandaloneSprite Sprite;
        public DGRPSprite DGRPSprite;
    }

    /// <summary>
    /// Used for rendering DGRPs in the world.
    /// </summary>
    public class DGRPRenderer : IDisposable
    {
        protected DGRP DrawGroup;
        protected OBJD Source;
        public Rectangle? Bounding;
        public ulong DynamicSpriteFlags = 0x00000000;
        public ulong DynamicSpriteFlags2 = 0x00000000;
        public ushort DynamicSpriteBaseID;
        public ushort NumDynamicSprites;

        public ushort Room;
        public sbyte Level = 1;
        public short ObjectID;

        //2d cache
        private List<DGRPRendererItem> Items = new List<DGRPRendererItem>();

        //3d cache
        private DGRP3DMesh Mesh;
        // for GPU-instancing batch grouping - objects can only be instanced if they share this mesh reference
        public DGRP3DMesh Mesh3D => Mesh;
        public Matrix World;
        // previous-frame world matrix, for the velocity techniques in RCObject.fx (equals World on first draw)
        public Matrix PreviousWorld;
        /// <summary>Level of detail for the next Draw3D (see MeshLod). 0 = full detail.</summary>
        public int Lod;

        // Hint set by a caller that already knows whether the velocity MRT is bound for a whole batch of
        // Draw3D calls (see WorldEntities.DrawObjectsBatched), so Draw3D doesn't have to call
        // GraphicsDevice.GetRenderTargets() (a fresh array allocation) for every single object. Null means
        // "unknown" - callers that don't set this (lot thumbnail render, 2D platform, subworld direct
        // draws) fall back to the original per-call device query, so their behavior is unchanged.
        public static bool? VelocityHint;

        public DGRPRenderer(DGRP group, OBJD source)
        {
            this.DrawGroup = group;
            this.Source = source;
        }

        /// <summary>
        /// Gets or sets the DGRP used by this DGRPRenderer instance.
        /// </summary>
        public DGRP DGRP
        {
            get
            {
                return DrawGroup;
            }
            set
            {
                DrawGroup = value;
                _TextureDirty = true;
                _Dirty = ComponentRenderMode.Both;
            }
        }

        protected ComponentRenderMode _Dirty = ComponentRenderMode.Both;
        private bool _TextureDirty = true;

        private Direction _Direction;

        /// <summary>
        /// Gets or sets the direction that the DGRP is facing.
        /// </summary>
        public Direction Direction
        {
            get{
                return _Direction;
            }
            set{
                _Direction = value;
                _TextureDirty = true;
                _Dirty = ComponentRenderMode.Both;
            }
        }

        private Vector3 _Position;
        public Vector3 Position
        {
            get
            {
                return _Position;
            }
            set
            {
                if (_Position != value) _Dirty = ComponentRenderMode.Both;
                _Position = value;
            }
        }

        private float RadianDirection
        {
            get
            {
                switch (_Direction)
                {
                    case Direction.NORTH:
                        return 0;
                    case Direction.EAST:
                        return (float)Math.PI / 2;
                    case Direction.SOUTH:
                        return (float)Math.PI;
                    case Direction.WEST:
                        return (float)Math.PI * 1.5f;
                    default:
                        return 0;
                }
            }
        }

        public bool CanHaveBounds => DGRP != null && Mesh != null && Mesh.Geoms.Count > 0;

        public void InvalidateRotation()
        {
            _TextureDirty = true;
            _Dirty = ComponentRenderMode.Both;
        }

        public void InvalidateZoom()
        {
            _TextureDirty = true;
            _Dirty = ComponentRenderMode.Both;
        }

        public void InvalidateScroll()
        {
            //_Dirty = true;
        }

        public BoundingBox? GetBounds()
        {
            if (_Dirty.IsSet(ComponentRenderMode._3D) && DrawGroup != null)
            {
                Mesh = Content.Content.Get().RCMeshes.Get(DrawGroup, Source);
                _Dirty &= ~ComponentRenderMode._3D;
            }
            return Mesh?.Bounds;
        }

        public bool HasCollisionMesh => Mesh?.HasCollisionMesh ?? false;

        public float? IntersectsRay(Ray ray, float tolerance) => Mesh?.IntersectsRay(ray, tolerance);

        public virtual void ValidateSprite(WorldState world)
        {
            if (DrawGroup == null) return;
            if (_Dirty.IsSet(ComponentRenderMode._2D))
            {
                if (_TextureDirty)
                {
                    Dispose();
                    Items.Clear();
                    var direction = (uint)_Direction;

                    /** Compute the direction **/
                    var image = DrawGroup.GetImage(direction, (uint)world.Zoom, (uint)world.Rotation);
                    int maxX = int.MinValue, maxY = int.MinValue;
                    int minX = int.MaxValue, minY = int.MaxValue;
                    if (image != null)
                    {
                        foreach (var dgrpSprite in image.Sprites)
                        {
                            if (dgrpSprite == null) continue;
                            var texture = world._2D.GetWorldTexture(dgrpSprite);
                            if (texture.Pixel == null) { continue; }

                            var isDynamic = dgrpSprite.SpriteID >= DynamicSpriteBaseID && dgrpSprite.SpriteID < (DynamicSpriteBaseID + NumDynamicSprites);
                            if (isDynamic)
                            {
                                var dynamicIndex = (ushort)(dgrpSprite.SpriteID - DynamicSpriteBaseID);
                                
                                var isVisible = (dynamicIndex > 63) ? ((DynamicSpriteFlags2 & ((ulong)0x1 << (dynamicIndex-64))) > 0):
                                    ((DynamicSpriteFlags & ((ulong)0x1 << dynamicIndex)) > 0);
                                if (!isVisible)
                                {
                                    continue;
                                }
                            }
                            var sprite = new _2DStandaloneSprite(); //do not use sprite pool for DGRP, since we can reliably remember our own sprites.
                            sprite.Pixel = texture.Pixel;
                            sprite.Depth = texture.ZBuffer;
                            if (texture.ZBuffer != null)
                            {
                                sprite.RenderMode = _2DBatchRenderMode.Z_BUFFER;
                                sprite.WorldPosition = dgrpSprite.ObjectOffset;
                            }
                            else
                            {
                                sprite.RenderMode = _2DBatchRenderMode.NO_DEPTH;
                            }

                            var pt = ((TextureInfo)sprite.Pixel.Tag).Size;
                            sprite.SrcRect = new Rectangle(0, 0, pt.X, pt.Y);
                            sprite.DestRect = new Rectangle(0, 0, pt.X, pt.Y);
                            sprite.FlipHorizontally = dgrpSprite.Flip;
                            sprite.ObjectID = ObjectID;

                            Items.Add(new DGRPRendererItem { Sprite = sprite, DGRPSprite = dgrpSprite });

                            var pxX = (world.WorldSpace.CadgeWidth / 2.0f) + dgrpSprite.SpriteOffset.X;
                            var pxY = (world.WorldSpace.CadgeBaseLine - sprite.DestRect.Height) + dgrpSprite.SpriteOffset.Y;

                            if (dgrpSprite.ObjectOffset != Vector3.Zero) { }
                            var centerRelative = dgrpSprite.ObjectOffset * new Vector3(1f / 16f, 1f / 16f, 1f / 5f);
                            centerRelative = Vector3.Transform(centerRelative, Matrix.CreateRotationZ(RadianDirection));

                            var pxOff = world.WorldSpace.GetScreenFromTile(centerRelative);

                            sprite.DestRect.X = (int)(pxX + pxOff.X);
                            sprite.DestRect.Y = (int)(pxY + pxOff.Y);

                            if (sprite.DestRect.X < minX) minX = sprite.DestRect.X;
                            if (sprite.DestRect.Y < minY) minY = sprite.DestRect.Y;
                            if (sprite.DestRect.X + sprite.Pixel.Width > maxX) maxX = sprite.DestRect.X + sprite.Pixel.Width;
                            if (sprite.DestRect.Y + sprite.Pixel.Height > maxY) maxY = sprite.DestRect.Y + sprite.Pixel.Height;

                            sprite.WorldPosition = centerRelative * 3f;
                            var y = sprite.WorldPosition.Z;
                            sprite.WorldPosition.Z = sprite.WorldPosition.Y;
                            sprite.WorldPosition.Y = y;
                            sprite.Room = ((dgrpSprite.Flags & DGRPSpriteFlags.Luminous) > 0 && Room != 65534 && Room != 65533) ? (ushort)65535 : Room;
                            sprite.Floor = Level;
                        }
                    }

                    _TextureDirty = false;
                    Bounding = new Rectangle(minX, minY, maxX - minX, maxY - minY);
                }

                Rectangle? bounding = null;
                foreach (var item in Items) {
                    item.Sprite.AbsoluteDestRect = item.Sprite.DestRect;
                    item.Sprite.AbsoluteDestRect.Offset(world.WorldSpace.GetScreenFromTile(_Position));
                    if (bounding == null) bounding = item.Sprite.AbsoluteDestRect;
                    else bounding = Rectangle.Union(bounding.Value, item.Sprite.AbsoluteDestRect);
                    item.Sprite.AbsoluteWorldPosition = item.Sprite.WorldPosition + WorldSpace.GetWorldFromTile(_Position);
                    item.Sprite.PrepareVertices(world.Device);
                }
                Bounding = bounding ?? new Rectangle();

                _Dirty &= ~ComponentRenderMode._2D;
            }
        }

        public virtual void Draw(WorldState world)
        {
            ValidateSprite(world);

            foreach (var item in Items)
            {
                world._2D.Draw(item.Sprite);
            }
        }

        public virtual void DrawImmediate(WorldState world)
        {
            ValidateSprite(world);

            foreach (var item in Items)
            {
                world._2D.DrawImmediate(item.Sprite);
            }
        }

        // loads (if necessary) and returns the shared 3D mesh without drawing it
        public DGRP3DMesh EnsureMesh3D()
        {
            if (_Dirty.IsSet(ComponentRenderMode._3D) || Mesh == null)
            {
                Mesh = Content.Content.Get().RCMeshes.Get(DrawGroup, Source);
                _Dirty &= ~ComponentRenderMode._3D;
            }
            return Mesh;
        }

        public void Draw3D(WorldState world)
        {
            if (DrawGroup == null) return;
            EnsureMesh3D();
            if (FSO.Common.Utils.GfxStats.Enabled)
            {
                long before = world.Device.Metrics.PrimitiveCount;
                Draw3DCore(world);
                long tris = world.Device.Metrics.PrimitiveCount - before;
                FSO.Common.Utils.GfxStats.MeshTris((Mesh?.Name ?? Source?.ChunkLabel) + "@" + Lod, tris, 1);
                FSO.Common.Utils.GfxStats.Lod(Lod, 1, tris);
                return;
            }
            Draw3DCore(world);
        }

        private void Draw3DCore(WorldState world)
        {

            //immedately draw the mesh.
            var device = world.Device;
            var effect = WorldContent.RCObject;

            effect.World = World;
            effect.PreviousWorld = PreviousWorld;
            effect.Level = (float)(Level - 0.999f);
            var advDir = WorldConfig.Current.Directional && WorldConfig.Current.AdvancedLighting;
            // Pick the velocity-writing draw technique when MRT1 is bound (the caller in WorldEntities.Draw
            // sets this up around the object loop). DGRPRenderer flips between several techniques mid-draw
            // (DepthClear, Disabled, Draw) so this needs to be the value used wherever the *visible* color
            // pass goes — DepthClear / Disabled stays on their dedicated techniques (no velocity for those).
            // Guard on an actually-bound MRT (>1 target), not just an allocated velocity target: single-target
            // passes like the lot-thumbnail render (WorldPlatform3D.GetLotThumb) bind only their own target,
            // and writing the velocity/normal outputs into unbound slots corrupts the visible color (black bg
            // + noise) on level_9_3. The normal scene pass always has the MRT bound, so it's unaffected.
            // Use VelocityHint when the caller has provided one (avoids a GetRenderTargets() alloc per
            // object in the hot batched-draw loop); otherwise fall back to querying the device directly.
            var drawTech = FSO.Common.Utils.PPXDepthEngine.InPrepass
                ? RCObjectTechniques.Prepass
                : RCObjectTechniques.Draw;

            if (Mesh.DepthMask != null)
            {
                var geom = Mesh.DepthMask;
                //depth mask for drawing into a surface or wall
                if (geom.Verts != null)
                {
                    effect.SetTechnique(RCObjectTechniques.DepthClear);
                    effect.CurrentTechnique.Passes[0].Apply();

                    device.DepthStencilState = DepthClear1;
                    device.Indices = geom.Indices;
                    device.SetVertexBuffer(geom.Verts);

                    device.BlendState = NoColor;
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount);

                    device.DepthStencilState = (Mesh.MaskType == DGRP3DMaskType.Portal) ? DepthClear2Strict : DepthClear2;
                    effect.CurrentTechnique.Passes[1].Apply();
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount);

                    device.DepthStencilState = DepthStencilState.Default;
                    device.BlendState = BlendState.NonPremultiplied;
                    effect.SetTechnique(drawTech);
                }
            }

            if (Room == 65533)
            {
                effect.SetTechnique(drawTech == RCObjectTechniques.Prepass ? RCObjectTechniques.PrepassDisabled : RCObjectTechniques.DisabledDraw);
            }

            int i = 0;
            foreach (var spr in Mesh.Geoms)
            {
                if (i == 0 || (((i - 1) > 63) ? ((DynamicSpriteFlags2 & ((ulong)0x1 << ((i - 1) - 64))) > 0) :
                    ((DynamicSpriteFlags & ((ulong)0x1 << (i - 1))) > 0)) || (Mesh.MaskType == DGRP3DMaskType.Portal && i == Mesh.Geoms.Count - 1))
                {
                    foreach (var geom in spr.Values)
                    {
                        if (geom.PrimCount == 0) continue;
                        if (Mesh.MaskType == DGRP3DMaskType.Portal && i == Mesh.Geoms.Count - 1)
                            device.DepthStencilState = Portal;
                        effect.MeshTex = geom.Pixel;
                        var info = geom.Pixel?.Tag as TextureInfo;
                        effect.UVScale = info?.UVScale ?? Vector2.One;
                        var pass = effect.CurrentTechnique.Passes[(advDir && Room < 65533) ? 1 : 0];
                        pass.Apply();
                        if (geom.Rendered)
                        {
                            device.Indices = geom.Indices;
                            device.SetVertexBuffer(geom.Verts);

                            geom.GetLod(Lod, out var start, out var prims);
                            if (prims > 0) device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, start, prims);
                        }
                        if (Mesh.MaskType == DGRP3DMaskType.Portal && i == Mesh.Geoms.Count - 1)
                            device.DepthStencilState = DepthStencilState.Default;
                    }
                }
                i++;
            }

            if (Mesh.MaskType == DGRP3DMaskType.Portal)
            {
                var geom = Mesh.DepthMask;
                //clear the stencil, so it doesn't interfere with future portals.
                if (geom.Verts != null)
                {
                    effect.SetTechnique(RCObjectTechniques.DepthClear);
                    effect.CurrentTechnique.Passes[1].Apply();

                    device.DepthStencilState = StencilClearOnly;
                    device.Indices = geom.Indices;
                    device.SetVertexBuffer(geom.Verts);

                    device.BlendState = NoColor;
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount);
                    device.BlendState = BlendState.NonPremultiplied;
                }
                device.DepthStencilState = DepthStencilState.Default;
                effect.SetTechnique(drawTech);
            }
            if (Room == 65533) effect.SetTechnique(drawTech);
        }

        // reused across batches/frames; grown to the largest batch seen
        private static DynamicVertexBuffer InstanceVB;
        private static DynamicVertexBuffer InstanceVBVelocity;
        private static RCInstanceData[] InstanceScratch = new RCInstanceData[0];
        private static RCInstanceDataVelocity[] InstanceScratchVelocity = new RCInstanceDataVelocity[0];
        private static VertexBuffer BatchVB;

        /// <summary>
        /// Uploads the instance data of every group in a batch at once (one buffer orphan per batch rather
        /// than per group); each DrawInstanced then reads its own range at instanceOffset.
        /// prevWorlds non-null selects the velocity layout (prepass).
        /// </summary>
        public static void UploadInstances(GraphicsDevice device, Matrix[] worlds, Matrix[] prevWorlds, int count)
        {
            if (count == 0) return;
            if (prevWorlds != null)
            {
                if (InstanceScratchVelocity.Length < count) InstanceScratchVelocity = new RCInstanceDataVelocity[count];
                for (int n = 0; n < count; n++)
                    InstanceScratchVelocity[n] = RCInstanceDataVelocity.FromMatrices(ref worlds[n], ref prevWorlds[n]);
                if (InstanceVBVelocity == null || InstanceVBVelocity.VertexCount < count)
                {
                    InstanceVBVelocity?.Dispose();
                    InstanceVBVelocity = new DynamicVertexBuffer(device, RCInstanceDataVelocity.VertexDeclaration,
                        Math.Max(count * 2, 256), BufferUsage.WriteOnly);
                }
                InstanceVBVelocity.SetData(InstanceScratchVelocity, 0, count, SetDataOptions.Discard);
                BatchVB = InstanceVBVelocity;
            }
            else
            {
                if (InstanceScratch.Length < count) InstanceScratch = new RCInstanceData[count];
                for (int n = 0; n < count; n++)
                    InstanceScratch[n] = RCInstanceData.FromMatrix(ref worlds[n]);
                if (InstanceVB == null || InstanceVB.VertexCount < count)
                {
                    InstanceVB?.Dispose();
                    InstanceVB = new DynamicVertexBuffer(device, RCInstanceData.VertexDeclaration,
                        Math.Max(count * 2, 256), BufferUsage.WriteOnly);
                }
                InstanceVB.SetData(InstanceScratch, 0, count, SetDataOptions.Discard);
                BatchVB = InstanceVB;
            }
        }

        /// <summary>
        /// Draws every geom of a shared DGRP mesh once via hardware instancing, at one level of detail, for
        /// a group of objects sharing the mesh + dynamic sprite flags + level of detail (grouping decided
        /// in WorldEntities). Instance data is the range [instanceOffset, instanceOffset + count) of the
        /// last UploadInstances. Room==65533 ("disabled") objects must not be routed here - no instanced
        /// equivalent.
        /// </summary>
        public static void DrawInstanced(WorldState world, DGRP3DMesh mesh, ulong dynamicSpriteFlags,
            ulong dynamicSpriteFlags2, sbyte level, int lod, bool useVelocity, int instanceOffset, int count)
        {
            if (count == 0 || BatchVB == null) return;
            if (FSO.Common.Utils.GfxStats.Enabled)
            {
                long before = world.Device.Metrics.PrimitiveCount;
                DrawInstancedCore(world, mesh, dynamicSpriteFlags, dynamicSpriteFlags2, level, lod, useVelocity, instanceOffset, count);
                long tris = world.Device.Metrics.PrimitiveCount - before;
                FSO.Common.Utils.GfxStats.MeshTris(mesh?.Name + "@" + lod, tris, count);
                FSO.Common.Utils.GfxStats.Lod(lod, count, tris);
                FSO.Common.Utils.GfxStats.Instanced(count);
                return;
            }
            DrawInstancedCore(world, mesh, dynamicSpriteFlags, dynamicSpriteFlags2, level, lod, useVelocity, instanceOffset, count);
        }

        private static void DrawInstancedCore(WorldState world, DGRP3DMesh mesh, ulong dynamicSpriteFlags,
            ulong dynamicSpriteFlags2, sbyte level, int lod, bool useVelocity, int instanceOffset, int count)
        {
            var device = world.Device;
            var effect = WorldContent.RCObject;

            effect.Level = (float)(level - 0.999f);
            var advDir = WorldConfig.Current.Directional && WorldConfig.Current.AdvancedLighting;
            var drawTech = useVelocity ? RCObjectTechniques.PrepassInstanced : RCObjectTechniques.DrawInstanced;
            var instanceVB = BatchVB;

            // nothing else selects the instanced techniques - set unconditionally up front
            effect.SetTechnique(drawTech);

            if (mesh.DepthMask != null)
            {
                var geom = mesh.DepthMask;
                if (geom.Verts != null)
                {
                    effect.SetTechnique(RCObjectTechniques.DepthClear);
                    device.SetVertexBuffers(new VertexBufferBinding(geom.Verts, 0, 0), new VertexBufferBinding(instanceVB, instanceOffset, 1));
                    device.Indices = geom.Indices;

                    device.DepthStencilState = DepthClear1;
                    effect.CurrentTechnique.Passes[0].Apply();
                    device.BlendState = NoColor;
                    device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount, count);

                    device.DepthStencilState = (mesh.MaskType == DGRP3DMaskType.Portal) ? DepthClear2Strict : DepthClear2;
                    effect.CurrentTechnique.Passes[1].Apply();
                    device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount, count);

                    device.DepthStencilState = DepthStencilState.Default;
                    device.BlendState = BlendState.NonPremultiplied;
                    effect.SetTechnique(drawTech);
                }
            }

            int i = 0;
            foreach (var spr in mesh.Geoms)
            {
                if (i == 0 || (((i - 1) > 63) ? ((dynamicSpriteFlags2 & ((ulong)0x1 << ((i - 1) - 64))) > 0) :
                    ((dynamicSpriteFlags & ((ulong)0x1 << (i - 1))) > 0)) || (mesh.MaskType == DGRP3DMaskType.Portal && i == mesh.Geoms.Count - 1))
                {
                    foreach (var geom in spr.Values)
                    {
                        if (geom.PrimCount == 0 || !geom.Rendered) continue;
                        if (mesh.MaskType == DGRP3DMaskType.Portal && i == mesh.Geoms.Count - 1)
                            device.DepthStencilState = Portal;
                        effect.MeshTex = geom.Pixel;
                        var info = geom.Pixel?.Tag as TextureInfo;
                        effect.UVScale = info?.UVScale ?? Vector2.One;
                        var pass = effect.CurrentTechnique.Passes[advDir ? 1 : 0]; // Room < 65533 always true here
                        pass.Apply();

                        device.SetVertexBuffers(new VertexBufferBinding(geom.Verts, 0, 0), new VertexBufferBinding(instanceVB, instanceOffset, 1));
                        device.Indices = geom.Indices;
                        geom.GetLod(lod, out var start, out var prims);
                        if (prims > 0) device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, start, prims, count);

                        if (mesh.MaskType == DGRP3DMaskType.Portal && i == mesh.Geoms.Count - 1)
                            device.DepthStencilState = DepthStencilState.Default;
                    }
                }
                i++;
            }

            if (mesh.MaskType == DGRP3DMaskType.Portal)
            {
                var geom = mesh.DepthMask;
                if (geom.Verts != null)
                {
                    effect.SetTechnique(RCObjectTechniques.DepthClear);
                    device.SetVertexBuffers(new VertexBufferBinding(geom.Verts, 0, 0), new VertexBufferBinding(instanceVB, instanceOffset, 1));
                    device.Indices = geom.Indices;
                    effect.CurrentTechnique.Passes[1].Apply();

                    device.DepthStencilState = StencilClearOnly;
                    device.BlendState = NoColor;
                    device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount, count);
                    device.BlendState = BlendState.NonPremultiplied;
                }
                device.DepthStencilState = DepthStencilState.Default;
                effect.SetTechnique(drawTech);
            }

            // restore the plain technique: the instanced VS needs the stream-1 instance buffer, and the
            // next non-batched Draw3D binds only stream 0
            effect.SetTechnique(useVelocity ? RCObjectTechniques.Prepass : RCObjectTechniques.Draw);
        }

        public void DrawLMap(GraphicsDevice device, sbyte level, float yOff)
        {
            if (DrawGroup == null) return;
            EnsureMesh3D();

            if (Mesh.MaskType == DGRP3DMaskType.Portal) return;
            //immedately draw the mesh.
            var effect = WorldContent.RCObject;

            var mat = World;
            mat.M42 = (((Level - level) - 1) * 2.95f + yOff) * 3; //set y translation to 0
            effect.World = mat;

            int i = 0;
            foreach (var spr in Mesh.Geoms)
            {
                if (i == 0 || (((i - 1) > 63) ? ((DynamicSpriteFlags2 & ((ulong)0x1 << ((i - 1) - 64))) > 0) :
                    ((DynamicSpriteFlags & ((ulong)0x1 << (i - 1))) > 0)))
                {
                    foreach (var geom in spr.Values)
                    {
                        if (geom.PrimCount == 0) continue;
                        foreach (var pass in effect.CurrentTechnique.Passes)
                        {
                            pass.Apply();
                            if (!geom.Rendered) continue;
                            device.Indices = geom.Indices;
                            device.SetVertexBuffer(geom.Verts);

                            device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, geom.PrimCount);
                        }
                    }
                }
                i++;
            }
        }

        public virtual void Preload(WorldState world, ComponentRenderMode mode)
        {
            if (mode.IsSet(ComponentRenderMode._2D) && world.CameraMode != CameraRenderMode._3D)
                ValidateSprite(world);

            if (mode.IsSet(ComponentRenderMode._3D) || world.CameraMode != CameraRenderMode._2D || WorldConfig.Current.UltraLighting)
            {
                EnsureMesh3D();
            }
        }

        public void Dispose()
        {
            foreach (var item in Items)
            {
                item.Sprite.Dispose();
            }
        }

        #region 3D GPU States

        //depth clear mask
        //how it works:
        //pass 1: draw mask to stencil 1 with normal depth rules. no depth write.
        //pass 2: draw mask where stencil 1 exists with max far depth. depth write override, stencil clear.
        //pass 3: draw object normally

        public static DepthStencilState DepthClear1 = new DepthStencilState()
        {
            StencilEnable = true,
            StencilFunction = CompareFunction.Always,

            TwoSidedStencilMode = true,

            CounterClockwiseStencilFail = StencilOperation.Keep,
            CounterClockwiseStencilPass = StencilOperation.Replace,
            CounterClockwiseStencilDepthBufferFail = StencilOperation.Keep,

            StencilDepthBufferFail = StencilOperation.Keep,
            StencilPass = StencilOperation.Zero,
            StencilFail = StencilOperation.Keep,

            ReferenceStencil = 1,
            DepthBufferWriteEnable = true
        };

        public static DepthStencilState DepthClear2 = new DepthStencilState()
        {
            StencilEnable = true,
            StencilFunction = CompareFunction.Equal,
            StencilFail = StencilOperation.Keep,
            StencilPass = StencilOperation.Zero,
            StencilDepthBufferFail = StencilOperation.Zero,
            ReferenceStencil = 1,
            DepthBufferWriteEnable = true,
            DepthBufferFunction = CompareFunction.Always
        };

        public static DepthStencilState DepthClear2Strict = new DepthStencilState()
        {
            StencilEnable = true,
            StencilFunction = CompareFunction.Equal,
            StencilFail = StencilOperation.Keep,
            StencilPass = StencilOperation.Keep,
            StencilDepthBufferFail = StencilOperation.Keep,
            ReferenceStencil = 1,
            DepthBufferWriteEnable = true,
            DepthBufferFunction = CompareFunction.Always
        };


        public static DepthStencilState Portal = new DepthStencilState()
        {
            StencilEnable = true,
            StencilFunction = CompareFunction.Equal,
            StencilFail = StencilOperation.Keep,
            StencilPass = StencilOperation.Keep,
            StencilDepthBufferFail = StencilOperation.Keep,
            ReferenceStencil = 1,
            DepthBufferWriteEnable = true,
        };

        public static DepthStencilState StencilClearOnly = new DepthStencilState()
        {
            StencilEnable = true,
            StencilFunction = CompareFunction.Equal,
            StencilFail = StencilOperation.Keep,
            StencilPass = StencilOperation.Zero,
            StencilDepthBufferFail = StencilOperation.Keep,
            ReferenceStencil = 1,
            DepthBufferWriteEnable = false,
            DepthBufferFunction = CompareFunction.Always
        };

        public static BlendState NoColor = new BlendState()
        {
            ColorWriteChannels = ColorWriteChannels.None
        };

        #endregion
    }
}
