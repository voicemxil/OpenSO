using FSO.Common.Utils;
using FSO.Files.RC;
using FSO.LotView.Model;
using Microsoft.Xna.Framework;
using System;

namespace FSO.LotView.Utils
{
    /// <summary>
    /// Picks a level of detail for each 3D object mesh (see DGRP3DMesh.LodError and RCSpriteMesher).
    ///
    /// A level is good enough while its geometric error, projected to the screen at the object's
    /// distance, stays under <see cref="ThresholdPx"/> output pixels. The output (post-upscale) height is
    /// used, not the render height, so temporal upscaling never sees detail drop out before the final
    /// image could have shown it.
    ///
    /// Hysteresis: an object moves to a coarser level only once that level's error is comfortably
    /// under the threshold (<see cref="CoarsenFactor"/>), and back to a finer one only when its current
    /// level's error goes over it, so an object near a boundary doesn't flip every frame.
    ///
    /// The choice is made once per frame per object (<see cref="Frame"/>) and reused by every pass that
    /// frame: the velocity/normal prepass and the colour pass always draw the same geometry, so depth and
    /// motion vectors match what the colour pass shows.
    /// </summary>
    public static class MeshLod
    {
        public static bool Enabled = Environment.GetEnvironmentVariable("OPENSO_LOD") != "0";
        public static int ForceLevel = int.TryParse(Environment.GetEnvironmentVariable("OPENSO_LOD_FORCE"), out var f) ? f : -1;

        /// <summary>Allowed geometric error of the chosen level, in output pixels.</summary>
        public static float ThresholdPx = float.TryParse(Environment.GetEnvironmentVariable("OPENSO_LOD_PX"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 1.5f;
        public const float CoarsenFactor = 0.75f;

        /// <summary>Advanced once per world frame, before the prepass.</summary>
        public static uint Frame { get; private set; } = 1;

        // output pixels per world unit at clip w = 1
        private static float PxPerUnit;

        public static void BeginFrame(WorldState state)
        {
            Frame++;
            var p = state.ProjectionUnjittered;
            var outH = PPXDepthEngine.ChainSize().Y;
            PxPerUnit = Math.Abs(p.M22) * outH * 0.5f;
        }

        /// <summary>
        /// The level to draw a mesh at, for an object with world matrix <paramref name="world"/>. State
        /// (last level, frame chosen) lives on the object.
        /// </summary>
        public static int Select(DGRP3DMesh mesh, in Matrix world, WorldState state, ref int level, ref uint frame)
        {
            if (frame == Frame) return level;
            frame = Frame;

            int levels = mesh?.LodCount ?? 1;
            if (!Enabled || levels <= 1 || state.CameraMode != CameraRenderMode._3D || mesh.Bounds == null)
            {
                level = 0;
                return 0;
            }
            if (ForceLevel >= 0)
            {
                level = Math.Min(ForceLevel, levels - 1);
                return level;
            }

            var b = mesh.Bounds.Value;
            var centre = Vector3.Transform((b.Min + b.Max) * 0.5f, world);
            var vp = state.ViewProjection;
            float w = centre.X * vp.M14 + centre.Y * vp.M24 + centre.Z * vp.M34 + vp.M44;
            // nearer than the near plane, or behind: as close as it gets
            if (w < 0.05f) w = 0.05f;
            float scale = new Vector3(world.M11, world.M12, world.M13).Length();
            float pxPerMeshUnit = PxPerUnit * scale / w;

            var err = mesh.LodError;
            int l = Math.Clamp(level, 0, levels - 1);
            while (l + 1 < levels && err[l + 1] * pxPerMeshUnit < ThresholdPx * CoarsenFactor) l++;
            while (l > 0 && err[l] * pxPerMeshUnit > ThresholdPx) l--;
            level = l;
            return l;
        }
    }
}
