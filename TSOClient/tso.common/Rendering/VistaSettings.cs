using System;
using System.Globalization;

namespace FSO.Common.Rendering
{
    /// <summary>
    /// Vista V3 tuning shared by every backend: the Vista3Settings defaults (vista3.h) with OpenSO's
    /// changes, plus any OPENSO_VISTA overrides. For tuning without a rebuild:
    ///   OPENSO_VISTA="ChangeStrength=1.5;ClipTrustK=1.0"
    /// Names are the fields below (the Vista3Constants setting fields). Unknown names are ignored.
    /// OPENSO_VISTA=off turns Vista off (Cosmic TAA instead).
    /// </summary>
    public sealed class VistaSettings
    {
        public float SigmaMin = 0.35f, HistorySharpness = 0.65f, BlurComp = 0.45f, FramesN0 = 16f;
        public float DepthTol = 0.04f, NoiseFloor = 0.0055f, GammaMin = 1f, GammaSteady = 2.5f;
        public float GammaStill = 4f, ClipTrustK = 0.6f, ResampleBlur = 0.35f, BlurBudget = 1f;
        // 1.0 upstream. The game's fine surface detail (8-bit sRGB textures, high contrast at small scale)
        // normalises its change score down, so shading changes there were detected too late and left faint
        // ghosts; 1.25 flushes them sooner.
        public float ChangeStrength = 1.25f, BiasRate = 0.015f, LockDecay = 0.9f, EdgeSeed = 1f;

        /// <summary>OPENSO_VISTA=off: never use Vista (Cosmic TAA instead), e.g. to compare the two.</summary>
        public static readonly bool Off = string.Equals(Environment.GetEnvironmentVariable("OPENSO_VISTA")?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

        /// <summary>Defaults plus the OPENSO_VISTA overrides, read now.</summary>
        public static VistaSettings Load()
        {
            var s = new VistaSettings();
            var env = Environment.GetEnvironmentVariable("OPENSO_VISTA");
            if (string.IsNullOrWhiteSpace(env)) return s;
            foreach (var part in env.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=');
                if (kv.Length != 2) continue;
                var field = typeof(VistaSettings).GetField(kv[0].Trim());
                if (field == null || field.FieldType != typeof(float)) continue;
                if (float.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    field.SetValue(s, value);
                    Console.WriteLine($"Vista V3 tuning: {field.Name} = {value}");
                }
            }
            return s;
        }
    }
}
