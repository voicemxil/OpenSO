using System.Runtime.CompilerServices;

namespace FSO.Windows.Rendering.Vista
{
    /// <summary>
    /// Registers the Vista V3 backend. Kept out of Program.InitWindows on purpose: the hook's delegate
    /// type mentions MonoGame's GraphicsDevice, so JIT-compiling the method that assigns it loads
    /// MonoGame.Framework. That DLL isn't in the app root (it's picked from Monogame/Windows or
    /// Monogame/WindowsGL), and the resolver for it is only installed by FSOProgram.InitWithArguments.
    /// Call Register after InitWithArguments; NoInlining keeps the MonoGame reference out of the caller.
    /// </summary>
    public static class VistaHook
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register()
        {
            // D3D11 compute on MonoGame's DirectX device; fragment shaders under WindowsGL (-gl)
            Common.Rendering.VistaUpscaler.CreateBackend = (gd) =>
                Common.FSOEnvironment.DirectX ? new VistaD3D11(gd) : new Common.Rendering.VistaGL(gd);
        }
    }
}
