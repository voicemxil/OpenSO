using FSO.Client.UI.Framework;
using FSO.Common.Utils;
using Microsoft.Xna.Framework;

namespace FSO.Client.UI.Panels
{
    /// <summary>
    /// A navy shade over the left of the login background, so the wordmark and login dialog stand out from
    /// the map while the rest of the picture stays clear.
    /// </summary>
    public class UILoginScrim : UIElement
    {
        private static readonly Color Navy = new Color(0x0A, 0x16, 0x26);
        private const float Strength = 0.78f;
        private const int Steps = 96;

        /// <summary>Width held at full strength before the fade begins.</summary>
        public int SolidWidth;

        public override void Draw(UISpriteBatch batch)
        {
            if (!Visible) return;
            var screenWidth = GlobalSettings.Default.GraphicsWidth;
            var screenHeight = GlobalSettings.Default.GraphicsHeight;
            var px = TextureGenerator.GetPxWhite(batch.GraphicsDevice);

            DrawLocalTexture(batch, px, null, Vector2.Zero, new Vector2(SolidWidth, screenHeight), Navy * Strength);

            var fade = MathHelper.Max(420, screenWidth * 0.4f);
            for (int i = 0; i < Steps; i++)
            {
                // Shared integer edges, so neighbouring strips neither overlap nor leave a seam.
                var from = SolidWidth + (int)(fade * i / Steps);
                var to = SolidWidth + (int)(fade * (i + 1) / Steps);
                var t = (i + 0.5f) / Steps;
                var alpha = Strength * (1 - t * t * (3 - 2 * t));
                DrawLocalTexture(batch, px, null, new Vector2(from, 0), new Vector2(to - from, screenHeight), Navy * alpha);
            }
        }
    }
}
