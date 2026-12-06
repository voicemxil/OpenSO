using FSO.Common;
using FSO.Common.Model;
using FSO.Common.Rendering.Framework;
using FSO.Common.Rendering.Framework.Model;
using FSO.Common.Utils;
using FSO.LotView.Components;
using FSO.LotView.LMap;
using FSO.LotView.Model;
using FSO.LotView.Platform;
using FSO.LotView.RC;
using FSO.LotView.Utils;
using FSO.LotView.Utils.Camera;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace FSO.LotView
{
    /// <summary>
    /// Represents world (I.E lots in the game.)
    /// </summary>
    public class World : _3DScene
    {
        /// <summary>
        /// Creates a new World instance.
        /// </summary>
        /// <param name="Device">A GraphicsDevice instance.</param>
        public World(GraphicsDevice Device)
            : base(Device)
        {
            Effect e = WorldContent.Grad2DEffect;
            e = WorldContent.GrassEffect;
            e = WorldContent.Light2DEffect;
            e = WorldContent.ParticleEffect;
            e = WorldContent.RCObject;
            e = WorldContent.SSAA;
            e = WorldContent._2DWorldBatchEffect;
        }

        /** How many pixels from each edge of the screen before we start scrolling the view **/
        public int ScrollBounds = 20;
        public uint FrameCounter = 0;
        public uint LastCacheClear = 0;
        public static bool DirectX = false;
        public float Opacity = 1f;
        public float BackbufferScale = 1f;
        public bool ForceAdvLight;
        public bool LimitScroll = true;
        public IRCSurroundings Surroundings;

        public float SmoothZoomTimer = -1;
        public float SmoothZoomFrom = 1f;

        public WorldState State;
        public bool UseBackbuffer = true;
        protected bool HasInitGPU;
        protected bool HasInitBlueprint;
        protected bool HasInit;
        private bool AAModeDirty;
        private float _AppliedDynamicScale = 1f; // PPXDepthEngine.DynamicScale the current AA config was built with
        
        public WorldStatic Static;
        public WorldArchitecture Architecture;
        public WorldEntities Entities;
        public IWorldPlatform Platform;

        public bool CanSwitchCameras = true;

        protected LMapBatch Light;
        protected Blueprint Blueprint;
        // last-applied LightingMode, so ChangedWorldConfig can detect a tier change and rebuild the
        // lightmap without recreating Light on every unrelated settings change
        protected int _lastLightingMode = -1;

        public event Action OnFullZoomOut;

        public sbyte Stories
        {
            get
            {
                return Blueprint?.Stories ?? 5;
            }
        }

        /// <summary>
        /// Setup anything that needs a GraphicsDevice
        /// </summary>
        /// <param name="layer"></param>
        public override void Initialize(_3DLayer layer)
        {
            base.Initialize(layer);

            /**
             * Setup world state, this object acts as a facade
             * to world objects as well as providing various
             * state settings for the world and helper functions
             */
            State = new WorldState(layer.Device, layer.Device.Viewport.Width, layer.Device.Viewport.Height, this);

            State._2D = new _2DWorldBatch(layer.Device, _2DWorldBatch.NUM_2D_BUFFERS,
                _2DWorldBatch.BUFFER_SURFACE_FORMATS, _2DWorldBatch.FORMAT_ALWAYS_DEPTHSTENCIL, _2DWorldBatch.SCROLL_BUFFER);

            Static = new WorldStatic(this);

            State.OutsidePx = new Texture2D(layer.Device, 1, 1);

            ChangedWorldConfig(layer.Device);

            PPXDepthEngine.InitGD(layer.Device);
            PPXDepthEngine.InitScreenTargets();

            base.Camera = State.Camera;

            HasInitGPU = true;
            HasInit = HasInitGPU & HasInitBlueprint;
            GraphicsModeControl.ModeChanged += SetGraphicsMode;
        }

        public void GameResized()
        {
            PPXDepthEngine.InitScreenTargets();
            var newSize = PPXDepthEngine.GetWidthHeight();
            var ssaa = new Point((int)Math.Round(newSize.X / PPXDepthEngine.SSAA), (int)Math.Round(newSize.Y / PPXDepthEngine.SSAA));
            State._2D.GenBuffers(ssaa.X, ssaa.Y);
            State.SetDimensions(ssaa.ToVector2());

            Blueprint?.Changes?.SetFlag(BlueprintGlobalChanges.ZOOM);

            // InitScreenTargets disposed the velocity buffer - re-apply the AA config so it's re-allocated
            if (State?.Device != null) ChangeAAMode(State.Device);
        }

        // previous frame's NDC jitter, for the TAA resolve's jitter delta
        private Vector2 _PrevTAAJitterNDC;
        // last observed TemporalHistoryState.ResetSerial: a history clear restarts the jitter cycle
        private int _TAAHistoryResetSerial;

        public virtual void InitDefaultGraphicsMode()
        {
            if (Platform == null)
            {
                SetGraphicsMode(GraphicsModeControl.Mode, true);
            }
            else
            {
                ReinitGraphicsMode();
            }
        }

        public virtual void InitBlueprint(Blueprint blueprint)
        {
            this.Blueprint = blueprint;
            // new/changed lot on this same World instance: reprojecting the previous lot's image into
            // it would ghost — reset temporal history (owner tracking can't see same-instance swaps)
            PPXDepthEngine.InvalidateTAAHistory("blueprint init");
            Platform?.Dispose();
            InitDefaultGraphicsMode();
            State.ProjectTilePos = EstTileAtPosWithScrollHeight;

            Entities = new WorldEntities(blueprint);
            Architecture = new WorldArchitecture(blueprint);
            Static?.InitBlueprint(blueprint);
            
            State.Changes = blueprint.Changes;
            GameThread.InUpdate(() =>
            {
                Light?.Init(blueprint);
                State.Rooms.Init(blueprint);
            });

            HasInitBlueprint = true;
            HasInit = HasInitGPU & HasInitBlueprint;
        }

        public void InvalidateZoom()
        {
            if (Blueprint == null) { return; }

            foreach (var item in Blueprint.Objects){
                item.OnZoomChanged(State);
            }
            foreach (var sub in Blueprint.SubWorlds) sub.State.Zoom = State.Zoom;
            Blueprint.Changes.SetFlag(BlueprintGlobalChanges.ZOOM);

            State._2D?.ClearTextureCache();
        }

        public void InvalidatePreciseZoom()
        {
            if (Blueprint == null) { return; }
            Blueprint.Changes.SetFlag(BlueprintGlobalChanges.PRECISE_ZOOM);
        }

        public void InvalidateRotation()
        {
            if (Blueprint == null) { return; }

            foreach (var item in Blueprint.Objects)
            {
                item.OnRotationChanged(State);
            }
            foreach (var sub in Blueprint.SubWorlds) sub.State.Rotation = State.Rotation;
            Blueprint.Changes.SetFlag(BlueprintGlobalChanges.ROTATE);

            State._2D?.ClearTextureCache();
        }

        public void InvalidateScroll()
        {
            if (Blueprint == null) { return; }
            Blueprint.Changes.SetFlag(BlueprintGlobalChanges.SCROLL);
        }

        public void InvalidateFloor()
        {
            if (Blueprint == null) { return; }
            Blueprint.Changes.SetFlag(BlueprintGlobalChanges.LEVEL_CHANGED);
        }

        public bool TestScroll(UpdateState state)
        {
            var mouse = state.MouseState;

            if (State == null) { return false; }

            var screenWidth = State.WorldSpace.WorldPxWidth;
            var screenHeight = State.WorldSpace.WorldPxHeight;

            /** Corners **/
            var xBound = screenWidth - ScrollBounds;
            var yBound = screenHeight - ScrollBounds;

            var cursor = CursorType.Normal;
            var scrollVector = new Vector2(0, 0);
            if (mouse.X > 0 && mouse.Y > 0 && mouse.X < screenWidth && mouse.Y < screenHeight)
            {
                if (mouse.Y <= ScrollBounds)
                {
                    if (mouse.X <= ScrollBounds)
                    {
                        /** Scroll top left **/
                        cursor = CursorType.ArrowUpLeft;
                        scrollVector = new Vector2(-1, -1);
                    }
                    else if (mouse.X >= xBound)
                    {
                        /** Scroll top right **/
                        cursor = CursorType.ArrowUpRight;
                        scrollVector = new Vector2(1, -1);
                    }
                    else
                    {
                        /** Scroll up **/
                        cursor = CursorType.ArrowUp;
                        scrollVector = new Vector2(0, -1);
                    }
                }
                else if (mouse.Y <= yBound)
                {
                    if (mouse.X <= ScrollBounds)
                    {
                        /** Left **/
                        cursor = CursorType.ArrowLeft;
                        scrollVector = new Vector2(-1, 0);
                    }
                    else if (mouse.X >= xBound)
                    {
                        /** Right **/
                        cursor = CursorType.ArrowRight;
                        scrollVector = new Vector2(1, -1);
                    }
                }
                else
                {
                    if (mouse.X <= ScrollBounds)
                    {
                        /** Scroll bottom left **/
                        cursor = CursorType.ArrowDownLeft;
                        scrollVector = new Vector2(-1, 1);
                    }
                    else if (mouse.X >= xBound)
                    {
                        /** Scroll bottom right **/
                        cursor = CursorType.ArrowDownRight;
                        scrollVector = new Vector2(1, 1);
                    }
                    else
                    {
                        /** Scroll down **/
                        cursor = CursorType.ArrowDown;
                        scrollVector = new Vector2(0, 1);
                    }
                }
            }

            if (cursor != CursorType.Normal)
            {
                /**
                 * Calculate scroll vector based on rotation & scroll type
                 */
                scrollVector = new Vector2();

                var basis = GetScrollBasis(true);

                switch (cursor)
                {
                    case CursorType.ArrowDown:
                        scrollVector = basis[1];
                        break;

                    case CursorType.ArrowUp:
                        scrollVector = -basis[1];
                        break;

                    case CursorType.ArrowLeft:
                        scrollVector = -basis[0];
                        break;

                    case CursorType.ArrowRight:
                        scrollVector = basis[0];
                        break;

                    case CursorType.ArrowUpLeft:
                        scrollVector = -basis[1] - basis[0];
                        scrollVector *= new Vector2(1, 0.5f);
                        break;

                    case CursorType.ArrowUpRight:
                        scrollVector = basis[0] - basis[1];
                        scrollVector *= new Vector2(1, 0.5f);
                        break;

                    case CursorType.ArrowDownLeft:
                        scrollVector = basis[1] - basis[0];
                        scrollVector *= new Vector2(1, 0.5f);
                        break;

                    case CursorType.ArrowDownRight:
                        scrollVector = basis[1] + basis[0];
                        scrollVector *= new Vector2(1, 0.5f);
                        break;

                }

                /** We need to scroll **/
                if (scrollVector != Vector2.Zero)
                {
                    State.CenterTile += scrollVector * 0.0625f * (60f * FSOEnvironment.DeltaTime);
                    State.ScrollAnchor = null;
                }
            }

            if (cursor != CursorType.Normal)
            {
                CursorManager.INSTANCE.SetCursor(cursor);
                return true; //we scrolled, return true and set cursor
            }
            return false;
        }


        public virtual void Scroll (Vector2 dir, bool multiplied)
        {
            var basis = GetScrollBasis(multiplied);
            State.CenterTile += dir.X*basis[0] + dir.Y*basis[1];
        }

        public Vector2 Transform(Vector2 dir)
        {
            var basis = GetScrollBasis(false);
            return dir.X * basis[0] + dir.Y * basis[1];
        }

        public void Scroll(Vector2 dir)
        {
            Scroll(dir, true);
        }

        public void SetGraphicsMode(GlobalGraphicsMode mode)
        {
            SetGraphicsMode(mode, false);
        }

        public void ReinitGraphicsMode()
        {
            Platform.SwapBlueprint(Blueprint);
        }

        public void SetGraphicsMode(GlobalGraphicsMode mode, bool instant)
        {
            BackbufferScale = 1;
            var transTime = instant ? 0 : -1;

            Platform?.Dispose();

            switch (mode)
            {
                case GlobalGraphicsMode.Full2D:
                case GlobalGraphicsMode.Hybrid2D:
                    State.SetCameraType(this, CameraControllerType._2D, transTime);
                    Platform = new WorldPlatform2D(Blueprint);
                    break;
                case GlobalGraphicsMode.Full3D:
                    State.SetCameraType(this, CameraControllerType._3D, transTime);
                    Platform = new WorldPlatform3D(Blueprint);
                    State.Zoom = WorldZoom.Near;
                    break;
            }
            // mode switches change the effective render scale (2D folds SSAA to 1), so the 2D world dims
            // must be recomputed via GameResized. Only while this world is the active presenter - a hidden
            // world must not touch the shared engine; defer to the visibility regain in Draw.
            if (Visible) GameResized();
            else _PendingGameResized = true;
            State.Platform = Platform;
        }

        public Tuple<float, float> Get3DTTHeights()
        {
            if (Blueprint == null) { return new Tuple<float, float>(0, 0); }
            var terrainHeight = (Blueprint.InterpAltitudeWithSubworlds(new Vector3(State.CenterTile, 0))) * 3;

            float targHeight;

            if (State.ScrollAnchor?.MyPlatformer != null)
            {
                targHeight = State.ScrollAnchor.MyPlatformer.GetPlayerPosition().Z * 3;
            }
            else
            {
                targHeight = Math.Max((Blueprint.InterpAltitudeWithSubworlds(new Vector3(State.Camera.Position.X, State.Camera.Position.Z, 0) / 3) + (State.Level - 1) * 2.95f) * 3, terrainHeight);
            }

            return new Tuple<float, float>(terrainHeight, targHeight);
        }

        public virtual Vector2[] GetScrollBasis(bool multiplied)
        {
            if (State.CameraMode == CameraRenderMode._3D)
            {
                var cam = State.Cameras.ActiveCamera as CameraController3D;
                var mat = Matrix.CreateRotationZ(-(cam?.RotationX ?? 0));
                var z = multiplied ? ((1 + (float)Math.Sqrt(cam?.Zoom3D ?? 1)) / 2) : 1;
                return new Vector2[] {
                    Vector2.Transform(new Vector2(0, -1), mat) * z,
                    Vector2.Transform(new Vector2(1, 0), mat) * z
                };
            }
            else
            {
                var cam = State.Cameras.ActiveCamera as CameraController2D;
                var rcam = cam.Camera;
                var rot = (float)DirectionUtils.PosMod((-0.5 + (int)rcam.Rotation - rcam.RotateOff / 90) * (-Math.PI / 2), Math.PI * 2);

                var mat = Matrix.CreateRotationZ(rot);
                int z = (multiplied) ? (((1 << (3 - (int)State.Zoom)) * 3) / 2) : 1;
                return new Vector2[] {
                    Vector2.Transform(new Vector2(0, -1), mat) * z,
                    Vector2.Transform(new Vector2(1, 0), mat) * z * 2
                };
            }
            /*
            else
            {
                Vector2[] output = new Vector2[2];
                switch (State.Rotation)
                {
                    case WorldRotation.TopLeft:
                        output[1] = new Vector2(2, 2);
                        output[0] = new Vector2(1, -1);
                        break;
                    case WorldRotation.TopRight:
                        output[1] = new Vector2(2, -2);
                        output[0] = new Vector2(-1, -1);
                        break;
                    case WorldRotation.BottomRight:
                        output[1] = new Vector2(-2, -2);
                        output[0] = new Vector2(-1, 1);
                        break;
                    case WorldRotation.BottomLeft:
                        output[1] = new Vector2(-2, 2);
                        output[0] = new Vector2(1, 1);
                        break;
                }
                if (multiplied)
                {
                    int multiplier = ((1 << (3 - (int)State.Zoom)) * 3) / 2;
                    output[0] *= multiplier;
                    output[1] *= multiplier;
                }
                return output;
            }
            */
        }

        public void InitiateSmoothZoom(WorldZoom zoom)
        {
            //TODO: disable in 3d
            if (!WorldConfig.Current.SmoothZoom)
            {
                return;
            }
            SmoothZoomTimer = 0;
            var curScale = (1 << (3 - (int)State.Zoom));
            var zoomScale = (1 << (3 - (int)zoom));

            SmoothZoomFrom = (float)zoomScale / curScale;
            State.PreciseZoom = SmoothZoomFrom;
        }

        public void CenterTo(EntityComponent comp)
        {
            if (comp.Room == 0 || comp.Room == 65531) return; //don't center if the target is out of bounds

            bool isFirstPerson = State.Cameras.ActiveType == CameraControllerType.Direct;
            sbyte level = comp.Level;

            Vector3 pelvisCenter;

            if (comp is AvatarComponent)
            {
                pelvisCenter = isFirstPerson ? ((AvatarComponent)comp).GetHeadlinePos() + comp.Position : ((AvatarComponent)comp).GetPelvisPosition();

                if (((AvatarComponent)comp).MyPlatformer != null)
                {
                    level = ((AvatarComponent)comp).MyPlatformer.DetermineLevel(false);
                }
            }
            else
            {
                pelvisCenter = comp.Position;
            }

            if (State.CameraMode < CameraRenderMode._3D)
            {
                State.Cameras.WithTransitionsDisabled(() =>
                {
                    State.CenterTile = State.Project2DCenterTile(pelvisCenter);
                    State.Camera2D.RotationAnchor = pelvisCenter;
                });
            }
            else
            {
                if (!isFirstPerson)
                {
                    State.CenterTile = new Vector2(pelvisCenter.X, pelvisCenter.Y);
                }
                else
                {
                    State.Cameras.CameraDirect.PreDraw(this);
                }

                State.Cameras.CameraDirect.FirstPersonAvatar = isFirstPerson ? comp as AvatarComponent : null;
                if (isFirstPerson && State.Cameras.ActiveType == CameraControllerType.Direct)
                {
                    level = 5;
                    State.DrawRoofs = true;
                }
            }

            if (State.Level != level) State.Level = level;
        }

        public void RestoreTerrainToCenterTile()
        {
            //center tiles center the lot on a tile at the base level of 0 elevation.
            var pos = Blueprint.InterpAltitude(new Vector3(State.CenterTile, 0)) + (State.Level - 1) * 2.95f;
            State.CenterTile -= (pos / 2.95f) * State.WorldSpace.GetTileFromScreen(new Vector2(0, 230)) / (1 << (3 - (int)State.Zoom));
        }

        public void ToggleFirstPerson(CameraControllerType type)
        {
            if (State.Cameras.ActiveType == type)
            {
                // If switching direct control mode, do that instead of switching back to the normal graphics mode.

                SetGraphicsMode(GraphicsModeControl.Mode, false);
            }
            else
            {
                BackbufferScale = 1;

                if (Platform is WorldPlatform2D)
                {
                    // In first person mode, always use the 3D world platform.
                    SetGraphicsMode(GlobalGraphicsMode.Full3D, true);
                }

                State.SetCameraType(this, type, 0);
                ChangeAAMode(m_Device);
            }
        }

        public override void Update(UpdateState state)
        {
            base.Update(state);
            State.FramesSinceLastDraw++;

            if (Blueprint != null)
            {
                if (!Content.Content.Get().TS1) Blueprint.Weather?.Update();
                var partiCopy = new List<ParticleComponent>(Blueprint.Particles);
                foreach (var particle in partiCopy)
                {
                    particle.Update(null, State);
                }

                partiCopy = new List<ParticleComponent>(Blueprint.ObjectParticles);
                foreach (var particle in partiCopy)
                {
                    particle.Update(null, State);
                }

                Blueprint.SM64?.Update(null, State, Visible);
            }

            if (State.ScrollAnchor != null)
            {
                CenterTo(State.ScrollAnchor);
            }

            State.Cameras.Update(state, this);
            if (SmoothZoomTimer > -1)
            {
                SmoothZoomTimer += 60f * FSOEnvironment.DeltaTime;
                if (SmoothZoomTimer >= 15)
                {
                    State.PreciseZoom = 1f;
                    SmoothZoomTimer = -1;
                }
                else
                {
                    var p = Math.Sin((SmoothZoomTimer / 30.0) * Math.PI);
                    State.PreciseZoom = (float)((p) + (1 - p) * SmoothZoomFrom);
                }
            }

            if (state.WindowFocused && Visible)
            {
                if (FSOEnvironment.Enable3D && CanSwitchCameras)
                {
                    if (state.NewKeys.Contains(Microsoft.Xna.Framework.Input.Keys.Tab) && state.InputManager.GetFocus() == null)
                    {
                        ToggleFirstPerson(CameraControllerType.FirstPerson);
                    }
                }
            }
        }

        protected void BoundView()
        {
            if (!LimitScroll) return;
            //bound the scroll so we can't see gray space.
            float boundfactor = 0.5f;
            switch (State.Zoom)
            {
                case WorldZoom.Near:
                    boundfactor = 1.20f; break;
                case WorldZoom.Medium:
                    boundfactor = 1.05f; break;
            }
            boundfactor *= Blueprint?.Width ?? 64;
            var off = 0.5f * (Blueprint?.Width ?? 64);
            var tile = State.CenterTile;
            tile = new Vector2(Math.Min(boundfactor + off, Math.Max(off - boundfactor, tile.X)), Math.Min(boundfactor + off, Math.Max(off - boundfactor, tile.Y)));
            if (tile != State.CenterTile) State.CenterTile = tile;
        }

        /// <summary>
        /// Pre-Draw
        /// </summary>
        /// <param name="device"></param>
        public override void PreDraw(GraphicsDevice device)
        {
            base.PreDraw(device);
            if (HasInit == false) { return; }
            // a dynamic-resolution step re-runs the AA config (same path as the render-scale slider)
            // The lot and the city view share one PPXDepthEngine and each configures it for itself. When
            // the city was the last to do so (coming back from the map), the lot's settings - prepass
            // mode, AO, the MSAA level - must be applied again before it draws.
            // Vista V3 dropping out at runtime (shader compile or device error) also re-applies: fall back to Cosmic TAA.
            if (AAModeDirty || _AppliedDynamicScale != PPXDepthEngine.DynamicScale
                || (Visible && UseBackbuffer && PPXDepthEngine.ConfigOwner != this)
                || (PPXDepthEngine.TAAHistory.External && !FSO.Common.Rendering.VistaUpscaler.Supported(device)))
            {
                ChangeAAMode(device);
            }

            // only the first PrepareCulling call each frame may update PreviousViewProjection
            State.BeginFrameForVelocity();
            // jitter only when TAA is fully operational - jitter without accumulation reads as constant
            // shake. 0.5 = the reference ±0.5px footprint (0.25 under-sampled the pixel).
            // TAA's real dependencies are the resolve shader + VELOCITY RENDERING + history (motion
            // blur is unrelated — its effect was removed from these gates). Strict subset of the
            // resolve: TaaCapable + 3D matches ChangeAAMode's taaOn, TAAFunc != null confirms the
            // resolve is actually installed (it isn't while the config is stale, e.g. the frame a
            // hidden world regains visibility before Draw re-applies its AA), and the velocity/history
            // targets are the same ones TAAResolve's contract requires — so a frame that would pass
            // through un-resolved is also never jittered.
            const float JITTER_PIXELS = 0.5f;
            bool taaJitterReady = TaaCapable(WorldConfig.Current)
                && State.CameraMode == CameraRenderMode._3D
                && FSO.Common.Utils.PPXDepthEngine.TAAFunc != null
                && FSO.Common.Utils.PPXDepthEngine.GetVelocityTarget() != null
                && FSO.Common.Utils.PPXDepthEngine.TemporalHistoryReady;
            if (taaJitterReady)
            {
                // a history reset restarts the jitter cycle at phase 0 (see ResetSerial): fresh
                // accumulation always sees the same early phases, and a render-scale change can't
                // leave the index mid-way through the OLD cycle length
                var serial = FSO.Common.Utils.PPXDepthEngine.TAAHistory.ResetSerial;
                if (serial != _TAAHistoryResetSerial)
                {
                    _TAAHistoryResetSerial = serial;
                    State.TAAFrameIndex = 0;
                }
                // cycled Halton(2,3); free-running R2 crawled directionally (see R2Jitter)
                var r2 = FSO.Common.Utils.R2Jitter.SampleHalton(State.TAAFrameIndex++, FSO.Common.Utils.PPXDepthEngine.SSAA);
                float hx = r2.X; // [-0.5, +0.5)
                float hy = r2.Y;
                // the rendered size: under dynamic resolution only part of the backbuffer is drawn
                var bb = FSO.Common.Utils.PPXDepthEngine.GetBackbuffer();
                var rs = FSO.Common.Utils.PPXDepthEngine.RenderSize;
                int w = bb != null ? rs.X : device.Viewport.Width;
                int h = bb != null ? rs.Y : device.Viewport.Height;
                // jitter must be ±0.5px of the grid TAA resolves on: at SSAA>1 TAA runs at native res
                // after the downsample, so scale up by SSAA
                float jscale = System.Math.Max(1f, FSO.Common.Utils.PPXDepthEngine.SSAA);
                float jpxX = hx * (2f * JITTER_PIXELS) * jscale;
                float jpxY = hy * (2f * JITTER_PIXELS) * jscale;
                // applied as an NDC translation via Projection.M31/M32; ndc = 2*px/dim
                var ndcJitter = new Vector2(2f * jpxX / w, 2f * jpxY / h);
                State.TAAJitter = ndcJitter;
                // publish for the sky dome (no WorldState there). The velocity pass un-jitters itself,
                // so JitterDeltaUV stays zero (leaving it set would double-correct).
                FSO.Common.Utils.PPXDepthEngine.TAAJitterNDC = ndcJitter;
                FSO.LotView.Utils.TAAResolve.JitterDeltaUV = Vector2.Zero;
                _PrevTAAJitterNDC = ndcJitter;
            }
            else
            {
                State.TAAJitter = Vector2.Zero;
                FSO.Common.Utils.PPXDepthEngine.TAAJitterNDC = Vector2.Zero;
                FSO.LotView.Utils.TAAResolve.JitterDeltaUV = Vector2.Zero;
                _PrevTAAJitterNDC = Vector2.Zero;
            }
            State.Cameras.PreDraw(this);
            // snapshot the active 3D camera's projection params for SSAO's depth linearization
            var active3D = (State.Cameras.ActiveCamera as FSO.LotView.Utils.Camera.CameraController3D)?.Camera;
            if (active3D != null && device != null)
            {
                float aspect = (device.Viewport.Height > 0) ? ((float)device.Viewport.Width / device.Viewport.Height) : 1f;
                FSO.LotView.Utils.AOPass.SetCamera(active3D, aspect);
            }
            BoundView();
            State._2D.PreciseZoom = State.PreciseZoom;
            State.OutsideColor = Blueprint.OutsideColor;
            FSO.Common.Rendering.Framework.GameScreen.ClearColor = new Color(new Color(0x72, 0x72, 0x72).ToVector4() * State.OutsideColor.ToVector4());
            foreach (var sub in Blueprint.SubWorlds) sub.PreDraw(device, State);
            State.UpdateInterpolation();
            if (Blueprint != null)
            {
                foreach (var ent in Blueprint.Objects)
                {
                    ent.Update(null, State);
                }
            }

            //For all the tiles in the dirty list, re-render them
            //PPXDepthEngine.SetPPXTarget(null, null, true);
            State.PrepareLighting();
            State._2D.Begin(this.State.Camera2D);
            Blueprint.Changes.PreDraw(device, State);
            Static?.PreDraw(device, State);
            // one level of detail choice per object per frame, shared by the prepass and colour pass
            FSO.LotView.Utils.MeshLod.BeginFrame(State);

            if (UseBackbuffer && Visible)
            {
                GfxStats.Mark("world-setup");
                // Velocity and normals come from a single-sampled prepass of the 3D lot, drawn before
                // the colour pass (see PPXDepthEngine.BeginPrepass).
                if (State.CameraMode == CameraRenderMode._3D && PPXDepthEngine.BeginPrepass(device))
                {
                    InternalDraw(device);
                    PPXDepthEngine.EndPrepass(device);
                    GfxStats.Mark("prepass");
                }
                PPXDepthEngine.SetPPXTarget(null, null, true);
                InternalDraw(device);
                device.SetRenderTarget(null);
                GfxStats.Mark("colour");
            }

            return;
        }

        /// <summary>
        /// We will just take over the whole rendering of this scene :)
        /// </summary>
        /// <param name="device"></param>
        private bool _WasVisibleLastDraw = true;
        // a SetGraphicsMode arrived while hidden; its GameResized is deferred to the visibility regain below
        private bool _PendingGameResized;

        public override void Draw(GraphicsDevice device){
            if (HasInit == false) { return; }

            // only the active presenter may resolve to the screen - a hidden world's post chain would
            // paint over the city output and fight its config over the shared PPXDepthEngine
            if (!Visible)
            {
                _WasVisibleLastDraw = false;
                return;
            }
            if (!_WasVisibleLastDraw || _PendingGameResized)
            {
                // regained visibility: re-apply this world's AA config (the city reconfigured the shared
                // engine while hidden). A deferred SetGraphicsMode needs the full GameResized.
                _WasVisibleLastDraw = true;
                if (_PendingGameResized) { _PendingGameResized = false; GameResized(); }
                else ChangeAAMode(device);
            }

            FrameCounter++;
            if (FrameCounter > LastCacheClear + 60*60)
            {
                LastCacheClear = FrameCounter;
                State._2D.ClearTextureCache();
            }
            if (!UseBackbuffer)
                InternalDraw(device);
            else
            {
                PPXDepthEngine.WithOpacity = State.CameraMode < CameraRenderMode._3D;
                PPXDepthEngine.DrawBackbuffer(Opacity, BackbufferScale);
            }

            return;
        }

        protected virtual void InternalDraw(GraphicsDevice device)
        {
            // The prepass runs this same draw into the velocity and normal targets, which are already
            // cleared. It leaves out what has no business writing velocity.
            bool prepass = PPXDepthEngine.InPrepass;
            device.RasterizerState = RasterizerState.CullNone;
            if (State.CameraMode == CameraRenderMode._3D && !prepass) device.Clear(State.OutsideColor);
            State.PrepareLighting();
            State._2D.OutputDepth = true;
            
            State._2D.Begin(this.State.Camera2D);

            //State._2D.PreciseZoom = State.PreciseZoom;
            State._2D.ResetMatrices(device.Viewport.Width, device.Viewport.Height);

            device.DepthStencilState = DepthStencilState.Default;
            var tp = prepass ? "pp-" : "";
            GfxStats.TrisBegin(device);
            if (State.CameraMode == CameraRenderMode._3D) Static?.DrawBg(State.Device, State, SkyBounds, false);
            GfxStats.Tris(device, tp + "bg");
            Architecture.Draw2D(device, State);
            GfxStats.Tris(device, tp + "arch");
            if (!prepass) Static?.Draw(State);
            GfxStats.Tris(device, tp + "static");
            State.PrepareCamera();
            Entities.DrawAvatars(device, State);
            GfxStats.Tris(device, tp + "avatars");
            Entities.Draw(device, State);
            Entities.DrawAvatarTransparency(device, State);
            GfxStats.Tris(device, tp + "objects");

            if (!prepass) Blueprint?.SM64?.Draw(device, State);

            State._2D.OutputDepth = false;
        }

        public void Force2DPredraw(GraphicsDevice device)
        {
            Blueprint.Changes.PreDraw(device, State);
        }

        public float? BoxRC2(Ray ray, float tileSize)
        {
            var px = (ray.Direction.X > 0);
            var py = (ray.Direction.Z > 0);
            //find current tile
            int x = (!px) ? (int)Math.Ceiling(ray.Position.X / tileSize) :
                           (int)(ray.Position.X / tileSize);
            int y = (!py) ? (int)Math.Ceiling(ray.Position.Z / tileSize) :
                           (int)(ray.Position.Z / tileSize);

            //find next tile boundary
            float nx = ((px) ? (x + 1) : (x - 1)) * 3;
            float ny = ((py) ? (y + 1) : (y - 1)) * 3;

            const float Epsilon = 1e-6f;
            float? min = null;
            if (Math.Abs(ray.Direction.X) > Epsilon)
            {
                min = (nx - ray.Position.X) / ray.Direction.X;
            }

            if (Math.Abs(ray.Direction.Z) > Epsilon)
            {
                var min2 = (ny - ray.Position.Z) / ray.Direction.Z;
                if (min == null || min.Value > min2) min = min2;
            }
            return min;
        }

        public float? BoxRC(Ray ray, BoundingBox box)
        {
            const float Epsilon = 1e-6f;

            float? tMin = null, tMax = null;

            if (Math.Abs(ray.Direction.X) < Epsilon)
            {
                if (ray.Position.X < box.Min.X || ray.Position.X > box.Max.X)
                    return null;
            }
            else
            {
                tMin = (box.Min.X - ray.Position.X) / ray.Direction.X;
                tMax = (box.Max.X - ray.Position.X) / ray.Direction.X;

                if (tMin > tMax)
                {
                    var temp = tMin;
                    tMin = tMax;
                    tMax = temp;
                }
                if (tMin <= 0 || (ray.Direction.X >= 0 && tMin == 0)) tMin = tMax;
            }

            if (Math.Abs(ray.Direction.Z) < Epsilon)
            {
                if (ray.Position.Z < box.Min.Z || ray.Position.Z > box.Max.Z)
                    return null;
            }
            else
            {
                var tMinZ = (box.Min.Z - ray.Position.Z) / ray.Direction.Z;
                var tMaxZ = (box.Max.Z - ray.Position.Z) / ray.Direction.Z;

                if (tMinZ > tMaxZ)
                {
                    var temp = tMinZ;
                    tMinZ = tMaxZ;
                    tMaxZ = temp;
                }
                if (tMinZ < 0 || (ray.Direction.Z >= 0 && tMinZ == 0)) tMinZ = tMaxZ;

                if (!tMin.HasValue || tMin > tMinZ) tMin = tMinZ;
                if (!tMax.HasValue || tMaxZ > tMax) tMax = tMaxZ;
            }

            // a negative tMin means that the intersection point is behind the ray's origin
            // we discard these as not hitting the AABB
            if (tMin < 0) return null;

            return tMin;
        }

        public Vector2 EstTileAtPosWithScroll(Vector2 pos, sbyte level = -1)
        {
            if (level == -1) level = State.Level;
            var ray = State.CameraRayAtScreenPos(pos, level);

            return EstTileAtPosWithScroll(ray, level).Value;
        }

        public Vector2? EstTileAtPosWithScroll(Ray ray, sbyte level, bool canFail = false)
        {
            Ray baseRay = ray;
            var baseBox = new BoundingBox(new Vector3(0, -5000, 0), new Vector3(Blueprint.Width * 3, 5000, Blueprint.Height * 3));
            if (baseBox.Contains(ray.Position) != ContainmentType.Contains)
            {
                //move ray start inside box
                var i = baseBox.Intersects(ray);
                if (i != null)
                {
                    ray.Position += ray.Direction * (i.Value + 0.01f);
                }
            }

            var mx = (int)ray.Position.X / 3;
            var my = (int)ray.Position.Z / 3;

            var px = (ray.Direction.X > 0);
            var py = (ray.Direction.Z > 0);

            var canProj = Blueprint?.Altitude != null;

            int iteration = 0;
            while (mx >= 0 && mx < Blueprint.Width && my >= 0 && my < Blueprint.Width && canProj)
            {
                //test triangle 1. (centre of tile down xz, we lean towards positive x)
                var plane = new Plane(
                    new Vector3(mx * 3, Blueprint.GetAltPoint(mx, my) * Blueprint.TerrainFactor * 3, my * 3),
                    new Vector3(mx * 3 + 3, Blueprint.GetAltPoint(mx + 1, my) * Blueprint.TerrainFactor * 3, my * 3),
                    new Vector3(mx * 3 + 3, Blueprint.GetAltPoint(mx + 1, my + 1) * Blueprint.TerrainFactor * 3, my * 3 + 3)
                    );
                var tBounds = new BoundingBox(new Vector3(mx * 3, -5000, my * 3), new Vector3(mx * 3 + 3, 5000, my * 3 + 3));

                var t1 = ray.Intersects(plane);
                var t2 = BoxRC2(ray, 3);
                //var t2 = BoxRC(ray, tBounds);
                //if (plane.DotCoordinate(ray.Position) > 0) t1 = 0;
                if (t1 != null && t2 != null && t1.Value < t2.Value)
                {
                    //hit the ground...
                    var tentative = ray.Position + ray.Direction * (t1.Value + 0.00001f);

                    //did it hit the correct side of the triangle?
                    var mySide = ((tentative.X / 3) % 1) - ((tentative.Z / 3) % 1);
                    if (mySide >= 0)
                    {
                        return new Vector2(tentative.X / 3, tentative.Z / 3);
                    }
                    else
                    {
                        //test the other side (positive z)
                        plane = new Plane(
                            new Vector3(mx * 3, Blueprint.GetAltPoint(mx, my) * Blueprint.TerrainFactor * 3, my * 3),
                            new Vector3(mx * 3, Blueprint.GetAltPoint(mx, my + 1) * Blueprint.TerrainFactor * 3, my * 3 + 3),
                            new Vector3(mx * 3 + 3, Blueprint.GetAltPoint(mx + 1, my + 1) * Blueprint.TerrainFactor * 3, my * 3 + 3)
                            );
                        t1 = ray.Intersects(plane);
                        if (t1 != null && t2 != null && t1.Value < t2.Value)
                        {
                            //hit the other side
                            tentative = ray.Position + ray.Direction * (t1.Value + 0.00001f);
                            return new Vector2(tentative.X / 3, tentative.Z / 3);
                        }
                    }
                }
                if (t2 == null) break;
                ray.Position += ray.Direction * (t2.Value + 0.00001f);

                mx = (!px) ? ((int)Math.Ceiling(ray.Position.X / 3) - 1) :
                               (int)(ray.Position.X / 3);
                my = (!py) ? ((int)Math.Ceiling(ray.Position.Z / 3) - 1) :
                               (int)(ray.Position.Z / 3);

                if (iteration++ > 1000) break;
            }

            // Failed to cast a ray into the main world. If there are subworlds, try there.
            if (Blueprint.SubWorlds.Count > 0)
            {
                foreach (var nextWorld in Blueprint.SubWorlds)
                {
                    Ray newRay = baseRay;
                    newRay.Position -= new Vector3(nextWorld.GlobalPosition.X * -3, nextWorld.Blueprint.BaseAlt * nextWorld.Blueprint.TerrainFactor * -3, nextWorld.GlobalPosition.Y * -3);
                    var subPos = nextWorld.EstTileAtPosWithScroll(newRay, level, true);

                    if (subPos == null)
                    {
                        continue;
                    }

                    return subPos.Value - nextWorld.GlobalPosition;
                }
            }

            if (canFail)
            {
                return null;
            }

            //fall back to base positioning
            var bplane = new Plane(new Vector3(0, 0, 0), new Vector3(Blueprint.Width * 3, 0, 0), new Vector3(0, 0, Blueprint.Height * 3));
            if (ray.Position.Y < 0)
            {
                ray.Direction *= -1;
            }

            var cast = ray.Intersects(bplane);
            if (cast != null)
            {
                ray.Position += ray.Direction * (cast.Value + 0.01f);
                return new Vector2(ray.Position.X / 3, ray.Position.Z / 3);
            }

            return new Vector2(0, 0);
        }

        public Vector3? EstTileAtPosWithScroll3D(Vector2 pos, sbyte startFloor = -1, bool canFail = false)
        {
            var initialRay = State.CameraRayAtScreenPos(pos, 1);

            bool pointingUp = initialRay.Direction.Y > 0;

            if (startFloor == -1) startFloor = State.Level;
            sbyte endFloor = 0;
            sbyte iterator = -1;

            if (pointingUp)
            {
                (startFloor, endFloor) = ((sbyte)(endFloor + 1), (sbyte)(startFloor + 1));
                iterator = 1;
            }

            for (sbyte floor = startFloor; floor != endFloor; floor += iterator)
            {
                var ray = State.CameraRayAtScreenPos(pos, floor);
                var result = EstTileAtPosWithScroll(ray, floor, true);
                if (result.HasValue && (floor == 1 || (Blueprint.TileInbounds(result.Value) && Blueprint.GetFloor((short)result.Value.X, (short)result.Value.Y, floor).Pattern != 0)))
                {
                    return new Vector3(result.Value, floor);
                }
            }

            if (canFail) return null;

            return new Vector3(EstTileAtPosWithScroll(pos), State.Level);
        }

        public Vector3 EstTileAtPosWithScrollHeight(Vector2 pos, sbyte startFloor = -1)
        {
            var result = EstTileAtPosWithScroll3D(pos, startFloor).Value;

            float altitude = Blueprint.InterpAltitudeWithSubworlds(result);

            result.Z = altitude + (result.Z-1) * 2.95f;
            return result;
        }

        /// <summary>
        /// Gets the ID of the object at a given position.
        /// </summary>
        /// <param name="x">X position of object.</param>
        /// <param name="y">Y position of object.</param>
        /// <param name="gd">GraphicsDevice instance.</param>
        /// <returns>ID of object at position if found.</returns>
        public short GetObjectIDAtScreenPos(int x, int y, GraphicsDevice gd)
        {
            State._2D.Begin(this.State.Camera2D);
            return Platform.GetObjectIDAtScreenPos(x, y, gd, State);
        }

        /// <summary>As <see cref="GetObjectIDAtScreenPos(int, int, GraphicsDevice)"/>, but also reports
        /// the picked object's distance along the camera ray at that screen position (world units,
        /// level-1 ray; float.MaxValue when nothing was hit) for exact depth arbitration against
        /// wall/architecture raycasts.</summary>
        public short GetObjectIDAtScreenPos(int x, int y, GraphicsDevice gd, out float distance)
        {
            State._2D.Begin(this.State.Camera2D);
            return Platform.GetObjectIDAtScreenPos(x, y, gd, State, out distance);
        }

        public (Point Tile, sbyte Level, WallSegments Segment, int DiagDir, float Dist)? GetWallAtScreenPos(Vector2 screenPos)
        {
            if (Blueprint == null) return null;
            var maxFloor = Math.Min(State.Level, Blueprint.Stories);

            (Point Tile, sbyte Level, WallSegments Segment, int DiagDir, float Dist)? best = null;
            float bestDist = 1000f;
            for (sbyte floor = 1; floor <= maxFloor; floor++)
            {
                var ray = State.CameraRayAtScreenPos(screenPos, floor);
                var hit = WallQuadPicker.Raycast(ray, floor, Blueprint, bestDist);
                if (hit == null) continue;
                // The per-floor ray shift cancels out of the hit distance, so Dist is directly the
                // distance along the UNSHIFTED (level 1) camera ray to the wall's real-world hit point
                // — exactly comparable with GetObjectIDAtScreenPos's out distance.
                bestDist = hit.Value.Dist;
                var tile = hit.Value.Hit.Tile;
                var seg = hit.Value.Hit.Segment;
                // A diagonal has two faces on one segment: the visible one is the one whose side of
                // the diagonal the camera is on. WallPatternDot's direction semantics come from the
                // legacy 2D flow, where the mouse ground-projects to the side BEHIND the clicked face —
                // so the direction for the camera-side face is the one named for the OPPOSITE side
                // (vertical diag: camera on the u>v side sees the face direction 0 paints; horizontal
                // diag: camera on the u+v>1 side sees the face direction 1 paints).
                int diagDir = 0;
                if ((seg & WallSegments.VerticalDiag) != 0)
                    diagDir = ray.Position.X - ray.Position.Z > (tile.X - tile.Y) * 3f ? 0 : 1;
                else if ((seg & WallSegments.HorizontalDiag) != 0)
                    diagDir = ray.Position.X + ray.Position.Z > (tile.X + tile.Y + 1) * 3f ? 1 : 3;
                best = (tile, floor, seg, diagDir, bestDist);
            }
            return best;
        }

         /// <summary>
        /// Gets an object group's thumbnail provided an array of objects.
        /// </summary>
        /// <param name="objects">The object components to draw.</param>
        /// <param name="gd">GraphicsDevice instance.</param>
        /// <param name="state">WorldState instance.</param>
        /// <returns>Object's ID if the object was found at the given position.</returns>
        public Texture2D GetObjectThumb(ObjectComponent[] objects, Vector3[] positions, GraphicsDevice gd)
        {
            State._2D.Begin(this.State.Camera2D);
            return Platform.GetObjectThumb(objects, positions, gd, State);
        }

        public Texture2D GetLotThumb(GraphicsDevice gd, Action<Texture2D> rooflessCallback)
        {
            State._2D.Begin(this.State.Camera2D);
            var thumb = Platform.GetLotThumb(gd, State, rooflessCallback);
            // the 2D thumb path leaves the PPX Backbuffer bound - restore the real backbuffer so a
            // following Present doesn't throw
            gd.SetRenderTarget(null);
            return thumb;
        }

        /// <summary>
        /// THE TAA capability predicate: config on + resolve shader loaded. Every TAA gate — MSAA
        /// stripping, resolve wiring (here and ConfigureCityAA), and the PreDraw jitter — derives from
        /// this one test so they can never disagree (a jitter/resolve split ships constant shake).
        /// TAA and motion blur are DECOUPLED: they merely share the velocity MRT (wantVelocity is the
        /// union of their needs). The old predicates also required WorldContent.MotionBlur, a vestige
        /// from when velocity was motion-blur plumbing: the resolve never uses that effect (velocity
        /// is a scene-shader MRT), and a missing MotionBlur.xnb was silently disabling TAA while the
        /// jitter gate — which never checked it — kept jittering. Lot callers add the 3D camera check;
        /// jitter additionally requires the resolve to actually be wired (TAAFunc) with the velocity
        /// and history targets allocated — the same inputs the resolve's frame contract demands.
        /// </summary>
        private static bool TaaCapable(WorldConfig cfg)
        {
            return cfg.TAA && WorldContent.TAA != null;
        }

        public void ChangeAAMode(GraphicsDevice gd)
        {
            if (Platform == null || !GameThread.IsInGameThread() || gd == null)
            {
                AAModeDirty = true;
                return;
            }

            AAModeDirty = false;

            // a hidden world must not reconfigure the shared PPXDepthEngine (it would fight the city's
            // config) - Draw() re-applies our config on visibility regain
            if (!Visible) return;
            PPXDepthEngine.ConfigOwner = this;
            var lastm = PPXDepthEngine.MSAA;
            var lasts = PPXDepthEngine.SSAA;
            var cfg = WorldConfig.Current;

            // hardware MSAA and render scale are independent and can combine
            var msaa = cfg.MSAA;                                         //0/2/4/8
            float scale = (cfg.RenderScale > 0f) ? cfg.RenderScale : 1f; //<1 upscale, 1 native, >1 supersample
            // back-compat: honor the legacy int SuperSampling at default RenderScale
            if (scale == 1f && cfg.SuperSampling > 1) scale = cfg.SuperSampling;

            // back-compat: derive MSAA/render scale from the legacy AA preset (0/1/2)
            if (msaa == 0 && scale == 1f && cfg.AA > 0)
            {
                if (cfg.AA == 1) msaa = 4;
                else scale = 2f;
            }

            // TAA supersedes MSAA (industry standard). The velocity MRT must match the scene target's sample
            // count, so scene MSAA forces a MULTISAMPLED velocity buffer — and its resolve AVERAGES fg+bg
            // velocity/depth/mask at exactly the silhouettes TAA's dilation + disocclusion depend on (mixed
            // motion vectors = edge ghosting). Uses the SAME TaaCapable predicate as the resolve wiring and
            // the jitter gate, so a missing shader can't strip MSAA while TAA never actually runs.
            // TAA now runs on both backends: the full Cosmic TAA/TAAU technique on DirectX, and the
            // simpler TAALite technique on OpenGL (TAAResolve.cs picks the technique by backend). GL's
            // ps_3_0 resolve previously produced a persistent reprojection "warble" that extensive
            // diagnosis could not pin to the inputs (velocity + packed depth were both verified correct
            // on GL) — the pragmatic fix is TAALite, a low-branching port of this project's pre-R2/
            // pre-TAAU baseline TAA that sidesteps the suspected MojoShader branch-misevaluation bug
            // class behind the warble (see TAA.fx for the full writeup).
            bool taaOn = TaaCapable(cfg) && State.CameraMode == CameraRenderMode._3D;
            // AO supersedes MSAA for the same reason, plus cost: a multisampled fp32 G-buffer is heavy,
            // and its resolve averages depth/normals across silhouettes exactly where the AO estimator
            // needs clean edges. Same predicate as the AO wiring below.
            bool aoOn = cfg.AO && cfg.AOIntensity > 0f && WorldContent.SSAO != null
                        && FSOEnvironment.Enable3D && State.CameraMode == CameraRenderMode._3D;
            if (taaOn || aoOn) msaa = 0;
            // Cosmic TAAU: the TAA resolve replaces EASU as the render-scale<1 upscaler. Must be set BEFORE
            // EnableHistoryTargets below (it sizes history to the native grid in TAAU mode).
            // Supported on ALL backends: DirectX runs TAA_Core's TAAU reconstruction; GL runs TAALite,
            // which is now upscale-general (native 1:1 is its degenerate case — see TAA.fx).
            // Temporal AA is also the super-resolution upscaler: it reconstructs the output resolution
            // whenever the input is below it (quality modes, dynamic resolution). Temporal output below
            // the window (cfg.OutputScale) runs the post chain at output size, then a spatial upscale.
            float outScale = (taaOn && cfg.OutputScale > 0f && cfg.OutputScale < 0.999f) ? cfg.OutputScale : 1f;
            // dynamic resolution: a multiplier on the user's render scale (1 when off), floored against the output
            // (no temporal upscale: the render scale IS the output, so the floor is half of it)
            float userScale = scale;
            scale = PPXDepthEngine.ApplyDynamicScale(scale, taaOn ? outScale : scale);
            _AppliedDynamicScale = PPXDepthEngine.DynamicScale;
            PPXDepthEngine.OutputScale = outScale;
            PPXDepthEngine.TAAUEnabled = taaOn;
            // Vista V3 replaces the Cosmic resolve wherever the platform can run it (D3D11 compute on
            // DirectX, GL fragment shaders elsewhere); same slots, jitter and velocity, with its own history (External).
            bool vista = taaOn && FSO.Common.Rendering.VistaUpscaler.Supported(gd);
            PPXDepthEngine.TAAHistory.External = vista;
            // mip bias under TAA. The -2 spec floor assumes anisotropic sampling, which the SM4 object
            // path now uses; if a non-SM4 (trilinear) target ever shows leaf flicker, re-blunt there.
            // (relative to the temporal output: that's the grid detail is reconstructed for)
            // OpenSO: the standard temporal-upscaler bias (FSR 2/3, DLSS): log2(render / output) - 1, so a
            // temporal resolve at any ratio (native included) samples one mip sharper than the render grid
            // and accumulates that detail over the jitter sequence.
            PPXDepthEngine.TAAMipBias = (taaOn && scale > 0f)
                ? System.Math.Max(-2f, (float)System.Math.Log(System.Math.Min(1f, scale / outScale), 2.0) - 1f) : 0f;

            PPXDepthEngine.MSAA = msaa;
            PPXDepthEngine.SSAA = scale;
            PPXDepthEngine.DynamicScaleApplies = State.CameraMode == CameraRenderMode._3D;

            // render scale is 3D-only: the 2D sprite scene is pixel-exact to the viewport, so a non-native
            // backbuffer crops it. Fold supersampling into MSAA and disable upscaling in 2D modes.
            if (State.CameraMode < CameraRenderMode._3D && PPXDepthEngine.SSAA != 1f)
            {
                if (PPXDepthEngine.SSAA > 1f)
                    PPXDepthEngine.MSAA = System.Math.Max(PPXDepthEngine.MSAA, 8);
                PPXDepthEngine.SSAA = 1f;
            }

            // supersampling resolves with the box downsample; upscaling uses the FSR bicubic
            // (box fallback when the shader is missing, e.g. non-HiDef device)
            PPXDepthEngine.SSAAFunc = (PPXDepthEngine.SSAA < 0.999f && WorldContent.FSR != null) ? FSRUpscale.Draw : SSAADownsample.Draw;

            // spatial post-AA selector (SMAA > FXAA > off); independent of TAA, which gets its own later stage
            System.Action<GraphicsDevice, RenderTarget2D> postFn = null;
            if (cfg.PostAA >= 2 && WorldContent.SMAA != null && WorldContent.SMAAAreaTex != null && WorldContent.SMAASearchTex != null)
                postFn = SMAAResolve.Draw;
            else if (cfg.PostAA >= 1 && WorldContent.FXAA != null)
                postFn = PostProcessAA.Draw;
            // TAA fallback: only substitute FXAA if the TAA effect genuinely failed to load (missing
            // content), not because of backend — GL now runs TAALite via TAAResolve.cs same as DirectX
            // runs the full TAA technique, so backend alone is no longer a reason to fall back.
            if (postFn == null && cfg.TAA && WorldContent.TAA == null && WorldContent.FXAA != null)
                postFn = PostProcessAA.Draw;
            PPXDepthEngine.PostProcessFunc = postFn;
            if (postFn != SMAAResolve.Draw) SMAAResolve.Dispose(); //free SMAA edge/weight targets when SMAA isn't the active spatial pass (reallocated on next use)

            bool taaReady = taaOn; // same predicate the MSAA force above used
            PPXDepthEngine.TAAFunc = taaReady ? (vista ? VistaResolve.Draw : TAAResolve.Draw) : null;
            if (!vista) VistaResolve.Release();
            // this world now feeds the shared history; a presenter change (city <-> lot) invalidates it
            if (taaReady) PPXDepthEngine.TAAHistory.DeclareOwner(this);

            // RCAS sharpen: optional final pass at any render scale (separate from the downscale resolve)
            bool sharpen = cfg.Sharpen > 0 && cfg.SharpenAmount > 0f && WorldContent.FSR != null;
            // TAA's history resample is a low-pass, so pair it with a modest auto-RCAS when the user
            // hasn't enabled their own sharpen (which wins untouched)
            // (not under Vista, whose resample is already sharpened: HistorySharpness)
            bool autoSharpen = !sharpen && taaReady && !vista && WorldContent.FSR != null;
            if (autoSharpen)
            {
                // key the ramp off the grid the image lives on: TAAU output is native-res, so use the
                // output height - the render-res backbuffer height overdrives RCAS at low scale
                float bbH = PPXDepthEngine.TAAUEnabled
                    ? gd.Viewport.Height * PPXDepthEngine.OutputScale
                    : (PPXDepthEngine.GetBackbuffer()?.Height ?? gd.Viewport.Height);
                // 0.25 at 1080p, ramping to 0.5 by 540p; floor 0.2 at high res
                // A/B REVERT (2026-07-11): back to main's output-res-only ramp while the 07-10
                // Ratio-scaled: TAA's history-resample low-pass GROWS with the upscale ratio, so a flat
                // display-keyed amount under-compensates heavy TAAU (sub-pixel stochastic detail — sand
                // grains, raindrops — reads blurred-over at 0.33x). Boost kept moderate (x1.5 at 0.33x,
                // ceiling 0.55): the stronger x1.8/0.6 variant drew highlight-ringing complaints.
                float upsRatio = (PPXDepthEngine.SSAA > 0f && PPXDepthEngine.SSAA < PPXDepthEngine.OutputScale)
                    ? PPXDepthEngine.OutputScale / PPXDepthEngine.SSAA : 1f;
                float upsBoost = MathHelper.Lerp(1f, 1.5f, MathHelper.Clamp((upsRatio - 1f) / 2f, 0f, 1f));
                RCASSharpen.OverrideAmount = MathHelper.Clamp(0.25f * (1080f / System.Math.Max(bbH, 1f)) * upsBoost, 0.2f, 0.55f);
            }
            else RCASSharpen.OverrideAmount = null;
            PPXDepthEngine.SharpenFunc = (sharpen || autoSharpen) ? RCASSharpen.Draw : null;

            // Dynamic resolution renders into part of targets allocated for the user's render scale, so a
            // step costs no reallocation (see PPXDepthEngine.AllocScale) - where every reader of those targets
            // handles a partial one: Vista as the upscaler (render size passed separately), motion blur. AO
            // and render-res spatial AA still read them whole, so those keep sizing the targets to the scale.
            bool subRect = vista && !aoOn && postFn == null && userScale <= outScale + 0.001f
                && FSOEnvironment.Enable3D && State.CameraMode == CameraRenderMode._3D;
            PPXDepthEngine.AllocScale = subRect ? userScale : 0f;
            if (lastm != PPXDepthEngine.MSAA || PPXDepthEngine.ScreenTargetsStale()) PPXDepthEngine.InitScreenTargets();

            // SSAO (Scalable Ambient Obscurance, SSAO.fx/AOPass.cs): aoOn decided above (it strips MSAA).
            // The velocity predicate below includes it so the G-buffer allocates at the right precision
            // (fp32 depth, never multisampled) on the first pass.
            PPXDepthEngine.AOPreciseDepth = aoOn;

            // velocity buffer for TAA / per-pixel motion blur / AO depth; 3D only, freed when all are off
            bool wantVelocity = FSOEnvironment.Enable3D && State.CameraMode == CameraRenderMode._3D
                                && (cfg.TAA || cfg.MotionBlur == 2 || cfg.VelocityDebug || aoOn);
            PPXDepthEngine.EnableVelocityTarget(wantVelocity, prepass: true);
            // Vista keeps its own history, so the Cosmic ping-pong is only allocated for Cosmic TAA
            PPXDepthEngine.EnableHistoryTargets(cfg.TAA && State.CameraMode == CameraRenderMode._3D && !vista);

            bool motionBlur3D = wantVelocity && cfg.MotionBlur == 2 && WorldContent.MotionBlur != null && cfg.MotionBlurAmount > 0f;
            PPXDepthEngine.MotionBlurFunc = motionBlur3D ? PerPixelMotionBlur.Draw : null;

            bool bloom = cfg.Bloom && cfg.BloomIntensity > 0f && WorldContent.Bloom != null;
            PPXDepthEngine.EnableBloomTargets(bloom); //allocate the mip chain only when bloom is on
            PPXDepthEngine.BloomFunc = bloom ? Utils.BloomPass.Draw : null;

            // AO target allocation + pass hook (aoOn computed above, before the velocity target)
            PPXDepthEngine.EnableAOTargets(aoOn);
            PPXDepthEngine.AOFunc = aoOn ? Utils.AOPass.Draw : null;

            // velocity visualizer overrides the whole post chain; the TAA meta debug view lives on the
            // TAA dropdown. Velocity view wins if both are on.
            Utils.TAAResolve.DebugAccum = cfg.TAADebug && taaReady && !vista;
            Utils.TAAResolve.LiteMode = cfg.TAALite;
            bool velocityDebug = wantVelocity && cfg.VelocityDebug && WorldContent.VelocityViz != null;
            PPXDepthEngine.VelocityDebugFunc = velocityDebug ? Utils.VelocityVisualizer.Draw : null;
        }

        // Post pipeline config for the 3D city/map view, which has no World/WorldState and can't drive
        // ChangeAAMode. Mirrors it (minus AO); target (re)allocation only runs on a real change.
        private static int _CityLastMSAA = -1;
        private static float _CityLastSSAA = -1f;
        private static int _CityLastW = -1, _CityLastH = -1;
        // identity token for the city view as a TAA history owner (the lot path passes its World instance)
        private static readonly object _CityTAAOwner = new object();
        public static void ConfigureCityAA(GraphicsDevice gd)
        {
            PPXDepthEngine.InitGD(gd);
            // A lot view configured the engine since the city last did. Its backbuffer can differ from
            // what the city wants in ways the cache below cannot see (AO turns MSAA off in the lot only),
            // and velocity targets allocated at the city's sample count beside a backbuffer at the lot's
            // make an invalid target: the terrain then draws nothing and only the sky shows.
            bool takeover = PPXDepthEngine.ConfigOwner != _CityTAAOwner;
            PPXDepthEngine.ConfigOwner = _CityTAAOwner;
            var cfg = WorldConfig.Current;

            var msaa = cfg.MSAA;
            float scale = (cfg.RenderScale > 0f) ? cfg.RenderScale : 1f;
            if (scale == 1f && cfg.SuperSampling > 1) scale = cfg.SuperSampling;
            if (msaa == 0 && scale == 1f && cfg.AA > 0) { if (cfg.AA == 1) msaa = 4; else scale = 2f; }

            // TAA supersedes MSAA — same rationale as ChangeAAMode: a multisampled velocity MRT resolve
            // averages edge velocity/depth/mask and corrupts TAA's dilation/disocclusion. Force the LOCAL
            // msaa (not just the engine field) so the _CityLastMSAA change-detect cache below stays coherent.
            // Runs on both backends now (see ChangeAAMode): DirectX uses the full Cosmic TAA/TAAU
            // technique, GL uses the simpler TAALite technique (picked by TAAResolve.cs).
            PPXDepthEngine.DynamicScaleApplies = true;
            bool cityTaaOn = TaaCapable(cfg);
            if (cityTaaOn) msaa = 0;
            // Cosmic TAAU in the city: enabled now that Terrain.Draw publishes the city's jitter to
            // PPXDepthEngine.TAAJitterNDC each frame (same M31/M32 convention as the lot), giving the TAAU
            // reconstruction valid sample positions here. Mirrors ChangeAAMode; set before
            // EnableHistoryTargets below (history sizes to the native grid in TAAU mode).
            // All backends: see ChangeAAMode — TAALite (GL) is upscale-general now.
            // temporal AA upscales to the output whenever the input is below it (mirrors ChangeAAMode)
            float outScale = (cityTaaOn && cfg.OutputScale > 0f && cfg.OutputScale < 0.999f) ? cfg.OutputScale : 1f;
            float cityUserScale = scale;
            scale = PPXDepthEngine.ApplyDynamicScale(scale, cityTaaOn ? outScale : scale); // dynamic resolution (1 when off)
            PPXDepthEngine.OutputScale = outScale;
            PPXDepthEngine.TAAUEnabled = cityTaaOn;
            // Vista V3 where available, mirrors ChangeAAMode
            bool vista = cityTaaOn && FSO.Common.Rendering.VistaUpscaler.Supported(gd);
            PPXDepthEngine.TAAHistory.External = vista;
            // mip bias mirrors ChangeAAMode
            PPXDepthEngine.TAAMipBias = (cityTaaOn && scale > 0f) // standard upscaler bias, see ChangeAAMode
                ? System.Math.Max(-2f, (float)System.Math.Log(System.Math.Min(1f, scale / outScale), 2.0) - 1f) : 0f;

            PPXDepthEngine.MSAA = msaa;
            PPXDepthEngine.SSAA = scale;

            PPXDepthEngine.SSAAFunc = (scale < 0.999f && WorldContent.FSR != null) ? FSRUpscale.Draw : SSAADownsample.Draw;

            System.Action<GraphicsDevice, RenderTarget2D> postFn = null;
            if (cfg.PostAA >= 2 && WorldContent.SMAA != null && WorldContent.SMAAAreaTex != null && WorldContent.SMAASearchTex != null)
                postFn = SMAAResolve.Draw;
            else if (cfg.PostAA >= 1 && WorldContent.FXAA != null)
                postFn = PostProcessAA.Draw;
            PPXDepthEngine.PostProcessFunc = postFn;
            if (postFn != SMAAResolve.Draw) SMAAResolve.Dispose(); //free SMAA edge/weight targets when SMAA isn't the active spatial pass (reallocated on next use)

            bool bloom = cfg.Bloom && cfg.BloomIntensity > 0f && WorldContent.Bloom != null;
            PPXDepthEngine.EnableBloomTargets(bloom); //allocate the mip chain only when bloom is on
            PPXDepthEngine.BloomFunc = bloom ? Utils.BloomPass.Draw : null;

            // user sharpen only - the TAA auto-sharpen is deliberately not mirrored here. Clear any
            // override left over from the lot path.
            RCASSharpen.OverrideAmount = null;
            bool sharpen = cfg.Sharpen > 0 && cfg.SharpenAmount > 0f && WorldContent.FSR != null;
            PPXDepthEngine.SharpenFunc = sharpen ? RCASSharpen.Draw : null;

            PPXDepthEngine.WithOpacity = false; //3D scene is opaque; no per-pixel opacity blend on resolve.

            // dynamic resolution into part of the targets, as ChangeAAMode (no AO in the city)
            bool citySubRect = vista && postFn == null && cityUserScale <= outScale + 0.001f;
            PPXDepthEngine.AllocScale = citySubRect ? cityUserScale : 0f;
            // re-allocate shared targets only on a real change - InitScreenTargets is expensive
            int w = gd.Viewport.Width, h = gd.Viewport.Height;
            var bb = PPXDepthEngine.GetBackbuffer();
            if (takeover || bb == null || _CityLastMSAA != msaa || (!citySubRect && _CityLastSSAA != scale) || _CityLastW != w || _CityLastH != h
                || PPXDepthEngine.ScreenTargetsStale())
            {
                PPXDepthEngine.InitScreenTargets();
                _CityLastMSAA = msaa; _CityLastSSAA = scale; _CityLastW = w; _CityLastH = h;
            }

            // velocity is camera-induced (static terrain, see Terrain.Draw); allocate AFTER
            // InitScreenTargets, which disposes the buffer. No AO in the city, so no fp32 depth either.
            PPXDepthEngine.AOPreciseDepth = false;
            bool wantVelocity = cfg.TAA || cfg.MotionBlur == 2 || cfg.VelocityDebug;
            PPXDepthEngine.EnableVelocityTarget(wantVelocity);
            PPXDepthEngine.EnableHistoryTargets(cfg.TAA && !vista);

            bool motionBlur3D = wantVelocity && cfg.MotionBlur == 2 && WorldContent.MotionBlur != null && cfg.MotionBlurAmount > 0f;
            PPXDepthEngine.MotionBlurFunc = motionBlur3D ? PerPixelMotionBlur.Draw : null;

            // Terrain.Draw applies the matching projection jitter whenever TAAFunc is set
            bool taaReady = cityTaaOn
                            && PPXDepthEngine.GetVelocityTarget() != null
                            && (PPXDepthEngine.TAAHistory.External || PPXDepthEngine.GetHistoryPrev() != null);
            PPXDepthEngine.TAAFunc = taaReady ? (vista ? VistaResolve.Draw : TAAResolve.Draw) : null;
            if (!vista) VistaResolve.Release();
            // the city now feeds the shared history; a presenter change (lot <-> city) invalidates it
            if (taaReady) PPXDepthEngine.TAAHistory.DeclareOwner(_CityTAAOwner);
            PPXDepthEngine.EnableAOTargets(false); //AO is never used in the city view
            PPXDepthEngine.AOFunc = null;

            // debug selection mirrors ChangeAAMode; velocity view wins if both
            Utils.TAAResolve.DebugAccum = cfg.TAADebug && taaReady && !vista;
            Utils.TAAResolve.LiteMode = cfg.TAALite;
            bool velocityDebug = wantVelocity && cfg.VelocityDebug && WorldContent.VelocityViz != null;
            PPXDepthEngine.VelocityDebugFunc = velocityDebug ? Utils.VelocityVisualizer.Draw : null;
        }

        public virtual void ChangedWorldConfig(GraphicsDevice gd)
        {
            //destroy any features that are no longer enabled.

            var config = WorldConfig.Current;
            if (ForceAdvLight)
            {
                config.LightingMode = Math.Max(config.LightingMode, 1);
            }
            State.DisableSmoothRotation = !config.EnableTransitions;

            if (config.AdvancedLighting)
            {
                // recreate the lightmap on an off->on transition OR a lighting-tier change - patching the
                // old Light via dirty flags kept missing tier side effects, and a one-frame rebuild on a
                // deliberate slider move is imperceptible
                if (Light == null || config.LightingMode != _lastLightingMode)
                {
                    State.AmbientLight?.Dispose();
                    State.AmbientLight = null;
                    State.DisposeLightingSpares();
                    Light?.Dispose();
                    Light = new LMapBatch(gd, 16);
                    if (Blueprint != null)
                    {
                        Light.Init(Blueprint);
                        Blueprint.Changes.SetFlag(BlueprintGlobalChanges.ROOM_CHANGED);
                        Blueprint.Changes.SetFlag(BlueprintGlobalChanges.OUTDOORS_LIGHTING_CHANGED);
                    }
                    State.Light = Light;
                }
            } else
            {
                if (Light != null)
                {
                    Light.Dispose();
                    Light = null;
                    State.Light = null;
                    if (Blueprint != null) Blueprint.Changes.SetFlag(BlueprintGlobalChanges.OUTDOORS_LIGHTING_CHANGED);
                }
                if (State.AmbientLight == null)
                    State.AmbientLight = new Texture2D(gd, 256, 256);
            }
            _lastLightingMode = config.LightingMode;

            if (Blueprint != null && !FSOEnvironment.Enable3D)
            {
                // rebuild/tear down WCRC when Shadow3D changes (mirrors SubWorldComponent.ChangedWorldConfig)
                var shad3D = (Blueprint.WCRC != null);
                if (config.Shadow3D != shad3D)
                {
                    if (Light != null && config.Shadow3D)
                    {
                        Blueprint.WCRC = new RC.WallComponentRC();
                        Blueprint.WCRC.blueprint = Blueprint;
                        Blueprint.WCRC.Generate(gd, State, false);
                    }
                    else
                    {
                        Blueprint.WCRC?.Dispose();
                        Blueprint.WCRC = null;
                    }
                    Blueprint.Changes.SetFlag(BlueprintGlobalChanges.OUTDOORS_LIGHTING_CHANGED);
                }
            }

            ChangeAAMode(gd);
        }

        public virtual ObjectComponent MakeObjectComponent(Content.GameObject obj)
        {
            return new ObjectComponent(obj);
        }

        public virtual SubWorldComponent MakeSubWorld(GraphicsDevice gd, int index)
        {
            return new SubWorldComponent(gd, index);
        }

        public BoundingBox[] SkyBounds;

        public virtual void InitSubWorlds()
        {
            float minAlt = 0;
            foreach (var height in Blueprint.Altitude)
            {
                // World-space altitude is (height - BaseAlt) * TerrainFactor * 3 — the old formula
                // subtracted BaseAlt unscaled, making the sky boxes' vertical extent wrong on any
                // lot with a nonzero base altitude.
                var alt = (height - Blueprint.BaseAlt) * Blueprint.TerrainFactor * 3;
                if (alt < minAlt)
                {
                    minAlt = alt;
                }
            }
            // The city backdrop around the lot can dip well below the lot's own lowest point (sloped
            // city terrain) — extend the boxes downward so down-angled views of that lower ground
            // still count as "background visible".
            minAlt -= 100;

            BoundingBox overall = new BoundingBox(new Vector3(0, minAlt, 0), new Vector3(Blueprint.Width * 3, 1000, Blueprint.Height * 3));
            foreach (var world in Blueprint.SubWorlds)
            {
                world.UpdateBounds();
                overall = BoundingBox.CreateMerged(overall, world.Bounds);
            }
            //update sky bounding box edge

            SkyBounds = new BoundingBox[4];
            SkyBounds[0] = new BoundingBox(new Vector3(overall.Min.X - 1, overall.Min.Y, overall.Min.Z), new Vector3(overall.Min.X, overall.Max.Y, overall.Max.Z));
            SkyBounds[1] = new BoundingBox(new Vector3(overall.Min.X, overall.Min.Y, overall.Min.Z - 1), new Vector3(overall.Max.X, overall.Max.Y, overall.Min.Z));
            SkyBounds[2] = new BoundingBox(new Vector3(overall.Min.X, overall.Min.Y, overall.Max.Z), new Vector3(overall.Max.X, overall.Max.Y, overall.Max.Z + 1));
            SkyBounds[3] = new BoundingBox(new Vector3(overall.Max.X, overall.Min.Y, overall.Min.Z), new Vector3(overall.Max.X + 1, overall.Max.Y, overall.Max.Z));
        }

        public int PreloadProgress;
        public int PreloadObjProgress;
        private Queue<PreloadCheckpoint> PreloadCheckpoints = new Queue<PreloadCheckpoint>();

        private struct PreloadCheckpoint
        {
            public int Checkpoint;
            public Action Action;

            public PreloadCheckpoint(Action action)
            {
                Checkpoint = AssetStreaming.GetCheckpoint();
                Action = action;
            }

            public bool TryRun()
            {
                if (AssetStreaming.IsCheckpointMet(Checkpoint))
                {
                    Action();
                    return true;
                }

                return false;
            }
        }

        private void ProcessPreloadCheckpoints(Func<bool> shouldReturn)
        {
            while (PreloadCheckpoints.Count > 0 && !shouldReturn() && PreloadCheckpoints.Peek().TryRun())
            {
                PreloadCheckpoints.Dequeue();
            }
        }

        public bool Preload(GraphicsDevice gd)
        {
            var watch = new Stopwatch();
            watch.Start();

            bool shouldReturn()
            {
                if (watch.ElapsedMilliseconds > 16)
                {
                    watch.Stop();
                    return true;
                }

                return false;
            }

            if (PreloadProgress == 0)
            {
                var done = 0;
                for (int i = PreloadObjProgress; i < Blueprint.Objects.Count; i++)
                {
                    var obj = Blueprint.Objects[i];
                    obj.Preload(gd, State);
                    PreloadObjProgress++;
                    if (done++ >= 6 && shouldReturn()) return false;
                }

                for (int i=0; i<Blueprint.Avatars.Count; i++)
                {
                    Blueprint.Avatars[i].Preload(gd, State);
                }

                State._2D.PreciseZoom = State.PreciseZoom;
                State.OutsideColor = Blueprint.OutsideColor;
                State.PrepareLighting();
                State._2D.Begin(this.State.Camera2D);

                Blueprint.Changes.Preload(gd, State);

                PreloadCheckpoints.Enqueue(new PreloadCheckpoint(() =>
                {
                    State.PrepareLighting();
                    Blueprint.Changes.PreDraw(gd, State);
                }));

                PreloadProgress = 1;
                PreloadObjProgress = 0;
            }

            for (int i= PreloadProgress-1; i<Blueprint.SubWorlds.Count; i++)
            {
                ProcessPreloadCheckpoints(shouldReturn);
                var world = Blueprint.SubWorlds[i];
                for (int j = PreloadObjProgress; j < world.Blueprint.Objects.Count; j++)
                {
                    var obj = world.Blueprint.Objects[j];
                    obj.Preload(gd, State);
                    PreloadObjProgress++;
                    if (shouldReturn()) return false;
                }


                world.State._2D = State._2D;
                world.Blueprint.Changes.Preload(gd, world.State);

                PreloadCheckpoints.Enqueue(new PreloadCheckpoint(() =>
                {
                    world.PreDraw(gd, State);
                }));

                PreloadProgress++;
                PreloadObjProgress = 0;
            }

            ProcessPreloadCheckpoints(shouldReturn);

            return PreloadCheckpoints.Count == 0;
        }

        public override void Dispose()
        {
            base.Dispose();
            State.AmbientLight?.Dispose();
            State.OutsidePx.Dispose();
            State.DisposeLightingSpares();
            Light?.Dispose();
            Platform?.Dispose();
            State.Rooms.Dispose();
            if (State._2D != null && !(this is SubWorldComponent)) State._2D.Dispose();
            if (Blueprint != null)
            {
                foreach (var world in Blueprint.SubWorlds)
                {
                    world.Dispose();
                }
                foreach (var obj in Blueprint.Objects)
                {
                    obj.Dispose();
                }
                foreach (var particle in Blueprint.Particles)
                {
                    particle.Dispose();
                }
                foreach (var particle in Blueprint.ObjectParticles)
                {
                    particle.Dispose();
                }
                Blueprint.Terrain?.Dispose();
                Blueprint.RoofComp?.Dispose();
            }
            GraphicsModeControl.ModeChanged -= SetGraphicsMode;
        }
    }
}
