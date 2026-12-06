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
            Apply(s, Environment.GetEnvironmentVariable("OPENSO_VISTA"));
            return s;
        }

        // Live tuning: OPENSO_VISTA_FILE names a text file in the OPENSO_VISTA format (one or more
        // Name=value, separated by ';', ',' or new lines). It is re-read when it changes, on top of
        // the defaults and OPENSO_VISTA, so values can be tuned while watching the game.
        private static readonly string TuningFile = Environment.GetEnvironmentVariable("OPENSO_VISTA_FILE");
        private static VistaSettings _Live;
        private static DateTime _LiveStamp;
        private static long _LiveCheckedAt;

        /// <summary>
        /// The settings to use this frame: <paramref name="loaded"/>, or with OPENSO_VISTA_FILE set, the
        /// file's latest values (checked twice a second). A new object whenever the values change.
        /// </summary>
        public static VistaSettings Live(VistaSettings loaded)
        {
            if (string.IsNullOrEmpty(TuningFile)) return loaded;
            long now = Environment.TickCount64;
            if (_Live != null && now - _LiveCheckedAt < 500) return _Live;
            _LiveCheckedAt = now;
            try
            {
                var stamp = System.IO.File.Exists(TuningFile) ? System.IO.File.GetLastWriteTimeUtc(TuningFile) : DateTime.MinValue;
                if (_Live == null || stamp != _LiveStamp)
                {
                    _LiveStamp = stamp;
                    var s = Load();
                    if (stamp != DateTime.MinValue)
                    {
                        Console.WriteLine("Vista V3 tuning: reloading " + TuningFile);
                        Apply(s, System.IO.File.ReadAllText(TuningFile));
                    }
                    _Live = s;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("Vista V3 tuning: could not read " + TuningFile + ": " + e.Message);
                _Live = _Live ?? loaded;
            }
            return _Live;
        }

        private static void Apply(VistaSettings s, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var part in text.Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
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
        }
    }
}
