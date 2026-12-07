using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FSO.Common.Utils
{
    /// <summary>
    /// macOS Low Power Mode. With it on, macOS refreshes the built-in display at 30 Hz but still reports
    /// the panel's full rate, so a frame cap that follows the display draws frames that are never shown.
    /// </summary>
    public static class MacPowerMode
    {
        private const string LIBOBJC = "/usr/lib/libobjc.dylib";

        [DllImport(LIBOBJC, EntryPoint = "objc_getClass", CharSet = CharSet.Ansi)]
        private static extern IntPtr GetClass(string name);

        [DllImport(LIBOBJC, EntryPoint = "sel_registerName", CharSet = CharSet.Ansi)]
        private static extern IntPtr Sel(string name);

        [DllImport(LIBOBJC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendIntPtr(IntPtr receiver, IntPtr selector);

        [DllImport(LIBOBJC, EntryPoint = "objc_msgSend")]
        private static extern byte SendBool(IntPtr receiver, IntPtr selector);

        [DllImport(LIBOBJC, EntryPoint = "objc_msgSend")]
        private static extern byte SendRespondsTo(IntPtr receiver, IntPtr selector, IntPtr arg);

        /// <summary>The frame rate macOS shows in Low Power Mode.</summary>
        public const int LowPowerFps = 30;

        private static bool _Unavailable = !OperatingSystem.IsMacOS();
        private static bool _Enabled;
        private static long _NextQuery;

        /// <summary>True while Low Power Mode is on (always false off macOS). Re-read every two seconds.</summary>
        public static bool LowPower
        {
            get
            {
                if (_Unavailable) return false;
                long now = Stopwatch.GetTimestamp();
                if (now < _NextQuery) return _Enabled;
                _NextQuery = now + Stopwatch.Frequency * 2;
                try
                {
                    var info = SendIntPtr(GetClass("NSProcessInfo"), Sel("processInfo"));
                    var sel = Sel("isLowPowerModeEnabled"); // macOS 12+
                    if (info == IntPtr.Zero || SendRespondsTo(info, Sel("respondsToSelector:"), sel) == 0)
                    {
                        _Unavailable = true;
                        return false;
                    }
                    _Enabled = SendBool(info, sel) != 0;
                }
                catch
                {
                    _Unavailable = true;
                    _Enabled = false;
                }
                return _Enabled;
            }
        }
    }
}
