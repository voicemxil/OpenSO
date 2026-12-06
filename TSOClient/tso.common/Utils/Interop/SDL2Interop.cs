using System.Runtime.InteropServices;

namespace FSO.Common.Utils.Interop
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SDL2DisplayMode
    {
        public uint Format;
        public int Width;
        public int Height;
        public int RefreshRate;
        public nint DriverData;
    }

    public class SDL2Interop
    {
        public static IntPtr NativeLibrary = GetNativeLibrary();

        private static IntPtr GetNativeLibrary()
        {
            if (OperatingSystem.IsWindows())
                return FuncLoader.LoadLibraryExt("SDL2.dll");
            else if (OperatingSystem.IsLinux())
                return FuncLoader.LoadLibraryExt("libSDL2-2.0.so.0");
            else if (OperatingSystem.IsMacOS())
                return FuncLoader.LoadLibraryExt("libSDL2-2.0.0.dylib");
            else
                return FuncLoader.LoadLibraryExt("sdl2");
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int d_sdl_getwindowsize(IntPtr window, out int w, out int h);
        public static d_sdl_getwindowsize GetWindowSize = FuncLoader.LoadFunction<d_sdl_getwindowsize>(NativeLibrary, "SDL_GetWindowSize");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int d_sdl_gl_getdrawablesize(IntPtr window, out int w, out int h);
        public static d_sdl_gl_getdrawablesize GetGlDrawableSize = FuncLoader.LoadFunction<d_sdl_gl_getdrawablesize>(NativeLibrary, "SDL_GL_GetDrawableSize");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int d_sdl_getwindowdisplayindex(IntPtr window);
        public static d_sdl_getwindowdisplayindex GetWindowDisplayIndex = FuncLoader.LoadFunction<d_sdl_getwindowdisplayindex>(NativeLibrary, "SDL_GetWindowDisplayIndex");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int d_sdl_getdisplaydpi(int index, out float ddpi, out float hdpi, out float vdpi);
        public static d_sdl_getdisplaydpi GetDisplayDpi = FuncLoader.LoadFunction<d_sdl_getdisplaydpi>(NativeLibrary, "SDL_GetDisplayDPI");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int d_sdl_getcurrentdisplaymode(int index, out SDL2DisplayMode mode);
        public static d_sdl_getcurrentdisplaymode GetCurrentDisplayMode = FuncLoader.LoadFunction<d_sdl_getcurrentdisplaymode>(NativeLibrary, "SDL_GetCurrentDisplayMode");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int d_sdl_gl_setswapinterval(int interval);
        public static d_sdl_gl_setswapinterval GLSetSwapInterval = FuncLoader.LoadFunction<d_sdl_gl_setswapinterval>(NativeLibrary, "SDL_GL_SetSwapInterval");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr d_sdl_gl_getprocaddress([MarshalAs(UnmanagedType.LPStr)] string proc);
        public static d_sdl_gl_getprocaddress GLGetProcAddress = FuncLoader.LoadFunction<d_sdl_gl_getprocaddress>(NativeLibrary, "SDL_GL_GetProcAddress");

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr d_glgetstring(uint name);

        /// <summary>GL_RENDERER of the current GL context (call on the GL thread), or null.</summary>
        public static string GetGLRenderer()
        {
            var fn = GLGetProcAddress?.Invoke("glGetString") ?? IntPtr.Zero;
            if (fn == IntPtr.Zero) return null;
            var glGetString = Marshal.GetDelegateForFunctionPointer<d_glgetstring>(fn);
            const uint GL_RENDERER = 0x1F01;
            return Marshal.PtrToStringAnsi(glGetString(GL_RENDERER));
        }
    }
}
