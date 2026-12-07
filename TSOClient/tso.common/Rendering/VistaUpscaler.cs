using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;

namespace FSO.Common.Rendering
{
    /// <summary>
    /// One frame of input for the Vista V3 temporal upscaler / anti-aliaser.
    /// Color and Velocity are the engine's own targets: gamma-encoded RGBA8 scene color, and the
    /// velocity MRT (rg = current - previous position in UV units, un-jittered; b = linear view depth
    /// divided by VelocityDepthScale). The backend converts both to Vista's input contract.
    /// </summary>
    public struct VistaFrame
    {
        public Texture2D Color;
        public Texture2D Velocity;
        public int DisplayWidth, DisplayHeight;
        /// <summary>
        /// The rendered size, when the scene only fills the top-left part of Color/Velocity (dynamic
        /// resolution into fixed targets, the FSR 2 "render size" vs "max render size"). 0 = their size.
        /// </summary>
        public int RenderWidth, RenderHeight;
        /// <summary>Sub-pixel jitter in render pixels, FSR convention (projection += 2jx/W, -2jy/H).</summary>
        public Vector2 Jitter;
        /// <summary>World units that velocity.b = 1 stands for (the velocity pass's far plane).</summary>
        public float VelocityDepthScale;
        /// <summary>Discard history this frame (camera cut, presenter switch, frame gap).</summary>
        public bool Reset;
    }

    /// <summary>A platform implementation of Vista V3 (D3D11 compute on Windows DirectX, fragment shaders on OpenGL).</summary>
    public interface IVistaBackend : IDisposable
    {
        /// <summary>The device can run Vista (it may still be compiling shaders: see Ready).</summary>
        bool Supported { get; }
        /// <summary>Shaders are compiled and Dispatch will run.</summary>
        bool Ready { get; }
        /// <summary>Human-readable state, for logs and the options dialog.</summary>
        string Status { get; }
        /// <summary>
        /// Resolve one frame into output (SurfaceFormat.Color, display size). Returns false when the
        /// frame was not resolved (not ready, or a device error), in which case output is untouched.
        /// </summary>
        bool Dispatch(GraphicsDevice gd, in VistaFrame frame, RenderTarget2D output);
    }

    /// <summary>
    /// Hook for the Vista V3 backend, filled in by the platform launcher (like NativeWindow).
    /// The world post chain only talks to this class.
    /// </summary>
    public static class VistaUpscaler
    {
        /// <summary>Set by the platform at startup; creates the backend for a device, or returns null.</summary>
        public static Func<GraphicsDevice, IVistaBackend> CreateBackend;

        private static IVistaBackend _Backend;
        private static GraphicsDevice _BackendGD;
        private static bool _Failed;

        /// <summary>The backend for this device, created on first use. Null when there is none.</summary>
        public static IVistaBackend Get(GraphicsDevice gd)
        {
            if (gd == null || CreateBackend == null || _Failed || VistaSettings.Off) return null;
            if (_Backend != null && _BackendGD == gd) return _Backend;
            _Backend?.Dispose();
            _Backend = null;
            try
            {
                _Backend = CreateBackend(gd);
                _BackendGD = gd;
                if (_Backend == null) _Failed = true; // no backend for this platform/device
            }
            catch (Exception e)
            {
                Console.WriteLine("Vista V3 unavailable: " + e.Message);
                _Failed = true;
            }
            if (_Backend != null && !_Backend.Supported)
            {
                Console.WriteLine("Vista V3 unavailable: " + _Backend.Status);
                _Backend.Dispose();
                _Backend = null;
                _Failed = true;
            }
            return _Backend;
        }

        /// <summary>This device can run Vista (shaders may still be compiling).</summary>
        public static bool Supported(GraphicsDevice gd) => Get(gd) != null;

        /// <summary>Vista will resolve this frame.</summary>
        public static bool Ready(GraphicsDevice gd) => Get(gd)?.Ready == true;

        /// <summary>Called by a backend that hit a fatal error: temporal AA turns off (the AA config is re-applied).</summary>
        public static void MarkFailed(string reason)
        {
            Console.WriteLine("Vista V3 disabled: " + reason);
            _Failed = true;
            _Backend?.Dispose();
            _Backend = null;
            Failed?.Invoke();
        }

        /// <summary>Raised when Vista stops being available, so the post chain can be reconfigured.</summary>
        public static event Action Failed;
    }
}
