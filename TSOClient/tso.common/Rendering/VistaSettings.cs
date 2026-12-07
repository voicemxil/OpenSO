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
        // OpenSO: HistorySharpness 0.55 / BlurComp 0.28 (0.65 / 0.45 upstream), the designer's values for this
        // game: with ResampleBlur 0.16 the moving history is deeper, and a sharper fetch rings on it.
        public float SigmaMin = 0.35f, HistorySharpness = 0.55f, BlurComp = 0.28f, FramesN0 = 16f;
        // OpenSO (designer's values for this game): DepthTol 0.08 (0.04 upstream) for zoom-outs, GammaMin 1.25
        // (1) and GammaSteady 3 (2.5) so patterned walls and floors stay steady in motion.
        public float DepthTol = 0.08f, NoiseFloor = 0.0055f, GammaMin = 1.25f, GammaSteady = 3f;
        // ResampleBlur 0.16 (0.35 upstream): about 4-5 samples of steady moving history instead of 1.5-2.
        public float GammaStill = 4f, ClipTrustK = 0.6f, ResampleBlur = 0.16f, BlurBudget = 1f;
        // 1.0 upstream. The game's fine surface detail (8-bit sRGB textures, high contrast at small scale)
        // normalises its change score down, so shading changes there were detected too late and left faint
        // ghosts; 1.6 flushes them sooner (animated dance-floor tiles at 3x).
        // OpenSO: LockDecay 0.8 (0.9 upstream) releases the thin-feature lock sooner; EdgeSeed 1.5 (1.0)
        // strengthens the edge reconstruction of newly revealed pixels (foliage against the sky).
        public float ChangeStrength = 1.6f, BiasRate = 0.015f, LockDecay = 0.8f, EdgeSeed = 1.5f;
        // OpenSO: motion bound clamp margin (0.15 upstream) and the speed it reaches full strength (0.5 px/frame).
        public float HullMargin = 0.2f, BoundSpeed = 0.75f;
        // OpenSO: still-surface rule weight on edge pixels that only partly overlapped the nearer surface
        // (real reveals are always full). Lower keeps silhouettes anti-aliased while panning; higher clears
        // the last edge trace sooner.
        public float StillCap = 0.75f;
        // Host side, not shader constants: the scene's texture mip bias under temporal AA is
        // max(MipBiasFloor, log2(render / output) * MipBiasScale). See PPXDepthEngine.TAAMipBias.
        public float MipBiasFloor = -0.25f, MipBiasScale = 1f;
        // The same floor for reconstructed / remeshed objects, which may take a sharper bias than walls and floors.
        public float ObjectMipBiasFloor = -0.25f;
        // LOCAL TUNING (OpenGL only for now): the static splat sigma reached at 2x upscale and beyond, in display
        // pixels. 0.40 is the literal in vista3.hlsl; lower is sharper at low render scales but needs more frames
        // to cover every output pixel. Bake the chosen value into both shaders and drop this when settled.
        public float SigmaUp = 0.35f;
        // LOCAL TUNING (OpenGL only): 0 switches the designer's static pop-in / pop-out rule off, for A/B.
        public float PopRule = 1f;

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
