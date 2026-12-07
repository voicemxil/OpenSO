using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FSO.Client.UI.Framework;
using FSO.Client.UI.Screens;
using FSO.Common;

namespace FSO.Client
{
    /// <summary>
    /// Unattended frame-cost benchmark, used to compare builds (see Other/tools/PerfCompare).
    /// Off unless the OPENSO_BENCH environment variable names a lot file (blueprint .xml or .fsov).
    /// The client then skips the login screen, opens that lot in sandbox mode, measures every frame
    /// at near, medium and far zoom, writes a CSV and exits.
    ///
    ///   OPENSO_BENCH       lot file to open
    ///   OPENSO_BENCH_OUT   CSV to write (default bench.csv in the working directory)
    ///   OPENSO_BENCH_SECS  seconds measured per zoom level (default 15)
    ///
    /// Each frame records the time spent in Update, the time Draw took to submit, and how long the GPU
    /// then needed to finish that work (glFinish, OpenGL only). Those are costs, not a frame rate: the
    /// frame cap and vsync stay as the build has them, so the numbers compare across builds that pace
    /// their frames differently. This file is kept free of anything build-specific so the same source
    /// compiles in an upstream FreeSO tree.
    /// </summary>
    public static class BenchHook
    {
        public static readonly string Lot = Environment.GetEnvironmentVariable("OPENSO_BENCH");
        public static readonly bool Active = !string.IsNullOrEmpty(Lot);

        private const double WarmupSecs = 10, SettleSecs = 3;
        private static readonly string[] PhaseNames = { "near", "medium", "far" };

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly StringBuilder Rows = new StringBuilder(1 << 20);
        private static double _secs = 15;
        private static double _updateStart, _updateMs, _drawStart, _lastDrawStart;
        private static double _readyAt = -1, _phaseAt;
        private static int _phase = -1;
        private static bool _recording, _done;
        private static int _gc0, _gc1, _gc2;
        private static long _alloc;
        private static Action _finish;
        private static bool _finishResolved;

        /// <summary>Called when preloading completes, in place of showing the login screen.</summary>
        public static void OnLoaded()
        {
            if (double.TryParse(Environment.GetEnvironmentVariable("OPENSO_BENCH_SECS"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var s) && s > 0) _secs = s;
            Console.WriteLine("[bench] content loaded at " + Clock.Elapsed.TotalSeconds.ToString("0.0") + "s, opening " + Lot);
            FSOFacade.Controller.EnterSandboxMode(Lot, false);
        }

        public static void BeginUpdate()
        {
            if (!Active) return;
            _updateStart = Clock.Elapsed.TotalMilliseconds;
        }

        public static void EndUpdate()
        {
            if (!Active) return;
            // several updates can run per drawn frame under a fixed timestep; charge them all to that frame
            _updateMs += Clock.Elapsed.TotalMilliseconds - _updateStart;
            if (!_done) Step();
        }

        public static void BeginDraw()
        {
            if (!Active) return;
            _drawStart = Clock.Elapsed.TotalMilliseconds;
        }

        public static void EndDraw()
        {
            if (!Active) return;
            double submitted = Clock.Elapsed.TotalMilliseconds;
            if (!_finishResolved) ResolveFinish();
            _finish?.Invoke();
            double finished = Clock.Elapsed.TotalMilliseconds;
            if (_recording)
            {
                var c = CultureInfo.InvariantCulture;
                Rows.Append(PhaseNames[_phase]).Append(',')
                    .Append(_updateMs.ToString("0.###", c)).Append(',')
                    .Append((submitted - _drawStart).ToString("0.###", c)).Append(',')
                    .Append((finished - submitted).ToString("0.###", c)).Append(',')
                    .Append((_drawStart - _lastDrawStart).ToString("0.###", c)).Append('\n');
            }
            _lastDrawStart = _drawStart;
            _updateMs = 0;
        }

        private static void Step()
        {
            var screen = UIScreen.Current as SandboxGameScreen;
            if (screen == null || screen.vm == null || screen.LotControl == null) return;
            double now = Clock.Elapsed.TotalSeconds;
            if (_readyAt < 0)
            {
                _readyAt = now;
                _phaseAt = now + WarmupSecs - SettleSecs;
                Console.WriteLine("[bench] lot open at " + now.ToString("0.0") + "s");
                return;
            }
            if (now < _phaseAt) return;

            if (!_recording)
            {
                if (_phase < 0 || now >= _phaseAt + SettleSecs)
                {
                    if (_phase < 0)
                    {
                        // first phase: set the zoom, then let it settle
                        _phase = 0;
                        screen.ZoomLevel = 1;
                        _phaseAt = now;
                        return;
                    }
                    _recording = true;
                    _phaseAt = now;
                    if (_phase == 0)
                    {
                        _gc0 = GC.CollectionCount(0); _gc1 = GC.CollectionCount(1); _gc2 = GC.CollectionCount(2);
                        _alloc = GC.GetTotalAllocatedBytes(false);
                    }
                }
                return;
            }

            if (now < _phaseAt + _secs) return;
            _recording = false;
            _phase++;
            _phaseAt = now;
            if (_phase < PhaseNames.Length)
            {
                screen.ZoomLevel = _phase + 1;
                return;
            }
            Finish();
        }

        private static void Finish()
        {
            _done = true;
            var c = CultureInfo.InvariantCulture;
            var path = Environment.GetEnvironmentVariable("OPENSO_BENCH_OUT");
            if (string.IsNullOrEmpty(path)) path = "bench.csv";
            var proc = Process.GetCurrentProcess();
            var head = new StringBuilder();
            head.Append("# lot=").Append(Path.GetFileName(Lot)).Append('\n');
            head.Append("# args=").Append(string.Join(" ", Environment.GetCommandLineArgs(), 1, Environment.GetCommandLineArgs().Length - 1)).Append('\n');
            head.Append("# runtime=").Append(RuntimeInformation.FrameworkDescription).Append('\n');
            head.Append("# backend=").Append(FSOEnvironment.DirectX ? "dx11" : "opengl").Append('\n');
            head.Append("# default3d=").Append(FSOEnvironment.Default3D).Append('\n');
            var screen = UIScreen.Current as SandboxGameScreen;
            head.Append("# entities=").Append(screen?.vm?.Entities.Count ?? 0).Append('\n');
            head.Append("# backbuffer=").Append(GameFacade.GraphicsDevice.PresentationParameters.BackBufferWidth).Append('x')
                .Append(GameFacade.GraphicsDevice.PresentationParameters.BackBufferHeight).Append('\n');
            head.Append("# gpu_wait_measured=").Append(_finish != null).Append('\n');
            head.Append("# lot_open_s=").Append(_readyAt.ToString("0.00", c)).Append('\n');
            head.Append("# secs_per_phase=").Append(_secs.ToString("0.#", c)).Append('\n');
            head.Append("# gc=").Append(GC.CollectionCount(0) - _gc0).Append('/').Append(GC.CollectionCount(1) - _gc1).Append('/')
                .Append(GC.CollectionCount(2) - _gc2).Append('\n');
            head.Append("# alloc_mb=").Append(((GC.GetTotalAllocatedBytes(false) - _alloc) / 1048576.0).ToString("0.0", c)).Append('\n');
            head.Append("# working_set_mb=").Append((proc.WorkingSet64 / 1048576.0).ToString("0", c)).Append('\n');
            head.Append("# managed_heap_mb=").Append((GC.GetTotalMemory(false) / 1048576.0).ToString("0", c)).Append('\n');
            head.Append("phase,update_ms,draw_ms,gpu_ms,interval_ms\n");
            File.WriteAllText(path, head.ToString() + Rows.ToString());
            Console.WriteLine("[bench] wrote " + path);
            Environment.Exit(0);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GlFinishDelegate();

        private static void ResolveFinish()
        {
            _finishResolved = true;
            if (FSOEnvironment.DirectX) return;
            string[] names =
                RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? new[] { "/System/Library/Frameworks/OpenGL.framework/OpenGL" } :
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? new[] { "opengl32.dll" } :
                new[] { "libGL.so.1", "libGL.so" };
            foreach (var name in names)
            {
                try
                {
                    if (NativeLibrary.TryLoad(name, out var lib) && NativeLibrary.TryGetExport(lib, "glFinish", out var fn))
                    {
                        var del = Marshal.GetDelegateForFunctionPointer<GlFinishDelegate>(fn);
                        _finish = () => del();
                        return;
                    }
                }
                catch { }
            }
        }
    }
}
