using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Xna.Framework.Graphics;

namespace FSO.Common.Utils
{
    /// <summary>
    /// Opt-in frame statistics for finding render overhead. Off unless the OPENSO_GFXSTATS environment
    /// variable is set, and then it prints one line to stdout every couple of seconds:
    ///
    ///   1 = frame time plus MonoGame's per-frame counters (render target switches, draws, clears).
    ///   2 = also the time each stage of the frame takes. The GPU works asynchronously, so each stage
    ///       boundary waits for it to finish (glFinish). That makes the game slower while measuring;
    ///       the numbers show where the time goes, not what the frame rate would be.
    /// </summary>
    public static class GfxStats
    {
        public static readonly int Level = ReadLevel();
        public static bool Enabled => Level > 0;

        private const int ReportEveryFrames = 120;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly List<string> StageOrder = new List<string>();
        private static readonly Dictionary<string, double> StageMs = new Dictionary<string, double>();
        private static double _lastMark, _frameStart, _totalMs, _worstMs;
        private static long _targets, _draws, _clears, _prims;
        private static int _frames;
        private static Action _finish;
        private static bool _finishResolved;
        /// <summary>Free-form description of the current configuration, printed with each report.</summary>
        public static string Context = "";

        private static int ReadLevel()
        {
            var v = Environment.GetEnvironmentVariable("OPENSO_GFXSTATS");
            return int.TryParse(v, out var level) ? level : 0;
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

        /// <summary>
        /// End of a stage: everything since the previous mark is charged to <paramref name="stage"/>.
        /// Does nothing below level 2.
        /// </summary>
        public static void Mark(string stage)
        {
            if (Level < 2) return;
            if (!_finishResolved) ResolveFinish();
            _finish?.Invoke();
            double now = Clock.Elapsed.TotalMilliseconds;
            if (!StageMs.ContainsKey(stage)) { StageMs[stage] = 0; StageOrder.Add(stage); }
            StageMs[stage] += now - _lastMark;
            _lastMark = now;
        }

        /// <summary>Call once per frame after everything has been drawn.</summary>
        public static void EndFrame(GraphicsDevice gd)
        {
            if (Level < 1) return;
            Mark("ui+rest");
            double now = Clock.Elapsed.TotalMilliseconds;
            double ms = now - _frameStart;
            _frameStart = now;
            _lastMark = now;
            if (ms < 1000)
            {
                _totalMs += ms;
                if (ms > _worstMs) _worstMs = ms;
                var m = gd.Metrics;
                _targets += m.TargetCount; _draws += m.DrawCount; _clears += m.ClearCount; _prims += m.PrimitiveCount;
                _frames++;
            }
            if (_frames < ReportEveryFrames) return;

            var sb = new StringBuilder();
            sb.Append("[gfx] ").Append((_totalMs / _frames).ToString("0.0")).Append(" ms avg, ")
              .Append(_worstMs.ToString("0.0")).Append(" worst | targets ").Append(_targets / _frames)
              .Append(" draws ").Append(_draws / _frames).Append(" clears ").Append(_clears / _frames)
              .Append(" tris ").Append(_prims / _frames).Append(" | ").Append(Context);
            if (Level >= 2)
            {
                sb.Append(" |");
                foreach (var stage in StageOrder)
                {
                    sb.Append(' ').Append(stage).Append(' ').Append((StageMs[stage] / _frames).ToString("0.00"));
                    StageMs[stage] = 0;
                }
            }
            Console.WriteLine(sb.ToString());
            Console.Out.Flush();
            _totalMs = 0; _worstMs = 0; _targets = _draws = _clears = _prims = 0; _frames = 0;
        }
    }
}
