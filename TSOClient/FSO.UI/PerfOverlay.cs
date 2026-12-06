using FSO.Common;
using FSO.Common.Utils;
using FSO.Client.UI.Framework;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Diagnostics;

namespace FSO.Client.UI
{
    /// <summary>
    /// OpenSO: graphics debug overlay (Graphics Options > Debug > Performance Overlay). Top-left corner,
    /// drawn after the rest of the UI: frame rate and frame times over the last half second, and the
    /// render resolution with what dynamic resolution is doing to it.
    /// </summary>
    public static class PerfOverlay
    {
        public static bool Enabled;

        private const double WINDOW_SEC = 0.5;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double _Last = -1, _WinStart, _WinSum, _WinWorst;
        private static int _WinFrames;
        private static string[] _Lines = { "" };

        public static void Draw(UISpriteBatch batch)
        {
            if (!Enabled)
            {
                _Last = -1; // restart the window when shown again
                return;
            }
            double now = Clock.Elapsed.TotalSeconds;
            if (_Last < 0)
            {
                _WinStart = now; _WinSum = _WinWorst = 0; _WinFrames = 0;
                _Lines = new[] { "measuring..." };
            }
            else
            {
                double ms = (now - _Last) * 1000.0;
                _WinSum += ms;
                if (ms > _WinWorst) _WinWorst = ms;
                _WinFrames++;
            }
            _Last = now;
            if (now - _WinStart >= WINDOW_SEC && _WinFrames > 0)
            {
                _Lines = BuildLines(_WinFrames / (now - _WinStart), _WinSum / _WinFrames, _WinWorst);
                _WinStart = now; _WinSum = _WinWorst = 0; _WinFrames = 0;
            }
            DrawLines(batch, _Lines);
        }

        private static string[] BuildLines(double fps, double avgMs, double worstMs)
        {
            var lines = new System.Collections.Generic.List<string>
            {
                $"{fps:0} fps   {avgMs:0.0} ms avg   {worstMs:0.0} ms worst"
            };
            // The pipeline is render (input) -> temporal output -> spatial upscale to the window, so each
            // stage is shown as a fraction of the next one, not of the window.
            var bb = PPXDepthEngine.GetBackbuffer();
            var output = PPXDepthEngine.ChainSize();
            // Without temporal upscaling there is no separate output stage: the scene renders at the output
            // resolution setting and the spatial upscaler takes it straight to the window.
            var rendered = PPXDepthEngine.RenderSize; // under dynamic resolution, the used part of the targets
            if (!PPXDepthEngine.TAAUEnabled && bb != null) output = rendered;
            var window = PPXDepthEngine.ScreenSize();
            if (bb != null)
                lines.Add($"Render  {rendered.X}x{rendered.Y}  ({Pct(rendered.Y, output.Y)} of output)");
            lines.Add($"Output  {output.X}x{output.Y}  ({Pct(output.Y, window.Y)} of window)");
            lines.Add($"Window  {window.X}x{window.Y}");
            if (DynamicResolution.Enabled)
            {
                // The applied reduction, which can be less than the controller's step: the render never
                // drops below half the output resolution (PPXDepthEngine.ApplyDynamicScale).
                float step = DynamicResolution.Scale;
                float user = PPXDepthEngine.UserRenderScale;
                float applied = user > 0f ? PPXDepthEngine.SSAA / user : step;
                string dyn = $"Dynamic res  {applied * 100f:0}% of the render setting";
                if (applied > step + 0.005f) dyn += $"  (step {step * 100f:0}%, held at the 50%-of-output minimum)";
                lines.Add(dyn);
            }
            else
                lines.Add("Dynamic res  off");
            return lines.ToArray();
        }

        private static string Pct(int a, int b) => b > 0 ? $"{100.0 * a / b:0}%" : "-";

        private static void DrawLines(UISpriteBatch batch, string[] lines)
        {
            float dpi = FSOEnvironment.DPIScaleFactor;
            TextStyle style = TextStyle.DefaultLabel.Clone();
            style.Color = Color.White;
            style.Size = (int)(9 * dpi);
            var scale = new Vector2(style.Scale, style.Scale);

            float lineH = 14 * dpi;
            float width = 0;
            foreach (var l in lines) width = System.Math.Max(width, style.MeasureString(l).X);
            var origin = new Vector2(6 * dpi, 6 * dpi);
            var px = TextureGenerator.GetPxWhite(batch.GraphicsDevice);
            batch.Draw(px, new Rectangle((int)origin.X - 4, (int)origin.Y - 2, (int)(width + 8 * dpi), (int)(lineH * lines.Length + 4)),
                Color.Black * 0.6f);

            var pos = origin;
            foreach (var l in lines)
            {
                if (style.VFont != null)
                {
                    batch.End();
                    style.VFont.Draw(batch.GraphicsDevice, l, pos, Color.White, scale, null);
                    batch.Begin();
                }
                else
                    batch.DrawString(style.SpriteFont, l, pos, Color.White, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
                pos.Y += lineH;
            }
        }
    }
}
