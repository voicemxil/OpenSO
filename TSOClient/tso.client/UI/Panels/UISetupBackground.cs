using FSO.Client.GameContent;
using FSO.Client.UI.Controls;
using FSO.Client.UI.Framework;
using FSO.Common;
using FSO.Common.Utils;
using FSO.Files;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.IO;

namespace FSO.Client.UI.Panels
{
    public class UISetupBackground : UIContainer
    {
        /// <summary>
        /// A virtual 800x600 canvas, scaled to the window height and centred, for screens that overlay
        /// their own captions on the background.
        /// </summary>
        public UIContainer BackgroundCtnr;
        public UIImage Background;

        /// <summary>
        /// The point of the background image (as a fraction of its size) that stays closest to the middle
        /// of the window when the image is cropped: the snow-capped peak and river bend of the Genesis map.
        /// </summary>
        private static readonly Vector2 FocalPoint = new Vector2(0.55f, 0.38f);

        public UISetupBackground()
        {
            /** Background image **/
            Texture2D setupTex;

            string[] splashes = null;

            try
            {
                splashes = File.ReadAllLines("Content/SplashScreens/list.txt");

                // Validate that the listed splash screens exist.
                for (int i = 0; i < splashes.Length; i++)
                {
                    string path = Path.Combine(FSOEnvironment.ContentDir, "SplashScreens", splashes[i]);

                    if (File.Exists(path))
                    {
                        splashes[i] = path;
                    }
                    else
                    {
                        // The list is not valid.
                        splashes = null;
                        break;
                    }
                }
            }
            catch (FileNotFoundException)
            {
                // Just attempt to load the regular setup.png.
            }
            catch (DirectoryNotFoundException)
            {
                // Just attempt to load the regular setup.png.
            }

            if (splashes != null && splashes.Length > 0)
            {
                Random rng = new Random();
                using (var logostrm = File.Open(splashes[rng.Next(splashes.Length)], FileMode.Open, FileAccess.Read, FileShare.Read))
                    setupTex = ImageLoader.FromStream(GameFacade.GraphicsDevice, logostrm);
            }
            else if (File.Exists("Content/setup.png")) //Compatible with the previous version
            {
                using (var logostrm = File.Open("Content/setup.png", FileMode.Open, FileAccess.Read, FileShare.Read))
                    setupTex = ImageLoader.FromStream(GameFacade.GraphicsDevice, logostrm);
            }

            else setupTex = GetTexture((ulong)FileIDs.UIFileIDs.setup);
            Background = new UIImage(setupTex);
            Add(Background);

            BackgroundCtnr = new UIContainer();
            Add(BackgroundCtnr);

            Layout();
        }

        /// <summary>
        /// Cover-crops the image over the whole window (never letterboxed, never stretched) and
        /// re-centres the caption canvas.
        /// </summary>
        private void Layout()
        {
            var screenWidth = GlobalSettings.Default.GraphicsWidth;
            var screenHeight = GlobalSettings.Default.GraphicsHeight;

            var tex = Background.Texture;
            var cover = Math.Max(screenWidth / (float)tex.Width, screenHeight / (float)tex.Height);
            var width = tex.Width * cover;
            var height = tex.Height * cover;

            Background.SetSize(width, height);
            Background.X = MathHelper.Clamp(screenWidth / 2f - FocalPoint.X * width, screenWidth - width, 0);
            Background.Y = MathHelper.Clamp(screenHeight / 2f - FocalPoint.Y * height, screenHeight - height, 0);

            var scale = screenHeight / 600.0f;
            BackgroundCtnr.ScaleX = BackgroundCtnr.ScaleY = scale;
            BackgroundCtnr.X = (screenWidth - (800 * scale)) / 2;
        }

        public override void GameResized()
        {
            base.GameResized();
            Layout();
        }

        public override void Draw(UISpriteBatch batch)
        {
            var ScreenWidth = GlobalSettings.Default.GraphicsWidth;
            var ScreenHeight = GlobalSettings.Default.GraphicsHeight;

            DrawLocalTexture(batch, TextureGenerator.GetPxWhite(batch.GraphicsDevice), null, Vector2.Zero, new Vector2(ScreenWidth, ScreenHeight), new Color(0x0A, 0x16, 0x26), 0f);
            base.Draw(batch);
        }

    }
}
