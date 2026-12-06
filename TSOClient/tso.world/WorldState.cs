using System;
using FSO.Common.Rendering.Framework.Camera;
using Microsoft.Xna.Framework;
using FSO.LotView.Utils;
using Microsoft.Xna.Framework.Graphics;
using FSO.LotView.Components;
using FSO.LotView.LMap;
using FSO.Common.Utils;
using FSO.Common;
using FSO.LotView.Platform;
using FSO.LotView.Model;
using FSO.LotView.Utils.Camera;

namespace FSO.LotView
{
    public struct WorldStateCameraInfo
    {
        public readonly float GroundDistance;
        public readonly bool IsIndoors;

        public WorldStateCameraInfo(float groundDistance, bool isIndoors)
        {
            GroundDistance = groundDistance;
            IsIndoors = isIndoors;
        }
    }

    /// <summary>
    /// Holds state information retaining to world.
    /// </summary>
    public class WorldState 
    {
        private World World;
        public GraphicsDevice Device;
        public BlueprintChanges Changes; //also in Blueprint, but mirrored here for easy access
        public IWorldPlatform Platform;
        public CameraRenderMode CameraMode = CameraRenderMode._2D;
        public delegate Vector3 ProjectDelegate(Vector2 pos, sbyte floor = -1);
        public ProjectDelegate ProjectTilePos;
        public float FramePerDraw;
        public int FramesSinceLastDraw;

        // local player's persist id, mirrored from the VM each frame. Render-side only: gates
        // draw/pick of per-client-private entities (VMEntity.PrivateToPersistID), never simulation.
        public uint? PrivacyUID;
        private System.Diagnostics.Stopwatch _InterpClock; // real-time clock for render interpolation

        private bool _DisableSmoothRotation;
        public bool DisableSmoothRotation
        {
            get => _DisableSmoothRotation || RenderingThumbnail;
            set
            {
                Cameras.DisableTransitions = value;
                _DisableSmoothRotation = value;
            }
        }

        private bool _RenderingThumbnail;
        public bool RenderingThumbnail
        {
            get => _RenderingThumbnail;
            set
            {
                Cameras.DisableTransitions = value;
                _RenderingThumbnail = value;
            }
        }

        public bool TransitioningToCity => (CameraMode == CameraRenderMode._3D && Cameras.ExternalTransitionActive() && Cameras.GetExternalTransition().Percent > 0.5f);

        /// <summary>
        /// Creates a new WorldState instance.
        /// </summary>
        /// <param name="device">A GraphicsDevice used for rendering.</param>
        /// <param name="worldPxWidth">Width of world in pixels.</param>
        /// <param name="worldPxHeight">Height of world in pixels.</param>
        /// <param name="world">A World instance.</param>
        public WorldState(GraphicsDevice device, float worldPxWidth, float worldPxHeight, World world)
        {
            this.Device = device;
            this.World = world;
            this.FramePerDraw = 30f* FSOEnvironment.DeltaTime;
            this.Cameras = new CameraControllers(device, this);
            Rooms = new GPURoomMaps(device);
            WorldSpace = new WorldSpace(worldPxWidth, worldPxHeight, this);
            SetDimensions(new Vector2(worldPxWidth, worldPxHeight));
            Zoom = WorldZoom.Near;
            DisableSmoothRotation = true;
            Rotation = WorldRotation.TopLeft;
            DisableSmoothRotation = false;
            Level = 1;
        }

        public void SetCameraType(World world, CameraControllerType type, float transitionTime = -1)
        {
            CameraMode = (type == CameraControllerType._2D) ? CameraRenderMode._2D : CameraRenderMode._3D;
            Cameras.SetCameraType(world, type, transitionTime);
            InvalidateCamera();
        }

        public void ForceCamera(CameraControllerType type)
        {
            CameraMode = (type == CameraControllerType._2D) ? CameraRenderMode._2D : CameraRenderMode._3D;
            Cameras.ForceCamera(this, type);
            InvalidateCamera();
        }

        public void UpdateInterpolation()
        {
            // advance by real elapsed time - frame counting stutters when frames aren't evenly spaced (high refresh)
            if (_InterpClock == null) _InterpClock = System.Diagnostics.Stopwatch.StartNew();
            double dt = _InterpClock.Elapsed.TotalSeconds;
            _InterpClock.Restart();
            if (dt > 0.25) dt = 0.25; // clamp big hitches (load / alt-tab)
            FramePerDraw = (float)(30.0 * dt * SimSpeed);
            FramesSinceLastDraw = 0;
        }

        public virtual void SetDimensions(Vector2 dim)
        {
            Cameras.SetDimensions(dim);
            //WorldCamera.ViewDimensions = dim;
            WorldSpace.SetDimensions(dim);
        }
        
        // used for culling - updated just before draw.
        public Matrix ViewProjection;
        // previous-frame view*projection, for motion vectors. Captured on the first PrepareCulling
        // call each frame; kept UN-jittered so TAA jitter doesn't read as motion in the velocity buffer.
        public Matrix PreviousViewProjection;
        private bool _PrevVPValid;
        private Matrix _PrevVPUnjit;
        // TAA sub-pixel jitter (NDC), set by World.PreDraw (Halton); applied to Projection.M31/M32
        public Vector2 TAAJitter;
        // frame counter for the Halton sample index
        public int TAAFrameIndex;
        // reset once per frame in BeginFrameForVelocity - only the first of the many PrepareCulling calls
        // per frame may capture the prev VP, or velocity collapses to zero
        private bool _PrevVPCapturedThisFrame;
        public void BeginFrameForVelocity() { _PrevVPCapturedThisFrame = false; }
        public BoundingFrustum Frustum;
        public Rectangle WorldRectangle;

        public void PrepareCamera()
        {
            var pxOffset = -WorldSpace.GetScreenOffset();
            var tileOffset = CenterTile;

            _2D.SetScroll(pxOffset);
            PrepareCulling(pxOffset);
        }

        public void PrepareCulling(Vector2 pxOffset)
        {
            var size = new Vector2(_2D.LastWidth, _2D.LastHeight);
            var mainBd = WorldSpace.GetScreenFromTile(CenterTile);
            var diff = pxOffset - mainBd;
            WorldRectangle = new Rectangle((pxOffset).ToPoint(), size.ToPoint());
            if (PreciseZoom != 1)
            {
                var newSize = WorldRectangle.Size.ToVector2() / PreciseZoom;
                WorldRectangle.Location -= ((newSize - WorldRectangle.Size.ToVector2()) / 2f).ToPoint();
                WorldRectangle.Size = newSize.ToPoint();
            }

            var view = View;
            var newVP = view * Projection;
            var newVPUnjit = view * ProjectionUnjittered; // jitter-free, for the velocity pass's previous VP
            // only the first PrepareCulling call each frame captures the prev VP (see _PrevVPCapturedThisFrame)
            if (!_PrevVPCapturedThisFrame)
            {
                PreviousViewProjection = _PrevVPValid ? _PrevVPUnjit : newVPUnjit;
                _PrevVPUnjit = newVPUnjit;
                _PrevVPValid = true;
                _PrevVPCapturedThisFrame = true;
                // Uniform camera-zoom jacobian for the TAA resolve (the C#-side first step of TSR's
                // per-pixel reprojection field): the per-frame screen-scale change at the camera target,
                // measured between the two unjittered VPs. Published on the first capture so resolve N
                // sees the N-1 -> N delta (same-frame contract as the velocity buffer).
                Utils.TAAResolve.ZoomJacobianUV = ComputeZoomJacobian(PreviousViewProjection, newVPUnjit);
            }
            ViewProjection = newVP;
            Frustum = new BoundingFrustum(ViewProjection);
        }

        /// <summary>
        /// Per-axis screen-scale change per frame at the camera target: J = 1 - prevScale/currScale,
        /// measured by projecting the target and unit offsets along the camera right/up axes through
        /// both unjittered view-projections. Exact for projection-scale zoom; exact at the focus plane
        /// for the 3D camera's dolly zoom; ~0 for pans/orbits. Clamped small — a real zoom moves a few
        /// percent per frame, anything larger is a cut (history invalidation owns those).
        /// </summary>
        private Vector2 ComputeZoomJacobian(Matrix prevVP, Matrix currVP)
        {
            var t = Camera.Target;
            var invView = Matrix.Invert(View);
            var right = Vector3.Normalize(invView.Right);
            var up = Vector3.Normalize(invView.Up);
            var c0 = ProjectNDC(currVP, t);
            var p0 = ProjectNDC(prevVP, t);
            var j = new Vector2(
                AxisJacobian(p0, ProjectNDC(prevVP, t + right), c0, ProjectNDC(currVP, t + right)),
                AxisJacobian(p0, ProjectNDC(prevVP, t + up), c0, ProjectNDC(currVP, t + up)));
            j.X = MathHelper.Clamp(j.X, -0.05f, 0.05f);
            j.Y = MathHelper.Clamp(j.Y, -0.05f, 0.05f);
            return j;
        }

        private static float AxisJacobian(Vector2 p0, Vector2 p1, Vector2 c0, Vector2 c1)
        {
            float dPrev = (p1 - p0).Length();
            float dCurr = (c1 - c0).Length();
            if (!(dCurr > 1e-6f) || float.IsNaN(dPrev) || float.IsInfinity(dPrev)) return 0f;
            float jac = 1f - dPrev / dCurr;
            return (float.IsNaN(jac) || float.IsInfinity(jac)) ? 0f : jac;
        }

        private static Vector2 ProjectNDC(Matrix vp, Vector3 p)
        {
            var v = Vector4.Transform(new Vector4(p, 1f), vp);
            if (Math.Abs(v.W) < 1e-6f) return new Vector2(float.NaN, float.NaN);
            return new Vector2(v.X / v.W, v.Y / v.W);
        }

        /// <summary>
        /// Gets the camera used by this WorldState instance.
        /// </summary>
        public virtual ICamera Camera 
        {
            get { return Cameras; } // WorldCamera;
        }

        public virtual WorldCamera Camera2D
        {
            get { return Cameras.Camera2D.Camera; }
        }

        public WorldCamera3D Camera3D
        {
            get { return Cameras.Camera3D.Camera; }
        }

        // new camera stuff
        public CameraControllers Cameras;
        public Matrix View => Cameras.View;
        public Matrix Projection
        {
            get
            {
                var p = Cameras.Projection;
                // jitter at the getter, so consumers that compute view*Projection themselves also get it.
                // Projection-agnostic NDC translation (not a raw M31/M32 offset): during the 2D<->3D camera
                // transition Cameras.Projection is a lerp of an ortho and a perspective matrix, on which an
                // M31/M32-only jitter is depth-dependent and blows up (the "accentuated/drifted" transition
                // jitter). Bit-identical to the old path once the camera settles into pure perspective.
                return FSO.Common.Utils.PPXDepthEngine.JitterProjection(p, TAAJitter);
            }
        }

        // un-jittered projection: velocity shaders must compute motion from un-jittered clip positions,
        // or TAA jitter leaks into the velocity buffer
        public Matrix ProjectionUnjittered => Cameras.Projection;

        public bool ObjectIDMode;
        public WorldSpace WorldSpace;
        public _2DWorldBatch _2D;
        public LMapBatch Light;
        public Texture2D AmbientLight;
        public Texture2D OutsidePx;

        // OpenSO: lighting uploads without stalls. Overwriting a texture the GPU may still be reading makes
        // macOS's GL wait for it (10-30 ms per upload, once per lot on an outdoor light change), so each update
        // goes into a spare and is swapped in; both textures are bound per draw from these fields. Unchanged
        // data is not uploaded at all.
        private readonly System.Collections.Generic.List<Texture2D> _AmbientSpares = new System.Collections.Generic.List<Texture2D>();
        private readonly System.Collections.Generic.List<Texture2D> _OutsideSpares = new System.Collections.Generic.List<Texture2D>();
        private Color[] _LastAmbient;
        private Color _LastOutside;
        private bool _HasLastOutside;
        private Texture2D _AmbientUploaded, _OutsideUploaded; // what the last data went into (a recreated texture is blank)
        private const int LightSpares = 2; // with the live texture, three in rotation: one per frame in flight

        public void UploadLighting(Color outside, Color[] roomColors)
        {
            if (OutsidePx != null && !(_HasLastOutside && _LastOutside == outside && OutsidePx == _OutsideUploaded))
            {
                OutsidePx = Rotate(OutsidePx, _OutsideSpares, new Color[] { outside });
                _OutsideUploaded = OutsidePx;
                _LastOutside = outside; _HasLastOutside = true;
            }
            if (AmbientLight != null && roomColors != null)
            {
                int n = System.Math.Min(roomColors.Length, AmbientLight.Width * AmbientLight.Height);
                bool same = AmbientLight == _AmbientUploaded && _LastAmbient != null && _LastAmbient.Length == roomColors.Length;
                if (same) for (int i = 0; i < n; i++) if (_LastAmbient[i] != roomColors[i]) { same = false; break; }
                if (!same)
                {
                    AmbientLight = Rotate(AmbientLight, _AmbientSpares, roomColors);
                    _AmbientUploaded = AmbientLight;
                    _LastAmbient = (Color[])roomColors.Clone();
                }
            }
        }

        private Texture2D Rotate(Texture2D live, System.Collections.Generic.List<Texture2D> spares, Color[] data)
        {
            // spares made for an older texture (the world swapped it out, e.g. a lighting mode change) are dropped
            spares.RemoveAll(t => { bool stale = t.IsDisposed || t.Width != live.Width || t.Height != live.Height || t.Format != live.Format; if (stale && !t.IsDisposed) t.Dispose(); return stale; });
            Texture2D next;
            if (spares.Count < LightSpares) next = new Texture2D(live.GraphicsDevice, live.Width, live.Height, false, live.Format);
            else { next = spares[0]; spares.RemoveAt(0); }
            next.SetData(data);
            spares.Add(live);
            return next;
        }

        public void DisposeLightingSpares()
        {
            foreach (var t in _AmbientSpares) t.Dispose();
            foreach (var t in _OutsideSpares) t.Dispose();
            _AmbientSpares.Clear(); _OutsideSpares.Clear();
            _LastAmbient = null; _HasLastOutside = false;
        }
        public GPURoomMaps Rooms;
        public Color OutsideColor; //temporary to give this to terrain component. in future it will use ambient light texture
        public bool DynamicCutaway;
        public float SimSpeed = 1f;
        public Vector3 LightingAdjust = Vector3.One;

        // new objects
        public WorldArchitecture Architecture;
        public WorldEntities Entities;

        public bool ForceImmediate;

        public AvatarComponent ScrollAnchor;

        private int _WorldSize;

        /// <summary>
        /// Gets or sets size of world.
        /// </summary>
        public int WorldSize
        {
            get {
                return _WorldSize;
            }
            set {
                _WorldSize = value;
                if (Camera2D != null) Camera2D.WorldSize = value;
                InvalidateWorldSize();
            }
        }

        public bool DrawRoofs;

        public int SilentBuildMode
        {
            get { return _BuildMode; }
            set { _BuildMode = value; }
        }

        private int _BuildMode;
        public int BuildMode
        {
            get
            {
                return _BuildMode;
            }
            set
            {
                if (_BuildMode != value) World.InvalidateFloor();
                _BuildMode = value;
            }
        }

        /// <summary>
        /// What level is being displayed
        /// </summary>
        private sbyte _Level;
        public sbyte Level
        {
            get { return _Level; }
            set { _Level = value; World.InvalidateFloor(); }
        }

        /// <summary>
        /// Set level without invalidating.
        /// </summary>
        public sbyte SilentLevel
        {
            get { return _Level; }
            set { _Level = value; }
        }

        private float _PreciseZoom = 1f;
        public float PreciseZoom
        {
            get { return _PreciseZoom; }
            set { _PreciseZoom = value; InvalidatePreciseZoom(); }
        }

        public float SilentPreciseZoom
        {
            get { return _PreciseZoom; }
            set { _PreciseZoom = value; InvalidateCamera(); }
        }

        /// <summary>
        /// What zoom level is being displayed
        /// </summary>
        private WorldZoom _Zoom;
        public WorldZoom Zoom {
            get{ return _Zoom; }
            set{ var old = _Zoom; _Zoom = value; if (value != old) InvalidateZoom(); }
        }

        /// <summary>
        /// Set zoom without invalidating.
        /// </summary>
        public WorldZoom SilentZoom
        {
            get { return _Zoom; }
            set { _Zoom = value;}
        }

        /// <summary>
        /// What rotation is being displayed
        /// </summary>
        private WorldRotation _Rotation;
        public WorldRotation Rotation {
            get { return _Rotation; }
            set { SetRotation(value); InvalidateRotation();  }
        }

        public virtual WorldRotation CutRotation {
            get { return Cameras.ActiveCamera.CutRotation; }
        }

        /// <summary>
        /// Set rotation without invalidating.
        /// </summary>
        public WorldRotation SilentRotation
        {
            get { return _Rotation; }
            set { _Rotation = value; }
        }

        private void SetRotation(WorldRotation rot)
        {
            Cameras.Camera2D.SetRotation(this, rot);
        }

        /// <summary>
        /// Draw entities even if they are out of world. (for thumbnails)
        /// </summary>
        public bool DrawOOB;

        private Vector2 _CenterTile = Vector2.Zero;
        public Vector2 CenterTile
        {
            get { return _CenterTile; }
            set { _CenterTile = value; InvalidateScroll(); }
        }

        protected void InvalidateZoom()
        {
            WorldSpace.Invalidate();
            InvalidateCamera();
            World.InvalidateZoom();
        }

        protected void InvalidatePreciseZoom()
        {
            InvalidateCamera();
            World.InvalidatePreciseZoom();
        }

        protected void InvalidateRotation()
        {
            WorldSpace.Invalidate();
            InvalidateCamera();
            World.InvalidateRotation();
        }

        protected void InvalidateScroll()
        {
            WorldSpace.Invalidate();
            InvalidateCamera();
            World.InvalidateScroll();
        }

        protected void InvalidateWorldSize()
        {
            var edge = _WorldSize + 1.0f;
            var radius = WorldSpace.WorldUnitsPerTile * (edge / 2.0f);
            var opposite = (float)Math.Cos(MathHelper.ToRadians(30.0f)) * radius;

            //is this even used?
            Camera.Position = new Vector3(radius * 2, opposite, radius * 2);
            Camera.Target = new Vector3(radius, 0.0f, radius);

            //Center point of the center most tile
            //CenterTile = new Vector2((_WorldSize / 2.0f), (_WorldSize / 2.0f));
            InvalidateCamera();
        }


        public virtual void InvalidateCamera()
        {
            Cameras.InvalidateCamera(this);
        }

        public Ray CameraRayAtScreenPos(Vector2 pos, sbyte level = -1)
        {
            if (level == -1) level = Level;
            //pos *= new Vector2(FSOEnvironment.DPIScaleFactor);
            var sPos = new Vector3(pos, 0);

            // OpenSO: un-jittered, or the TAA jitter moves the picked point every frame (a held object
            // that isn't snapped to a tile follows that point, and visibly shook with it).
            var p1 = Device.Viewport.Unproject(sPos, ProjectionUnjittered, View, Matrix.Identity);
            sPos.Z = 1;
            var p2 = Device.Viewport.Unproject(sPos, ProjectionUnjittered, View, Matrix.Identity);
            var dir = p2 - p1;
            dir.Normalize();
            var ray = new Ray(p1, p2 - p1);
            ray.Direction.Normalize();
            ray.Position -= new Vector3(0, (level - 1) * 2.95f * 3, 0);
            return ray;
        }

        public WorldStateCameraInfo CameraInfo()
        {
            if (CameraMode != CameraRenderMode._3D)
            {
                // Use the zoom level and precise zoom to estimate camera height

                int zoomDist = 3;

                switch (Zoom)
                {
                    case WorldZoom.Near:
                        zoomDist = 0;
                        break;
                    case WorldZoom.Medium:
                        zoomDist = 1;
                        break;
                    case WorldZoom.Far:
                        zoomDist = 3;
                        break;
                }

                // TODO: alter with smooth zoom
                return new WorldStateCameraInfo(15 + zoomDist * 40 * (1 / PreciseZoom), false);
            }
            else
            {
                var pos = Camera.Position;
                float dist = Math.Max(0, pos.Y - (Cameras.ActiveCamera as CameraController3D)?.CamHeight ?? 0);
                if (CameraMode == CameraRenderMode._3D && Cameras.ExternalTransitionActive())
                {
                    float pct = (float)Math.Pow(Cameras.GetExternalTransition().Percent, 10);
                    dist = 500 * pct + dist * (1 - pct);
                }

                var tilePos = pos / WorldSpace.WorldUnitsPerTile;
                tilePos = new Vector3(tilePos.X, tilePos.Z, tilePos.Y);
                return new WorldStateCameraInfo(dist, World.Architecture.Blueprint.IsIndoorsPrecise(tilePos));
            }
        }

        public Vector2 Project2DCenterTile(Vector3 pos)
        {
            var ray = CameraRayAtScreenPos(WorldSpace.WorldPx / 2);
            ray.Position = new Vector3(pos.X, pos.Z, pos.Y);

            if (pos.Z < 0) ray.Direction *= -1;
            var groundPlane = new Plane(new Vector3(0, 1, 0), 0);
            var t = ray.Intersects(groundPlane);
            if (t == null) return new Vector2(pos.X, pos.Y);
            else
            {
                var result = ray.Position + ray.Direction * t.Value;
                return new Vector2(result.X, result.Z);
            }
        }

        public Matrix? WallOffsetView;
        public Vector2 GetWallOffset()
        {
            if (CameraMode == CameraRenderMode._2D)
            {
                var fd = Camera2D.FrontDirection();
                return new Vector2(fd.X, fd.Z) / -6;
            }
            var vd = WallOffsetView ?? View;
            vd.M41 = 0; vd.M42 = 0; vd.M43 = 0;

            var transform = Vector3.Transform(new Vector3(1, 0, 0), vd);
            var xz = new Vector2(transform.Z, transform.X);
            xz.Normalize();
            xz *= 1.7f;
            xz = Vector2.Clamp(xz, new Vector2(-1, -1), new Vector2(1, 1));
            xz *= -0.15f / 2;
            return xz;
        }

        public Vector2 GetFrontDirection()
        {
            if (CameraMode == CameraRenderMode._2D)
            {
                var fd = Camera2D.FrontDirection();
                return new Vector2(fd.X, fd.Z);
            }
            var vd = View;
            vd.M41 = 0; vd.M42 = 0; vd.M43 = 0;

            var transform = Vector3.Transform(new Vector3(1, 0, 0), vd);
            var xz = new Vector2(transform.Z, transform.X);
            xz.Normalize();
            return xz;
        }

        public virtual void PrepareLighting(WorldState wallOffsetProvider = null)
        {
            if (wallOffsetProvider == null) wallOffsetProvider = this;
            var adv = (Light?.LightMap) ?? OutsidePx;
            var advDir = (Light?.LightMapDirection) ?? TextureGenerator.GetDefaultAdv(Device);
            var amb = AmbientLight ?? TextureGenerator.GetPxWhite(Device);

            foreach (var effect in WorldContent.LightEffects)
            {
                effect.AdvancedLight = adv;
                effect.AdvancedDirection = advDir;


                if (Light?.Blueprint != null)
                {
                    Color minOut = Light.Blueprint.MinOut;
                    minOut.A = 255;
                    Blueprint.SetLightColor(effect, OutsideColor, minOut);
                }
            }

            WorldContent._2DWorldBatchEffect.ambientLight = amb;
            //var frontDir = WorldCamera.FrontDirection();
            Vector2 lightOffset;
            if (Light != null)
            {

                lightOffset = -wallOffsetProvider.GetWallOffset() * 6 / (6f * (Light.Blueprint.Width - 2)); //new Vector2(frontDir.X / (6 * (Light.Blueprint.Width - 2)), frontDir.Z / (6 * (Light.Blueprint.Width - 2)));
                lightOffset *= Light.InvMapLayout;
                Light.SetMapLayout(3, 2);
            }
            else
            {
                lightOffset = -wallOffsetProvider.GetWallOffset() * 6 / (6f * 75); //new Vector2(frontDir.X / (6 * 75), frontDir.Z / (6 * 75));
            }

            foreach (var effect in WorldContent.LightEffects)
            {
                if (effect is Effects.GrassEffect) effect.LightOffset = new Vector2();
                else effect.LightOffset = lightOffset;
                effect.LightingAdjust = LightingAdjust;
            }

            WorldContent._2DWorldBatchEffect.MaxFloor = (float)Level-0.999f;
        }

        public void ClearLighting(bool indoors)
        {
            var adv = (indoors)?OutsidePx: TextureGenerator.GetPxWhite(Device);
            var amb = TextureGenerator.GetPxWhite(Device);
            //if (indoors) adv = amb;

            foreach (var effect in WorldContent.LightEffects)
            {
                effect.AdvancedLight = adv;
                effect.LightingAdjust = LightingAdjust;
            }
            WorldContent._2DWorldBatchEffect.ambientLight = amb;
            //WorldContent._2DWorldBatchEffect.Parameters["ambientLight"].SetValue(amb);
        }
    }

    /// <summary>
    /// Holds information about the world space and drawing numbers.
    /// </summary>
    public class WorldSpace
    {
        public const float WorldUnitsPerTile = 3f;

        /// <summary>
        /// How big is a tile in 2D space
        /// </summary>
        public float TilePxHeight = 0.0f;
        public float TilePxWidth = 0.0f;

        public float TilePxHeightHalf = 0.0f;
        public float TilePxWidthHalf = 0.0f;

        public float CadgeWidth;
        public float CadgeHeight;
        public float CadgeBaseLine;
        public float TerrainHeight;

        public float TileSin60;
        public float TileSin30;

        /// <summary>
        /// How big is the world view area in pixels
        /// </summary>
        public float WorldPxWidth;
        public float WorldPxHeight;
        public Vector2 WorldPx => new Vector2(WorldPxWidth, WorldPxHeight);
        public float OneUnitDistance;

        private WorldState State;

        /// <summary>
        /// Creates a new WorldSpace instance.
        /// </summary>
        /// <param name="worldPxWidth">Width of world in pixels.</param>
        /// <param name="worldPxHeight">Height of world in pixels.</param>
        /// <param name="state">WorldState instance.</param>
        public WorldSpace(float worldPxWidth, float worldPxHeight, WorldState state)
        {
            this.State = state;
            this.WorldPxWidth = worldPxWidth;
            this.WorldPxHeight = worldPxHeight;
        }

        public void SetDimensions(Vector2 dim)
        {
            WorldPxWidth = dim.X;
            WorldPxHeight = dim.Y;
        }

        public Vector2 GetPointScreenOffset()
        {
            var centerPos = GetScreenFromTile(State.CenterTile);
            var result = new Vector2(-centerPos.X, -centerPos.Y);
            result.X += (WorldPxWidth / 2.0f);
            result.Y += (WorldPxHeight / 2.0f);
            return result;
        }

        /// <summary>
        /// Gets the offset for the screen based on the scroll position
        /// </summary>
        /// <returns></returns>
        public Vector2 GetScreenOffset()
        {
            var result = GetPointScreenOffset();
            result.Y -= CadgeBaseLine;
            result.X -= (CadgeWidth / 2.0f);

            switch (State.Rotation)
            {
                case WorldRotation.TopLeft:
                    result.Y += TilePxHeightHalf;
                    break;
                case WorldRotation.TopRight:
                    result.X -= TilePxWidthHalf;
                    break;
                case WorldRotation.BottomRight:
                    result.Y -= TilePxHeightHalf;
                    break;
                case WorldRotation.BottomLeft:
                    result.X += TilePxWidthHalf;
                    break;
            }

            result.X = (float)Math.Round(result.X);
            result.Y = (float)Math.Round(result.Y);

            return result;
        }



        /// <summary>
        /// Gets indices of a tile given a position with a scroll offset.
        /// </summary>
        /// <param name="pos">The position of the tile.</param>
        /// <returns>Indices of tile at position.</returns>
        public Vector2 GetTileAtPosWithScroll(Vector2 pos)
        {
            return State.CenterTile + GetTileFromScreen(pos - new Vector2((WorldPxWidth / 2.0f), (WorldPxHeight / 2.0f)-TerrainHeight*(State.Level-1)));
        }

        /// <summary>
        /// Gets indices of a tile given a position without a scroll offset.
        /// </summary>
        /// <param name="pos">The position of the tile.</param>
        /// <returns>Indices of tile at position.</returns>
        public Vector2 GetTileFromScreen(Vector2 pos) //gets floor tile at a screen position w/o scroll
        {
            Vector2 result = new Vector2();
            switch (State.Rotation)
            {
                case WorldRotation.TopLeft:
                    result.Y = (pos.Y / TilePxHeightHalf - pos.X / TilePxWidthHalf) / 2;
                    result.X = result.Y + pos.X / TilePxWidthHalf;
                    break;
                case WorldRotation.TopRight:
                    result.Y = (- pos.Y / TilePxHeightHalf - pos.X / TilePxWidthHalf) / 2;
                    result.X = -result.Y - pos.X / TilePxWidthHalf;
                    break;
                case WorldRotation.BottomRight:
                    result.Y = (-pos.Y / TilePxHeightHalf + pos.X / TilePxWidthHalf) / 2;
                    result.X = result.Y - pos.X / TilePxWidthHalf;
                    break;
                case WorldRotation.BottomLeft:
                    result.Y = (pos.Y / TilePxHeightHalf + pos.X / TilePxWidthHalf) / 2;
                    result.X = pos.X / TilePxWidthHalf - result.Y;
                    break;
            }
            return result;
        }

        /// <summary>
        /// Get screen coordinates from a tile coordinate without applying a scroll offset.
        /// </summary>
        /// <param name="tile">The tile to get screen coordinates from.</param>
        /// <returns>Tile's position in screen coordinates.</returns>
        public Vector2 GetScreenFromTile(Vector2 tile)
        {
            return GetScreenFromTile(new Vector3(tile.X, tile.Y, 0.0f));
        }

        /// <summary>
        /// Get screen coordinates from a tile coordinate with a scroll offset.
        /// </summary>
        /// <param name="tile">The tile to get screen coordinates from.</param>
        /// <returns>Tile's position in screen coordinates.</returns>
        public Vector2 GetScreenFromTile(Vector3 tile)
        {
            var screenx = 0.0f;
            var screeny = 0.0f;
            switch (State.Rotation)
            {
                case WorldRotation.TopLeft:
                    screenx = ((tile.X - tile.Y) * TilePxWidthHalf);
                    screeny = ((tile.X + tile.Y) * TilePxHeightHalf)-(tile.Z*OneUnitDistance*(float)Math.Cos(Math.PI/6));
                    break;
                case WorldRotation.TopRight:
                    /**as y gets bigger pxX gets smaller
                    as x gets bigger pxY gets bigger**/
                    screenx = ((- tile.X - tile.Y) * TilePxWidthHalf);
                    screeny = ((tile.X - tile.Y) * TilePxHeightHalf) - (tile.Z * OneUnitDistance * (float)Math.Cos(Math.PI / 6));
                    break;
                case WorldRotation.BottomRight:
                    screenx = ((- tile.X + tile.Y) * TilePxWidthHalf);
                    screeny = ((-tile.X - tile.Y) * TilePxHeightHalf) - (tile.Z * OneUnitDistance * (float)Math.Cos(Math.PI / 6));
                    break;
                case WorldRotation.BottomLeft:
                    screenx = ((tile.X + tile.Y) * TilePxWidthHalf);
                    screeny = ((-tile.X + tile.Y) * TilePxHeightHalf) - (tile.Z * OneUnitDistance * (float)Math.Cos(Math.PI / 6));
                    break;
            }

            return new Vector2(screenx, screeny);
        }

        public float GetDepthFromTile(Vector3 tile)
        {
            var pos = GetScreenFromTile(tile);
            return pos.Y + tile.Z * OneUnitDistance * 2;
        }

        public static float GetWorldFromTile(float tile)
        {
            return tile * WorldUnitsPerTile;
        }

        /// <summary>
        /// Get world units from tile units
        /// </summary>
        /// <param name="tile"></param>
        /// <returns></returns>
        public static Vector3 GetWorldFromTile(Vector2 tile)
        {
            return GetWorldFromTile(new Vector3(tile.X, tile.Y, 0.0f));
        }

        /// <summary>
        /// Get world units from tile units
        /// </summary>
        /// <param name="tile"></param>
        /// <returns></returns>
        public static Vector3 GetWorldFromTile(Vector3 tile)
        {
            return new Vector3(tile.X * WorldUnitsPerTile, tile.Z * WorldUnitsPerTile, tile.Y * WorldUnitsPerTile);
        }

        /// <summary>
        /// Gets a tile's world coordinates.
        /// </summary>
        /// <param name="tile">The tile.</param>
        /// <returns>Tile's world coordinates.</returns>
        public static Rectangle GetWorldFromTile(Rectangle tile)
        {
            tile.X = (int)(tile.X * WorldUnitsPerTile);
            tile.Y *= (int)(tile.Y * WorldUnitsPerTile);
            tile.Width = (int)(tile.Width * WorldUnitsPerTile);
            tile.Height *= (int)(tile.Height * WorldUnitsPerTile);
            return tile;
        }

        public void Invalidate()
        {
            switch (State.Zoom)
            {
                case WorldZoom.Far:
                    TilePxWidth = 32;
                    TilePxHeight = 16;

                    TilePxWidthHalf = 16;
                    TilePxHeightHalf = 8;

                    CadgeWidth = 34;
                    CadgeHeight = 96;
                    CadgeBaseLine = 87;
                    TerrainHeight = 59;
                    break;

                case WorldZoom.Medium:
                    TilePxWidth = 64;
                    TilePxHeight = 32;

                    TilePxWidthHalf = 32;
                    TilePxHeightHalf = 16;


                    CadgeWidth = 68;
                    CadgeHeight = 192;
                    CadgeBaseLine = 174;
                    TerrainHeight = 118;
                    break;

                case WorldZoom.Near:
                    TilePxWidth = 128;
                    TilePxHeight = 64;

                    TilePxWidthHalf = 64;
                    TilePxHeightHalf = 32;

                    CadgeWidth = 136;
                    CadgeHeight = 384;
                    CadgeBaseLine = 348;
                    TerrainHeight = 235;
                    break;
            }

            TerrainHeight *= -1;
            OneUnitDistance = (float)Math.Sqrt(Math.Pow(TilePxWidth, 2) / 2.0);
            TileSin60 = TilePxWidth / (float)Math.Sqrt(5.0);
            TileSin30 = TilePxHeight / (float)Math.Sqrt(5.0);
        }
    }
}
