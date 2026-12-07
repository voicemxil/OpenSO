using FSO.Common;
using System.Text.RegularExpressions;

namespace FSO.Client.Utils
{
    /// <summary>
    /// Graphics presets (GRAPHICS_PRESETS_PLAN.md). A preset is only a set of values written into
    /// GlobalSettings; nothing stores which preset is active. The options dialog derives the name by
    /// comparing the current settings with each preset (no match = Custom), so a manual change can never
    /// leave a stale preset label behind.
    ///
    /// Presets leave personal preferences alone: UI scale, 2x world, 2D/3D mode, edge scrolling, VSync,
    /// texture compression, transitions, the city skybox and the debug views.
    /// </summary>
    public static class GraphicsPresets
    {
        public enum Preset { BatterySaver = 0, Low = 1, Medium = 2, High = 3, Ultra = 4 }

        public static readonly string[] Names = { "Battery Saver", "Low", "Medium", "High", "Ultra" };

        private const int FPS_DISPLAY = -1, FPS_UNLIMITED = 0;
        // standard upscaler tiers (display or output / input ratio 3.0, 2.0, 1.7, 1.5, 1.3, 1.0)
        private const float ULTRA_PERFORMANCE = 1f / 3.0f, PERFORMANCE = 1f / 2.0f, BALANCED = 1f / 1.7f,
            QUALITY = 1f / 1.5f, ULTRA_QUALITY = 1f / 1.3f, NATIVE = 1f;
        private const int AA_FXAA = 1, AA_SMAA = 2, AA_TEMPORAL = 3;
        private const int SPATIAL_FSR = 0;
        private const float MOTION_BLUR_3 = 0.15f;

        private struct Values
        {
            public int FrameRateLimit;
            public float Output;         // output resolution, fraction of the window
            public float Temporal;       // temporal AA input / output ratio (temporal presets only)
            public bool DynamicResolution;
            public int AA;               // AA_FXAA / AA_SMAA / AA_TEMPORAL (Vista V3 where available, else Cosmic TAA)
            public int Spatial;          // spatial upscaler, output -> window: 0 = FSR 1, 2 = sharp bilinear
            public float Sharpen;        // RCAS amount; 0 = off (temporal tiers get the resolve's own sharpening)
            public int Shadows;
            public int Lighting;         // 0 off, 1 FSO, 2 + walls, 3 + objects
            public bool Complex;
            public int Surroundings;     // 0 none, 1 empty, 2 full
            public bool CityShadows;
            public bool Bloom;
            public bool AO;
            public float MotionBlur;     // 0 = off, else per-pixel at this strength
        }

        // Dynamic resolution holds a frame-rate target, so presets that use it cap at 60 fps: matching a
        // high-refresh display would push the render resolution down to its floor just to chase the refresh.
        private static readonly Values[] Table =
        {
            // Battery Saver
            new Values { FrameRateLimit = 30, Output = PERFORMANCE, Temporal = NATIVE, DynamicResolution = true, AA = AA_FXAA,
                Spatial = SPATIAL_FSR, Sharpen = 0.25f, Shadows = 512, Lighting = 1, Complex = false, Surroundings = 0,
                CityShadows = false, Bloom = false, AO = false, MotionBlur = 0f },
            // Low
            new Values { FrameRateLimit = 60, Output = BALANCED, Temporal = NATIVE, DynamicResolution = true, AA = AA_SMAA,
                Spatial = SPATIAL_FSR, Sharpen = 0.25f, Shadows = 512, Lighting = 1, Complex = false, Surroundings = 1,
                CityShadows = false, Bloom = false, AO = false, MotionBlur = 0f },
            // Medium
            new Values { FrameRateLimit = 60, Output = QUALITY, Temporal = NATIVE, DynamicResolution = true, AA = AA_SMAA,
                Spatial = SPATIAL_FSR, Sharpen = 0.2f, Shadows = 1024, Lighting = 2, Complex = false, Surroundings = 2,
                CityShadows = true, Bloom = false, AO = false, MotionBlur = 0f },
            // High
            new Values { FrameRateLimit = FPS_DISPLAY, Output = NATIVE, Temporal = ULTRA_QUALITY, DynamicResolution = false, AA = AA_TEMPORAL,
                Spatial = SPATIAL_FSR, Sharpen = 0f, Shadows = 2048, Lighting = 3, Complex = true, Surroundings = 2,
                CityShadows = true, Bloom = true, AO = false, MotionBlur = 0f },
            // Ultra
            new Values { FrameRateLimit = FPS_UNLIMITED, Output = NATIVE, Temporal = NATIVE, DynamicResolution = false, AA = AA_TEMPORAL,
                Spatial = SPATIAL_FSR, Sharpen = 0f, Shadows = 2048, Lighting = 3, Complex = true, Surroundings = 2,
                CityShadows = true, Bloom = true, AO = true, MotionBlur = MOTION_BLUR_3 },
        };

        // --- output cap (large displays on integrated GPUs) -----------------------------------------

        // Output pixel budgets by Apple chip tier. The temporal resolve and the post chain scale with
        // output pixels, so a Retina window (about 7 MP) costs a base chip most of its frame. Base: about
        // the 1x point size of a 14" MacBook Pro window; Pro: 75% of a 7 MP window. Max / Ultra: none.
        // Pro and Max values are estimates until measured on that hardware.
        private const double BUDGET_APPLE_BASE = 1.8e6, BUDGET_APPLE_PRO = 4.0e6;
        private const float CAP_FLOOR = 0.5f; // never below half the window (its 1x size on Retina)

        /// <summary>
        /// Highest output resolution the presets use on this machine (fraction of the window; 1 = no
        /// cap). Set once at startup by <see cref="DetectHardware"/> from the GPU and window size.
        /// </summary>
        public static float OutputCap { get; private set; } = 1f;

        /// <summary>Work out <see cref="OutputCap"/> from the GPU name and the window's pixel count.</summary>
        public static void DetectHardware(string gpu, int windowPixels)
        {
            OutputCap = CapFor(gpu, windowPixels);
        }

        public static float CapFor(string gpu, int windowPixels)
        {
            if (string.IsNullOrWhiteSpace(gpu) || windowPixels <= 0) return 1f;
            var g = gpu.ToLowerInvariant();
            if (!g.StartsWith("apple")) return 1f;
            double budget;
            if (g.Contains(" max") || g.Contains(" ultra")) return 1f;
            else if (g.Contains(" pro")) budget = BUDGET_APPLE_PRO;
            else budget = BUDGET_APPLE_BASE;
            if (windowPixels <= budget) return 1f;
            // whole percent, rounded down, so the cap really stays inside the budget
            float cap = (float)Math.Floor(Math.Sqrt(budget / windowPixels) * 100.0) / 100f;
            return Math.Clamp(cap, CAP_FLOOR, 1f);
        }

        /// <summary>A preset's values on this machine: the output capped, and High's temporal mode
        /// dropping to Quality when it is (the capped output already costs it detail). On OpenGL only
        /// Ultra keeps temporal AA; High uses SMAA there.</summary>
        private static Values Resolve(Preset preset)
        {
            var v = Table[(int)preset];
            // Vista V3 is much dearer on OpenGL than on DirectX: SMAA in its place cut the frame cost by
            // about a third (Apple M4), so temporal AA is opt-in there (Ultra, or the options dialog)
            if (!FSOEnvironment.DirectX && v.AA == AA_TEMPORAL && preset != Preset.Ultra)
            {
                v.AA = AA_SMAA;
                v.Temporal = NATIVE;
            }
            if (v.Output > OutputCap + 0.001f)
            {
                v.Output = OutputCap;
                if (v.AA == AA_TEMPORAL) { if (preset == Preset.High) v.Temporal = QUALITY; }
                // upscaled with no temporal resolve to sharpen it
                else if (v.Sharpen <= 0f) v.Sharpen = Table[(int)Preset.Medium].Sharpen;
            }
            return v;
        }

        /// <summary>Write a preset's values into the settings (the caller saves and applies them).</summary>
        public static void Write(GlobalSettings s, Preset preset)
        {
            var v = Resolve(preset);
            s.FrameRateLimit = v.FrameRateLimit;
            s.OutputScale = v.Output;
            s.TemporalScale = v.Temporal;
            s.DynamicResolution = v.DynamicResolution;
            s.MSAALevel = 0;
            s.PostAA = v.AA == AA_SMAA ? 3 : (v.AA == AA_FXAA ? 1 : 0);
            s.TAA = v.AA == AA_TEMPORAL;
            s.TAALite = false;
            if (!s.TAA) s.TAADebug = false;
            s.Upscaler = v.Spatial;
            s.SharpenAmount = v.Sharpen;
            s.Sharpen = v.Sharpen > 0f ? 1 : 0;
            s.ShadowQuality = v.Shadows;
            s.LightingMode = v.Lighting;
            s.DirectionalLight3D = true;
            s.ComplexShaders = v.Complex;
            s.SurroundingLotMode = v.Surroundings;
            s.CityShadows = v.CityShadows;
            s.Bloom = v.Bloom;
            s.AO = v.AO;
            s.MotionBlur = v.MotionBlur > 0f ? 2 : 0;
            if (v.MotionBlur > 0f) s.MotionBlurAmount = v.MotionBlur;
            s.Weather = true;
            s.SyncRenderScale();
            s.AntiAlias = (s.RenderScale > 1f) ? 2 : ((s.MSAALevel > 0 || s.PostAA > 0) ? 1 : 0);
        }

        /// <summary>The preset the current settings match exactly, or null (Custom).</summary>
        public static Preset? Match(GlobalSettings s)
        {
            for (int i = 0; i < Table.Length; i++)
                if (Matches(s, Resolve((Preset)i))) return (Preset)i;
            return null;
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 0.002f;

        private static bool Matches(GlobalSettings s, Values v)
        {
            int aa = s.MSAALevel > 0 ? -1
                : s.TAA ? AA_TEMPORAL
                : s.PostAA >= 2 ? AA_SMAA
                : s.PostAA == 1 ? AA_FXAA : 0;
            float sharpen = s.Sharpen > 0 ? s.SharpenAmount : 0f;
            float blur = s.MotionBlur == 2 ? s.MotionBlurAmount : 0f;
            // the temporal ratio only matters with temporal AA; the spatial upscaler only below 100% output
            // or with dynamic resolution
            bool spatialUsed = v.Output < 0.999f || v.DynamicResolution;
            return s.FrameRateLimit == v.FrameRateLimit
                && Near(s.OutputScale, v.Output)
                && (v.AA != AA_TEMPORAL || Near(s.TemporalScale, v.Temporal))
                && s.DynamicResolution == v.DynamicResolution
                && aa == v.AA
                && (!spatialUsed || (s.Upscaler == 2 ? 2 : 0) == v.Spatial)
                && Near(sharpen, v.Sharpen)
                && s.ShadowQuality == v.Shadows
                && s.LightingMode == v.Lighting
                && s.DirectionalLight3D
                && s.ComplexShaders == v.Complex
                && s.SurroundingLotMode == v.Surroundings
                && s.CityShadows == v.CityShadows
                && s.Bloom == v.Bloom
                && s.AO == v.AO
                && Near(blur, v.MotionBlur)
                && s.Weather;
        }

        // --- first run ----------------------------------------------------------------------------

        /// <summary>
        /// Pick a preset from the GPU name for a brand-new install. Never picks Ultra (opt-in) or
        /// Battery Saver; anything unrecognised gets Medium.
        /// </summary>
        public static Preset PickForHardware(string gpu)
        {
            if (string.IsNullOrWhiteSpace(gpu)) return Preset.Medium;
            var g = gpu.ToLowerInvariant();

            // software renderers
            if (g.Contains("llvmpipe") || g.Contains("swiftshader") || g.Contains("basic render") || g.Contains("softpipe"))
                return Preset.Low;

            // Apple Silicon: base chips Medium, Pro / Max / Ultra High
            if (g.Contains("apple m") || g.StartsWith("apple"))
                return (g.Contains(" pro") || g.Contains(" max") || g.Contains(" ultra")) ? Preset.High : Preset.Medium;

            if (g.Contains("intel"))
            {
                // discrete Arc cards carry a model number (A770, B580); "Arc Graphics" is integrated
                if (Regex.IsMatch(g, @"arc.*\b[ab]\d{3}")) return Preset.High;
                return Preset.Low; // UHD / Iris / HD Graphics / integrated Arc
            }

            if (g.Contains("amd") || g.Contains("radeon") || g.Contains("ati "))
            {
                // APUs: "Radeon(TM) Graphics", "Radeon Vega 8", "Radeon 780M" (no RX / Pro model)
                bool apu = Regex.IsMatch(g, @"radeon(\(tm\))?\s*graphics") || g.Contains("vega")
                    || Regex.IsMatch(g, @"radeon(\(tm\))?\s*\d{3}m\b");
                if (apu && !g.Contains(" rx")) return Preset.Low;
                return Preset.High;
            }

            if (g.Contains("nvidia") || g.Contains("geforce") || g.Contains("quadro") || g.Contains("rtx"))
                return Preset.High;

            return Preset.Medium;
        }

        /// <summary>The GPU's name: the adapter description on DirectX, GL_RENDERER otherwise.</summary>
        public static string QueryGPUName(Microsoft.Xna.Framework.Graphics.GraphicsDevice gd)
        {
            try
            {
                if (FSOEnvironment.DirectX)
                    return gd?.Adapter?.Description ?? Microsoft.Xna.Framework.Graphics.GraphicsAdapter.DefaultAdapter.Description;

                return Common.Utils.Interop.SDL2Interop.GetGLRenderer();
            }
            catch
            {
                return null;
            }
        }

    }
}
