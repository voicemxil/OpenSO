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
        // the part of each stage spent waiting for the GPU (glFinish); the rest is CPU submission
        private static readonly Dictionary<string, double> StageGpuMs = new Dictionary<string, double>();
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
            if (Level < 1) return;
            if (Level < 2)
            {
                // level 1: CPU-side spans of this frame only, printed if the frame turns out to be a spike
                double t = Clock.Elapsed.TotalMilliseconds;
                _frameSpans.Append(' ').Append(stage).Append(' ').Append((t - _lastMark).ToString("0.0"));
                _lastMark = t;
                return;
            }
            if (!_finishResolved) ResolveFinish();
            double submitted = Clock.Elapsed.TotalMilliseconds;
            _finish?.Invoke();
            double now = Clock.Elapsed.TotalMilliseconds;
            if (!StageMs.ContainsKey(stage)) { StageMs[stage] = 0; StageGpuMs[stage] = 0; StageOrder.Add(stage); }
            StageMs[stage] += now - _lastMark;
            StageGpuMs[stage] += now - submitted;
            _lastMark = now;
        }

        private static readonly List<string> TriOrder = new List<string>();
        private static readonly Dictionary<string, long> TriCount = new Dictionary<string, long>();
        private static long _triMark;

        /// <summary>
        /// Start counting triangles for a new stage (level 1 and up). The next <see cref="Tris"/> call
        /// charges everything drawn since this one.
        /// </summary>
        public static void TrisBegin(GraphicsDevice gd)
        {
            if (Level < 1) return;
            _triMark = gd.Metrics.PrimitiveCount;
        }

        /// <summary>Charge the triangles drawn since the last mark to <paramref name="stage"/>.</summary>
        public static void Tris(GraphicsDevice gd, string stage)
        {
            if (Level < 1) return;
            long now = gd.Metrics.PrimitiveCount;
            if (!TriCount.ContainsKey(stage)) { TriCount[stage] = 0; TriOrder.Add(stage); }
            TriCount[stage] += now - _triMark;
            _triMark = now;
        }

        private static readonly Dictionary<string, long> MeshTriCount = new Dictionary<string, long>();
        private static readonly Dictionary<string, long> MeshDrawCount = new Dictionary<string, long>();

        /// <summary>Charge a mesh draw's triangles (and instances) to <paramref name="name"/> (level 1 and up).</summary>
        public static void MeshTris(string name, long tris, int instances)
        {
            if (Level < 1 || tris <= 0) return;
            name = name ?? "?";
            MeshTriCount.TryGetValue(name, out var t); MeshTriCount[name] = t + tris;
            MeshDrawCount.TryGetValue(name, out var d); MeshDrawCount[name] = d + instances;
        }

        private static readonly StringBuilder _frameSpans = new StringBuilder();
        private static readonly List<string> _frameEvents = new List<string>();
        private static double _smoothMs = 16;
        private static int _gc0, _gc1, _gc2;

        /// <summary>Note something that happened this frame; printed with the frame if it is a spike (level 1+).</summary>
        public static void Event(string what)
        {
            if (Level < 1 || _frameEvents.Count > 20) return;
            _frameEvents.Add(what);
        }

        private static readonly long[] LodDraws = new long[8];
        private static readonly long[] LodTris = new long[8];
        private static long _instancedDraws, _instancedObjects;

        /// <summary>Count objects (instances) drawn at a level of detail, and their triangles (level 1 and up).</summary>
        public static void Lod(int level, int instances, long tris)
        {
            if (Level < 1) return;
            level = Math.Clamp(level, 0, LodDraws.Length - 1);
            LodDraws[level] += instances;
            LodTris[level] += tris;
        }

        /// <summary>Count one instanced draw group of <paramref name="instances"/> objects.</summary>
        public static void Instanced(int instances)
        {
            if (Level < 1) return;
            _instancedDraws++;
            _instancedObjects += instances;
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
            {
                // spike report: a frame well over the running average, with what it spent its time on
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                if (ms < 1000 && ms > System.Math.Max(40.0, _smoothMs * 2.0))
                {
                    var m0 = gd.Metrics;
                    Console.WriteLine("[gfx-spike] " + ms.ToString("0.0") + " ms (avg " + _smoothMs.ToString("0.0") + ") targets "
                        + m0.TargetCount + " draws " + m0.DrawCount + " gc " + (g0 - _gc0) + "/" + (g1 - _gc1) + "/" + (g2 - _gc2)
                        + " |" + _frameSpans + (_frameEvents.Count > 0 ? " | " + string.Join(", ", _frameEvents) : ""));
                }
                if (ms < 1000) _smoothMs += (ms - _smoothMs) * 0.05;
                _gc0 = g0; _gc1 = g1; _gc2 = g2;
                _frameSpans.Clear();
                _frameEvents.Clear();
            }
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
            if (TriOrder.Count > 0)
            {
                sb.Append(" | ktris");
                foreach (var stage in TriOrder)
                {
                    sb.Append(' ').Append(stage).Append(' ').Append(TriCount[stage] / _frames / 1000);
                    TriCount[stage] = 0;
                }
            }
            if (Level >= 2)
            {
                sb.Append(" |");
                foreach (var stage in StageOrder)
                {
                    // total (gpu wait): the wait is what the GPU still had queued once the CPU finished submitting
                    sb.Append(' ').Append(stage).Append(' ').Append((StageMs[stage] / _frames).ToString("0.00"))
                      .Append(" (gpu ").Append((StageGpuMs[stage] / _frames).ToString("0.00")).Append(')');
                    StageMs[stage] = 0; StageGpuMs[stage] = 0;
                }
            }
            if (MeshTriCount.Count > 0)
            {
                sb.Append("\n[gfx-mesh] top ktris/frame:");
                var top = new List<KeyValuePair<string, long>>(MeshTriCount);
                top.Sort((a, b) => b.Value.CompareTo(a.Value));
                for (int i = 0; i < top.Count && i < 8; i++)
                    sb.Append(' ').Append(top[i].Key).Append('=').Append(top[i].Value / _frames / 1000)
                      .Append('x').Append(MeshDrawCount[top[i].Key] / _frames);
                MeshTriCount.Clear(); MeshDrawCount.Clear();
            }
            long lodTotal = 0;
            foreach (var d in LodDraws) lodTotal += d;
            if (lodTotal > 0)
            {
                sb.Append("\n[gfx-lod] objects (ktris) per level:");
                for (int i = 0; i < LodDraws.Length; i++)
                {
                    if (LodDraws[i] == 0) continue;
                    sb.Append(" L").Append(i).Append(' ').Append(LodDraws[i] / _frames)
                      .Append(" (").Append(LodTris[i] / _frames / 1000).Append(')');
                    LodDraws[i] = 0; LodTris[i] = 0;
                }
                sb.Append(" | instanced groups ").Append(_instancedDraws / _frames)
                  .Append(" covering ").Append(_instancedObjects / _frames).Append(" objects");
                _instancedDraws = _instancedObjects = 0;
            }
            Console.WriteLine(sb.ToString());
            Console.Out.Flush();
            _totalMs = 0; _worstMs = 0; _targets = _draws = _clears = _prims = 0; _frames = 0;
        }
    }
}
