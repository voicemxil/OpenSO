using System.Diagnostics;
using System.Threading;

namespace FSO.Common.Utils
{
    /// <summary>
    /// Render frame-rate limiter. Called once at the start of every frame; holds the frame until its
    /// scheduled start time so frames are evenly spaced at the target rate. Waits by sleeping until
    /// shortly before the deadline and spinning only for the last stretch, against the monotonic
    /// Stopwatch clock - not a busy-wait for the whole frame.
    ///
    /// Only the RENDER loop is paced. The sim runs on its own wall clock (VM.Update) and network
    /// traffic is driven by the server, so neither changes with the target.
    /// </summary>
    public class FramePacer
    {
        /// <summary>
        /// Set by UILayer while an external view (Volcanic/IDE controls hosted outside the game window)
        /// is drawing. Those keep the game window unfocused while the user works in them, so the
        /// unfocused cap must not apply.
        /// </summary>
        public static bool ExternalViewActive;

        /// <summary>Frame rate used while the window is unfocused or minimized.</summary>
        public const int UnfocusedFps = 30;

        // Sleep wakes late by up to ~1-2ms (Windows, even with the 1ms timer resolution FSO.Windows
        // requests); spin only that last margin.
        private static readonly double SpinMarginMs = System.OperatingSystem.IsWindows() ? 2.0 : 1.0;

        private long _NextFrame; // Stopwatch ticks; 0 = unscheduled

        /// <summary>Milliseconds spent waiting in the last WaitForNextFrame call.</summary>
        public double LastWaitMs { get; private set; }

        /// <summary>Wait until the next frame is due at targetFps. targetFps &lt;= 0 = unlimited (no wait).</summary>
        public void WaitForNextFrame(int targetFps)
        {
            LastWaitMs = 0;
            if (targetFps <= 0)
            {
                _NextFrame = 0;
                return;
            }

            long freq = Stopwatch.Frequency;
            long period = freq / targetFps;
            long now = Stopwatch.GetTimestamp();

            // First frame, or more than a whole frame behind (hitch, load, target change): restart the
            // schedule from now rather than bursting frames to catch up. A smaller lateness is absorbed
            // by keeping the schedule, so the average spacing stays exactly one period.
            if (_NextFrame == 0 || now - _NextFrame > period || _NextFrame - now > period)
                _NextFrame = now;

            long start = now;
            while (true)
            {
                double remainingMs = (_NextFrame - now) * 1000.0 / freq;
                if (remainingMs <= 0) break;
                if (remainingMs > SpinMarginMs)
                    Thread.Sleep(System.Math.Max(1, (int)(remainingMs - SpinMarginMs)));
                else
                    Thread.SpinWait(64);
                now = Stopwatch.GetTimestamp();
            }
            LastWaitMs = (now - start) * 1000.0 / freq;
            _NextFrame += period;
        }
    }

    /// <summary>
    /// Dynamic resolution: steps the 3D render scale down to hold a frame-rate target and back up when
    /// there is headroom. The result is published as PPXDepthEngine.DynamicScale, a multiplier on the
    /// user's render scale that World.ChangeAAMode / ConfigureCityAA fold into the existing render-scale
    /// (SSAA) path - so it uses the same upscalers (FSR 1 / Cosmic TAAU) and the UI stays native.
    ///
    /// Every step reallocates the screen targets, so changes are deliberately rare: a step down needs a
    /// sustained miss, a step up needs clear headroom or a long stable stretch, and a step up that
    /// immediately misses again doubles the wait before the next try (no oscillation).
    /// </summary>
    public static class DynamicResolution
    {
        // Multipliers on the user's render scale. The effective scale never drops below half the output
        // resolution (or the user's own scale, if that is already lower) - see PPXDepthEngine.ApplyDynamicScale.
        private static readonly float[] Steps = { 1f, 0.9f, 0.8f, 0.7f, 0.6f, 0.5f };

        private const double WindowSec = 0.25;       // evaluation window
        private const double MissFactor = 1.10;      // achieved frame time > target * this = missing
        private const double HeadroomFactor = 0.75;  // busy time < target * this = room to scale up
        private const double DownCooldownSec = 0.6;
        private const double HardMissFactor = 1.25;  // this far over budget: act on one window, not two
        private const double HeadroomHoldSec = 2.0;  // stable this long with headroom -> step up
        private const double ProbeBaseSec = 5.0;     // stable this long without visible headroom -> probe up
        private const double ProbeMaxSec = 120.0;
        private const double ProbeFailSec = 3.0;     // a step down this soon after a step up = failed probe
        private const double ProbeHeldSec = 30.0;    // a step up that lasts this long = settled; backoff resets
        private const double NoGainFactor = 0.95;    // a step down must cut the frame time by 5% to count
        private const double StallBandFactor = 0.10; // frame time must move this much to leave a stall

        private static bool _Enabled;
        private static int _Level;
        private static double _WinTime, _WinFrameMs, _WinBusyMs;
        private static int _WinFrames, _MissWindows;
        private static long _WinStartFrameId;
        private static double _Clock, _LastDown = -100, _LastUp = -100, _HoldTime;
        private static double _ProbeDelay = ProbeBaseSec;
        private static bool _ProbePending; // stepped up, not yet known whether it held
        // A miss that a lower scale doesn't fix (the OS throttling an idle Mac to 30 Hz, a CPU-bound frame)
        // must not walk the scale down to the floor: each step down is checked against the frame time it
        // started from, and a step that bought nothing is undone and the controller stalls at that frame
        // time until it changes.
        private static int _CheckWindows;        // windows left before judging the last step down (0 = none)
        private static double _DownFromMs;       // frame time the last step down started from
        private static int _DownFromLevel;       // level the last step down started from (undone together)
        private static double _StallMs;          // frame time a step down was found not to help at (0 = none)

        public static bool Enabled
        {
            get => _Enabled;
            set
            {
                if (_Enabled == value) return;
                _Enabled = value;
                Reset();
            }
        }

        /// <summary>Current multiplier (1 = no reduction).</summary>
        public static float Scale => _Enabled ? Steps[_Level] : 1f;

        public static void Reset()
        {
            _Level = 0;
            _WinTime = _WinFrameMs = _WinBusyMs = 0;
            _WinFrames = _MissWindows = 0;
            _HoldTime = 0;
            _ProbeDelay = ProbeBaseSec;
            _ProbePending = false;
            _CheckWindows = 0;
            _StallMs = 0;
            PPXDepthEngine.DynamicScale = Scale;
        }

        /// <summary>
        /// Feed one frame. frameMs = start-to-start interval, busyMs = time the frame spent working
        /// (excluding the pacer's wait), targetFps = rate to hold. hold = don't adapt this frame
        /// (window unfocused, etc.).
        /// </summary>
        public static void Frame(double frameMs, double busyMs, int targetFps, bool hold)
        {
            if (!_Enabled) return;
            _Clock += frameMs / 1000.0;
            if (hold || targetFps <= 0 || frameMs <= 0 || frameMs > 1000)
            {
                ClearWindow();
                return;
            }

            if (_WinFrames == 0) _WinStartFrameId = PPXDepthEngine.FrameId;
            _WinTime += frameMs / 1000.0;
            _WinFrameMs += frameMs;
            _WinBusyMs += busyMs;
            _WinFrames++;
            if (_WinTime < WindowSec) return;

            // Only adapt while the scalable 3D path actually presented frames this window; on 2D and UI
            // screens the scale does nothing, and the frame time says nothing about it.
            bool scaledFrames = PPXDepthEngine.DynamicScaleApplies && PPXDepthEngine.FrameId != _WinStartFrameId;
            double avgFrame = _WinFrameMs / _WinFrames;
            double avgBusy = _WinBusyMs / _WinFrames;
            double windowLen = _WinTime;
            ClearWindow();
            if (!scaledFrames) return;

            double targetMs = 1000.0 / targetFps;
            bool miss = avgFrame > targetMs * MissFactor;

            // Judge the last step down on the second window after it (the first carries the reallocation).
            if (_CheckWindows > 0 && --_CheckWindows == 0 && avgFrame >= _DownFromMs * NoGainFactor && _Level > 0)
            {
                _Level = _DownFromLevel;
                _StallMs = _DownFromMs;
                _MissWindows = 0;
                _HoldTime = 0;
                _ProbePending = false;
                PPXDepthEngine.DynamicScale = Scale;
                return;
            }
            if (_StallMs > 0 && System.Math.Abs(avgFrame - _StallMs) > _StallMs * StallBandFactor) _StallMs = 0;

            if (miss)
            {
                _HoldTime = 0;
                if (_StallMs > 0) { _MissWindows = 0; return; } // lowering the scale didn't help this miss
                bool hard = avgFrame > targetMs * HardMissFactor;
                if (++_MissWindows >= (hard ? 1 : 2) && _Level < Steps.Length - 1 && _Clock - _LastDown >= DownCooldownSec)
                {
                    if (_ProbePending && _Clock - _LastUp < ProbeFailSec) _ProbeDelay = System.Math.Min(ProbeMaxSec, _ProbeDelay * 2);
                    _ProbePending = false;
                    _DownFromLevel = _Level;
                    // GPU cost goes with pixel count (scale squared): jump straight to the step that should
                    // fit the budget instead of walking down one 10% step per cooldown.
                    float want = Steps[_Level] * (float)System.Math.Sqrt(targetMs / avgFrame);
                    _Level++;
                    while (_Level < Steps.Length - 1 && Steps[_Level] > want) _Level++;
                    _LastDown = _Clock;
                    _MissWindows = 0;
                    _DownFromMs = avgFrame;
                    _CheckWindows = 2;
                    PPXDepthEngine.DynamicScale = Scale;
                }
                return;
            }

            _MissWindows = 0;
            _HoldTime += windowLen;
            // a step up that held: settle the backoff again (only then - a failed probe keeps it)
            if (_ProbePending && _Clock - _LastUp > ProbeHeldSec)
            {
                _ProbePending = false;
                _ProbeDelay = ProbeBaseSec;
            }
            if (_Level == 0) return;

            // Busy time can't show headroom while VSync blocks in Present, so a long clean stretch also
            // earns a (backed-off) probe up.
            bool headroom = avgBusy < targetMs * HeadroomFactor;
            if ((headroom && _HoldTime >= HeadroomHoldSec) || _HoldTime >= _ProbeDelay)
            {
                _Level--;
                _LastUp = _Clock;
                _ProbePending = true;
                _HoldTime = 0;
                PPXDepthEngine.DynamicScale = Scale;
            }
        }

        private static void ClearWindow()
        {
            _WinTime = _WinFrameMs = _WinBusyMs = 0;
            _WinFrames = 0;
        }
    }
}
