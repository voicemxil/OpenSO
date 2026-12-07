using FSO.Files.RC;
using FSO.LotView.Components;
using FSO.LotView.Effects;
using FSO.LotView.Model;
using FSO.LotView.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.LotView
{
    /// <summary>
    /// Draws entities in the world. Drawn after all architecture, before semitransparent architecture and particles.
    /// 
    /// - Objects
    ///   - STATIC: a list of objects that have not changed in a while. drawn to
    ///   - DYNAMIC: a list of objects that have changed recently. Drawn on top of the static buffer
    ///   - 3D: There are no dynamic and static layers in this mode - everything on camera is drawn every frame.
    /// - Avatars
    ///   - 2D: Drawn before all objects. Semitransparent avatars (ghosts) are drawn after all objects.
    ///   - 3D: Z-sorted with objects.
    /// - Particles:
    ///   - 2D: Drawn with the object in dynamic layer.
    ///   - 3D: Drawn somehow
    /// 
    /// (part of lotview 2.0)
    /// </summary>
    public class WorldEntities
    {
        public bool UseStaticBuffer;
        public Blueprint Blueprint;

        //2d rendering mode
        private List<_2DDrawBuffer> StaticObjectsCache = new List<_2DDrawBuffer>();

        public WorldEntities(Blueprint blueprint)
        {
            Blueprint = blueprint;
        }

        private void ClearDrawBuffer(List<_2DDrawBuffer> buf)
        {
            foreach (var b in buf) b.Dispose();
            buf.Clear();
        }

        public void StaticDraw(GraphicsDevice gd, WorldState state, Vector2 pxOffset)
        {
            var changes = Blueprint.Changes;
            //state.PrepareLighting();
            state.PrepareCulling(pxOffset);

            var effect = WorldContent.RCObject;
            gd.BlendState = BlendState.NonPremultiplied;
            effect.ViewProjection = state.ViewProjection;
            effect.JitterNDC = state.TAAJitter; // un-jitter the velocity pass (0 when TAA off)
            effect.MipBias = FSO.Common.Utils.PPXDepthEngine.TAAMipBiasObjects; // sharper texture mips under TAA at scale<1
            // PreviousViewProjection is captured before subworld ModelTranslation is applied -
            // fold it in so static subworld geometry gets pure camera-motion velocity
            var prevVP = state.PreviousViewProjection;
            if (state.Cameras.ModelTranslation.HasValue)
                prevVP = Matrix.CreateTranslation(-state.Cameras.ModelTranslation.Value) * prevVP;
            effect.PreviousViewProjection = prevVP;

            // in 3D StaticDraw renders live (including subworld objects), so the prepass covers it too
            bool useVelocity = FSO.Common.Utils.PPXDepthEngine.InPrepass;
            effect.SetTechnique(useVelocity ? RCObjectTechniques.Prepass : RCObjectTechniques.Draw);

            DrawObjBuf(gd, state, pxOffset, useVelocity);
            //if (false)
            //{
                //foreach (var sub in Blueprint.SubWorlds) sub.SubDraw(gd, state, (pxOffsetSub) => sub.Entities.StaticDraw(gd, state, pxOffsetSub));
            //}
        }

        public void DrawAvatars(GraphicsDevice gd, WorldState state)
        {
            gd.DepthStencilState = DepthStencilState.Default;
            gd.BlendState = BlendState.AlphaBlend;
            gd.RasterizerState = RasterizerState.CullCounterClockwise;

            var advDir = (WorldConfig.Current.Directional && WorldConfig.Current.AdvancedLighting);
            var pass = advDir ? 5 : WorldConfig.Current.PassOffset * 2;

            var effect = WorldContent.AvatarEffect;

            // The prepass techniques use a pre-combined ViewProjection.
            bool useVelocity = FSO.Common.Utils.PPXDepthEngine.InPrepass;
            if (useVelocity)
            {
                // mirror the colour pass's lighting choice: the lightmap-sampling techniques are only
                // valid with Advanced Lighting on
                var velTech = !WorldConfig.Current.AdvancedLighting ? "PrepassFlat" : (advDir ? "PrepassDirection" : "Prepass");
                effect.CurrentTechnique = effect.Techniques[velTech];
                effect.Parameters["ViewProjection"]?.SetValue(state.View * state.Projection);
                // fold subworld ModelTranslation into the prev VP (see StaticDraw)
                var prevVP = state.PreviousViewProjection;
                if (state.Cameras.ModelTranslation.HasValue)
                    prevVP = Matrix.CreateTranslation(-state.Cameras.ModelTranslation.Value) * prevVP;
                effect.Parameters["PreviousViewProjection"]?.SetValue(prevVP);
                effect.Parameters["JitterNDC"]?.SetValue(state.TAAJitter); // un-jitter the velocity pass
            }
            else
            {
                effect.CurrentTechnique = WorldContent.AvatarEffect.Techniques[pass];
            }

            effect.Parameters["View"].SetValue(state.View);
            effect.Parameters["Projection"].SetValue(state.Projection);
            // sharper mips under TAA, on the colour pass as well as the prepass (0 otherwise)
            effect.Parameters["MipBias"]?.SetValue(FSO.Common.Utils.PPXDepthEngine.TAAMipBias);

            var _2d = state._2D;
            var pxOffset = -state.WorldSpace.GetScreenOffset();
            var tileOffset = state.CenterTile;

            _2d.SetScroll(pxOffset);
            _2d.OffsetPixel(new Vector2());
            _2d.OffsetTile(new Vector3());
            _2d.PrepareImmediate(Effects.WorldBatchTechniques.drawZSpriteDepthChannel);

            foreach (var avatar in Blueprint.Avatars)
            {
                if (avatar.Level <= state.Level) avatar.Draw(gd, state);
            }

            gd.RasterizerState = RasterizerState.CullNone;
        }

        public void DrawAvatarTransparency(GraphicsDevice gd, WorldState state)
        {
            if (!state.Cameras.Safe2D)
            {
                foreach (var avatar in Blueprint.Avatars)
                {
                    if (avatar.Level <= state.Level && avatar.VisibleToLocalPlayer(state)) avatar.DrawHeadline3D(gd, state);
                }
            }
        }

        public void Draw(GraphicsDevice gd, WorldState state)
        {
            var changes = Blueprint.Changes;
            var _2d = state._2D;

            BlendState blend = state.CameraMode == CameraRenderMode._2D ? BlendState.AlphaBlend : BlendState.NonPremultiplied;

            var effect = WorldContent.RCObject;
            gd.BlendState = blend;
            effect.ViewProjection = state.ViewProjection;
            effect.JitterNDC = state.TAAJitter; // un-jitter the velocity pass (0 when TAA off)
            effect.MipBias = FSO.Common.Utils.PPXDepthEngine.TAAMipBiasObjects; // sharper texture mips under TAA at scale<1
            // subworld ModelTranslation fix - see TerrainComponent.Draw
            var prevVP = state.PreviousViewProjection;
            if (state.Cameras.ModelTranslation.HasValue)
                prevVP = Matrix.CreateTranslation(-state.Cameras.ModelTranslation.Value) * prevVP;
            effect.PreviousViewProjection = prevVP;
            gd.RasterizerState = RasterizerState.CullNone;

            bool useVelocity = FSO.Common.Utils.PPXDepthEngine.InPrepass;
            effect.SetTechnique(useVelocity ? RCObjectTechniques.Prepass : RCObjectTechniques.Draw);

            //Draw dynamic objects.
            
            _2d.OffsetPixel(new Vector2());
            _2d.OffsetTile(new Vector3());
            _2d.PrepareImmediate(Effects.WorldBatchTechniques.drawZSpriteDepthChannel);

            //if we're not using static, draw all the objects here instead
            //TODO: in-place re-order the dynamic objects list to shorten sort time? might not matter for lists this short, and would make it harder to use a hashset
            IEnumerable<ObjectComponent> dyn;
            if (changes.DrawImmediate) dyn = Blueprint.Objects;
            else dyn = changes.DynamicObjects;

            gd.BlendState = blend;
            dyn = dyn.Where(x => (x.Level <= state.Level) && x.DoDraw(state));
            if (state.CameraMode == CameraRenderMode._3D) //only use for full 3d - the draw order for 2d rotation is a completely different coordinate space.
            {
                foreach (var obj in dyn) obj.UpdateDrawOrder(state);
            }
            dyn = dyn.OrderBy(x => x.DrawOrder);

            gd.BlendState = blend;
            //reuse a scratch list instead of ToList()'ing a fresh one every frame (same pattern as
            //the InstanceScratch buffers below).
            _DynamicDrawScratch.Clear();
            _DynamicDrawScratch.AddRange(dyn);
            DrawObjectsBatched(gd, state, _DynamicDrawScratch, useVelocity);

            _2d.EndImmediate();

            // particles and debug lines write colour only
            if (useVelocity) return;

            //object particles are always dynamic
            if (!state.TransitioningToCity)
            {
                foreach (var op in Blueprint.ObjectParticles)
                {
                    if (op.Level <= state.Level && op.Owner.Visible && (op.Owner.Position.X > -2043 || op.Owner.Position.Y > -2043))
                        op.Draw(gd, state);
                }

                foreach (var p in Blueprint.Particles)
                {
                    p.Draw(gd, state);
                }
            }

            foreach (DebugLinesComponent debug in Blueprint.DebugLines)
            {
                debug.Draw(gd, state);
            }

            //foreach (var sub in Blueprint.SubWorlds) sub.SubDraw(gd, state, (pxOffsetSub) => sub.Entities.StaticDraw(gd, state, pxOffsetSub));
        }

        private void DrawObjBuf(GraphicsDevice gd, WorldState state, Vector2 pxOffset, bool useVelocity)
        {
            var _2d = state._2D;

            //foreach (var sub in Blueprint.SubWorlds) sub.DrawObjects(gd, state);

            if (state.CameraMode == CameraRenderMode._2D)
            {
                _2d.SetScroll(pxOffset);
                _2d.OffsetPixel(new Vector2());
                _2d.OffsetTile(new Vector3());
                _2d.PrepareImmediate(Effects.WorldBatchTechniques.drawZSpriteDepthChannel);
            }
            
            var size = new Vector2(state._2D.LastWidth, state._2D.LastHeight);
            var mainBd = state.WorldSpace.GetScreenFromTile(state.CenterTile);
            var diff = pxOffset - mainBd;
            state.WorldRectangle = new Rectangle((pxOffset).ToPoint(), size.ToPoint());
            state.PrepareCulling(pxOffset);

            IEnumerable<ObjectComponent> staticObj;
            if (Blueprint.Changes.Subworld) staticObj = Blueprint.Objects;
            else staticObj = Blueprint.Changes.StaticObjects;
            staticObj = staticObj.Where(x => (x.Level <= state.Level) && x.DoDraw(state)).OrderBy(x => x.DrawOrder);

            //reuse a scratch list instead of ToList()'ing a fresh one every frame.
            _StaticDrawScratch.Clear();
            _StaticDrawScratch.AddRange(staticObj);
            DrawObjectsBatched(gd, state, _StaticDrawScratch, useVelocity);

            _2d.EndImmediate();
        }

        // GPU instancing: batch identical objects (same DGRP mesh + sprite flags + floor + level of detail)
        // into single instanced draws (see DGRPRenderer.DrawInstanced, ObjectComponent.CanInstance).
        // Grouping only reorders instances of the same mesh+state relative to each other; everything else
        // draws as before.

        private const int InstanceBatchMinSize = 2;

        private readonly struct InstanceKey : IEquatable<InstanceKey>
        {
            public readonly DGRP3DMesh Mesh;
            public readonly ulong Flags;
            public readonly ulong Flags2;
            public readonly sbyte Level;
            public readonly int Lod;

            public InstanceKey(DGRP3DMesh mesh, ulong flags, ulong flags2, sbyte level, int lod)
            {
                Mesh = mesh;
                Flags = flags;
                Flags2 = flags2;
                Level = level;
                Lod = lod;
            }

            public bool Equals(InstanceKey other) =>
                Mesh == other.Mesh && Flags == other.Flags && Flags2 == other.Flags2 && Level == other.Level && Lod == other.Lod;
            public override bool Equals(object obj) => obj is InstanceKey k && Equals(k);
            public override int GetHashCode() => HashCode.Combine(Mesh, Flags, Flags2, Level, Lod);
        }

        // Per-batch scratch, reused across calls and frames (the batch runs per subworld per pass, so a
        // fresh dictionary + lists + arrays each time was steady garbage). Not reentrant: a nested
        // DrawObjectsBatched (none today) would need its own.
        private static Matrix[] _InstWorldScratch = new Matrix[0];
        private static Matrix[] _InstPrevWorldScratch = new Matrix[0];
        private static readonly Dictionary<InstanceKey, int> _GroupIndex = new Dictionary<InstanceKey, int>();
        private static readonly List<List<int>> _GroupMembers = new List<List<int>>();
        private static readonly List<InstanceKey> _GroupKeys = new List<InstanceKey>();
        private static int[] _ObjGroup = new int[0];
        private static int[] _GroupOffset = new int[0];
        private static bool _BatchActive;

        // Reused across frames for the dynamic/static object draw lists, instead of LINQ .ToList()'ing a
        // brand new List<> (+ backing array) every single frame - Clear() keeps the backing array so
        // steady-state frames (similar object counts) settle into zero extra allocation here.
        private static readonly List<ObjectComponent> _DynamicDrawScratch = new List<ObjectComponent>();
        private static readonly List<ObjectComponent> _StaticDrawScratch = new List<ObjectComponent>();

        private static void DrawObjectsBatched(GraphicsDevice gd, WorldState state, IList<ObjectComponent> objs, bool useVelocity)
        {
            // Let DGRPRenderer.Draw3D know whether the velocity MRT is bound for this whole batch, so it
            // doesn't have to call GetRenderTargets() (a fresh array alloc) once per object - the caller
            // above already knows the answer for the whole loop. Save/restore (not just null on exit) in
            // case a future reentrant draw (e.g. a subworld/portal) nests another DrawObjectsBatched call.
            var prevHint = DGRPRenderer.VelocityHint;
            DGRPRenderer.VelocityHint = useVelocity;
            bool ownsScratch = false;
            try
            {
                // Instancing requires true 3D depth-sorted geometry - ObjectComponent.CanInstance() always
                // returns false in 2D mode, so the grouping pass below would just burn time for nothing.
                // Skip it entirely and go straight to the per-object path.
                if (_BatchActive || !WorldConfig.Current.ObjectInstancing || objs.Count < InstanceBatchMinSize || state.CameraMode == CameraRenderMode._2D)
                {
                    for (int i = 0; i < objs.Count; i++) objs[i].Draw(gd, state);
                    return;
                }
                _BatchActive = ownsScratch = true;

                // group: _ObjGroup[i] = group index, or -1 for objects that draw alone
                if (_ObjGroup.Length < objs.Count) _ObjGroup = new int[objs.Count * 2];
                _GroupIndex.Clear();
                _GroupKeys.Clear();
                int groupCount = 0;
                for (int i = 0; i < objs.Count; i++)
                {
                    _ObjGroup[i] = -1;
                    var obj = objs[i];
                    if (!obj.CanInstance(state)) continue;
                    var mesh = obj.EnsureMesh3D();
                    if (mesh == null) continue;

                    // the same level the object's own Draw would pick (and the other pass did/will pick)
                    var key = new InstanceKey(mesh, obj.DynamicSpriteFlags, obj.DynamicSpriteFlags2, obj.Level, obj.GetLod(state));
                    if (!_GroupIndex.TryGetValue(key, out var g))
                    {
                        g = groupCount++;
                        _GroupIndex[key] = g;
                        _GroupKeys.Add(key);
                        if (_GroupMembers.Count <= g) _GroupMembers.Add(new List<int>());
                        _GroupMembers[g].Clear();
                    }
                    _GroupMembers[g].Add(i);
                    _ObjGroup[i] = g;
                }

                // instance data for every group that will be instanced, uploaded in one go
                if (_GroupOffset.Length < groupCount) _GroupOffset = new int[groupCount * 2];
                int total = 0;
                for (int g = 0; g < groupCount; g++)
                {
                    var members = _GroupMembers[g];
                    if (members.Count < InstanceBatchMinSize) { _GroupOffset[g] = -1; continue; }
                    _GroupOffset[g] = total;
                    total += members.Count;
                }
                if (total > 0)
                {
                    if (_InstWorldScratch.Length < total)
                    {
                        _InstWorldScratch = new Matrix[total * 2];
                        _InstPrevWorldScratch = new Matrix[total * 2];
                    }
                    for (int g = 0; g < groupCount; g++)
                    {
                        int off = _GroupOffset[g];
                        if (off < 0) continue;
                        var members = _GroupMembers[g];
                        for (int n = 0; n < members.Count; n++)
                        {
                            objs[members[n]].PrepareInstancedDraw(out var world, out var prevWorld);
                            _InstWorldScratch[off + n] = world;
                            _InstPrevWorldScratch[off + n] = prevWorld;
                        }
                    }
                    DGRPRenderer.UploadInstances(gd, _InstWorldScratch, useVelocity ? _InstPrevWorldScratch : null, total);
                }

                // draw in the original order: an instanced group goes where its first member was
                for (int i = 0; i < objs.Count; i++)
                {
                    int g = _ObjGroup[i];
                    if (g >= 0 && _GroupOffset[g] >= 0)
                    {
                        var members = _GroupMembers[g];
                        if (members[0] != i) continue; // drawn with its group
                        var key = _GroupKeys[g];
                        DGRPRenderer.DrawInstanced(state, key.Mesh, key.Flags, key.Flags2, key.Level, key.Lod,
                            useVelocity, _GroupOffset[g], members.Count);
                    }
                    else
                    {
                        objs[i].Draw(gd, state);
                    }
                }
            }
            finally
            {
                if (ownsScratch) _BatchActive = false;
                DGRPRenderer.VelocityHint = prevHint;
            }
        }
    }
}
