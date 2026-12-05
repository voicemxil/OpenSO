using System;
using System.IO;
using FSO.Client.UI.Framework;
using FSO.Client.UI.Controls;
using FSO.Client.UI.Panels;
using FSO.Server.Protocol.Authorization;
using FSO.Files;
using FSO.Client.Utils;
using FSO.Client.Regulators;
using FSO.Client.UI.Model;
using FSO.HIT;
using FSO.Common;
using FSO.Server.Clients;
using Ninject;
using System.Net.NetworkInformation;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FSO.Common.Utils;
using FSO.Common.Rendering.Framework.Model;

using FSO.Client.UI.Archive;
using Microsoft.Xna.Framework.Graphics;

namespace FSO.Client.UI.Screens
{
    public class LoginScreen : GameScreen, IDisposable
    {
        private UISetupBackground Background;
        private UILoginScrim Scrim;
        private UIImage Logo;
        public UILoginDialog LoginDialog;
        public UILoginProgress LoginProgress;
        private UILabel VersionLabel;

        /// <summary>Gap from the window edges for the version text, matching LoginProgress's inset.</summary>
        private const int VersionMargin = 20;
        /// <summary>Height reserved for the single-line version caption. UILabel only reports a Size when
        /// one was explicitly assigned, so the bottom inset is measured from this instead.</summary>
        private const int VersionLineHeight = 14;
        /// <summary>Inset of the sandbox button from the window's top-left corner.</summary>
        private const int CornerMargin = 20;
        /// <summary>Vertical space between the wordmark and the login dialog.</summary>
        private const int LogoGap = 18;

        private UIAlert LastAlert;

        private LoginRegulator Regulator;

        public LoginScreen(LoginRegulator regulator)
        {
            this.Regulator = regulator;
            regulator.Logout();
            
            HITVM.Get().PlaySoundEvent(UIMusic.None);
            GlobalSettings.Default.Save();

            if (Content.Content.Get().TS1)
            {
                //load the sandbox screen in neighbourhood view mode
                GameThread.NextUpdate(x =>
                {
                    FSOFacade.Controller.EnterSandboxMode("", false);
                });
            }

            Background = new UISetupBackground();
            this.Add(Background);

            Scrim = new UILoginScrim();
            this.Add(Scrim);

            /** Client version — pinned to the WINDOW's bottom-left, not to the background image.
                The setup background is larger than the default window, so anchoring the caption inside
                BackgroundCtnr (at a fixed y of 558) pushed it past the window edge and out of sight.
                Anchoring to ScreenWidth/ScreenHeight is what LoginProgress already does. Added after the
                background so it draws on top of it. **/
            VersionLabel = new UILabel();
            VersionLabel.Caption = "Version " + GlobalSettings.Default.ClientVersion;
            this.Add(VersionLabel);

            Logo = new UIImage(LoadContentTexture("openso_wordmark.png"));
            this.Add(Logo);

            /** Progress bar **/
            LoginProgress = new UILoginProgress();
            LoginProgress.Opacity = 0.9f;
            this.Add(LoginProgress);

            /** Login dialog **/
            LoginDialog = new UILoginDialog(Login);
            LoginDialog.Opacity = 0.9f;
            this.Add(LoginDialog);

            PositionControls();

            //Add(new UIArchiveJoinDialog());

            bool usernamePopulated = false;

            var loginIniFile = GameFacade.GameFilePath("login.ini");
            if (File.Exists(loginIniFile)){
                var iniFile = IniFile.Read(loginIniFile);
                if (iniFile.ContainsKey("LastSession")){
                    LoginDialog.Username = iniFile["LastSession"]["UserName"];
                    usernamePopulated = true;
                }
            }

            if (!FSOEnvironment.SoftwareKeyboard)
            {
                if (usernamePopulated)
                {
                    LoginDialog.FocusPassword();
                }
                else
                {
                    LoginDialog.FocusUsername();
                }
            }

            var ui = Content.Content.Get().CustomUI;
            var gd = GameFacade.GraphicsDevice;

            var gameplayButton = new UIButton(ui.Get("mode_sandboxbtn.png").Get(gd))
            {
                Tooltip = GameFacade.Strings.GetString("f133", "1"),
                Y = CornerMargin,
                X = CornerMargin
            };
            this.Add(gameplayButton);
            gameplayButton.OnButtonClick += new ButtonClickDelegate(gameplayButton_OnButtonClick);

            // No route to upstream's archive screens from here: OpenSO is a stock-login client, and those
            // screens (join/host an archive server) carry FreeSO branding and have no way back to login.
            Regulator.OnError += AuthRegulator_OnError;
            Regulator.OnTransition += AuthRegulator_OnTransition;

            var compat = GlobalSettings.Default.CompatState;
            if (compat != -1 && compat < GlobalSettings.TARGET_COMPAT_STATE)
            {
                GameThread.NextUpdate(x =>
                {
                    GlobalShowAlert(new UIAlertOptions() { Message = GameFacade.Strings.GetString("f105", "2") }, true);
                    var settings = GlobalSettings.Default;
                    settings.CompatState = 0;
                    settings.LightingMode = 0;
                    settings.SurroundingLotMode = 0;
                    settings.CityShadows = false;
                    settings.AntiAlias = 0;
                    settings.MSAALevel = 0;
                    settings.SuperSampling = 1;
                    settings.OutputScale = 1f;
                    settings.TemporalScale = 1f;
                    settings.SyncRenderScale();
                    settings.PostAA = 0;
                    settings.Sharpen = 0;
                    settings.Save();

                    LotView.WorldConfig.Current = new LotView.WorldConfig()
                    {
                        LightingMode = settings.LightingMode,
                        SmoothZoom = settings.SmoothZoom,
                        SurroundingLots = settings.SurroundingLotMode,
                        AA = settings.AntiAlias,
                        MSAA = settings.MSAALevel,
                        SuperSampling = settings.SuperSampling,
                        RenderScale = settings.GetInputScale(),
                        OutputScale = settings.GetTemporalOutputScale(),
                        PostAA = settings.PostAA,
                        TAA = settings.TAA,
                        TAALite = settings.TAALite,
                        MotionBlur = settings.MotionBlur,
                        MotionBlurAmount = settings.MotionBlurAmount,
                        Bloom = settings.Bloom,
                        BloomThreshold = settings.BloomThreshold,
                        BloomIntensity = settings.BloomIntensity,
                        AO = settings.AO,
                        AORadius = settings.AORadius,
                        AOIntensity = settings.AOIntensity,
                        VelocityDebug = settings.VelocityDebug,
                        VelocityDebugDepth = settings.VelocityDebugDepth,
                        TAADebug = settings.TAADebug,
                        Upscaler = settings.Upscaler,
                        Sharpen = settings.Sharpen,
                        SharpenAmount = settings.SharpenAmount,
                        Weather = settings.Weather,
                        Directional = settings.DirectionalLight3D,
                        Complex = settings.ComplexShaders,
                        EnableTransitions = settings.EnableTransitions
                    };
                });
            }
            GameThread.NextUpdate(x =>
            {
                FSOFacade.Hints.TriggerHint("screen:login");

                //UIScreen.GlobalShowDialog(new Panels.Neighborhoods.UIBulletinDialog(), false);
                //Content.Content.Get().UIGraphics.ExportAll(GameFacade.GraphicsDevice);
            });

            var status = new UINetStatusTray();
            Add(status);
        }

        public override void Update(UpdateState state)
        {
            base.Update(state);
            if (state.NewKeys.Contains(Microsoft.Xna.Framework.Input.Keys.F1))
                FSOFacade.Controller.ToggleDebugMenu();
            if (state.ShiftDown && state.NewKeys.Contains(Microsoft.Xna.Framework.Input.Keys.F10))
            {
                GlobalSettings.Default.ClientVersion = "bad/version-23";
                UIAlert.Alert("Update Force", "Holding shift and pressing F10 will force the next login to re-update. Useful for fixing weird issues! Try log in now.", true);
            }
        }

        /// <summary>Anchors the version caption to the window's bottom-left corner.</summary>
        private void PositionVersionLabel()
        {
            if (VersionLabel == null) return;
            VersionLabel.X = VersionMargin;
            VersionLabel.Y = ScreenHeight - (VersionLineHeight + VersionMargin);
        }

        public override void GameResized()
        {
            base.GameResized();
            PositionControls(); // the window edges just moved
        }

        /// <summary>
        /// Lays the screen out as a left-hand column (wordmark over the login dialog), leaving the middle and
        /// right of the background clear, with the progress dialog in the bottom-right corner.
        /// </summary>
        private void PositionControls()
        {
            var dialogWidth = (int)LoginDialog.Width;
            var dialogHeight = (int)LoginDialog.Height;
            var progressWidth = (int)LoginProgress.Width;

            // Indent the column proportionally, but give the space back on narrow windows so that it
            // doesn't run under the progress dialog.
            var beforeProgress = ScreenWidth - (progressWidth + CornerMargin * 2) - dialogWidth;
            var columnX = Math.Max(CornerMargin, Math.Min((int)(ScreenWidth * 0.09f), beforeProgress));

            var logoTex = Logo.Texture;
            var logoHeight = dialogWidth * logoTex.Height / logoTex.Width;
            var columnHeight = logoHeight + LogoGap + dialogHeight;
            // Too short a window for both: keep the dialog, drop the wordmark.
            Logo.Visible = ScreenHeight >= columnHeight + CornerMargin * 6;
            if (!Logo.Visible) columnHeight = dialogHeight;
            var columnY = Math.Max(0, (ScreenHeight - columnHeight) / 2);

            Logo.SetSize(dialogWidth, logoHeight);
            Logo.X = columnX;
            Logo.Y = columnY;

            LoginDialog.X = columnX;
            LoginDialog.Y = columnY + columnHeight - dialogHeight;

            LoginProgress.X = ScreenWidth - (progressWidth + CornerMargin);
            LoginProgress.Y = ScreenHeight - ((int)LoginProgress.Height + CornerMargin);

            Scrim.SolidWidth = columnX + dialogWidth / 2;
            PositionVersionLabel();
        }

        private static Texture2D LoadContentTexture(string name)
        {
            using (var stream = File.Open(Path.Combine(FSOEnvironment.ContentDir, name), FileMode.Open, FileAccess.Read, FileShare.Read))
                return ImageLoader.FromStream(GameFacade.GraphicsDevice, stream);
        }

        public void Dispose()
        {
            Regulator.OnError -= AuthRegulator_OnError;
            Regulator.OnTransition -= AuthRegulator_OnTransition;
        }

        private void AuthRegulator_OnTransition(string state, object data)
        {
            switch (state)
            {
                case "NotLoggedIn":
                    SetProgress(1);
                    break;
                case "AuthLogin":
                    SetProgress(2);
                    break;
                case "InitialConnect":
                    SetProgress(3);
                    break;
                case "AvatarData":
                    SetProgress(4);
                    break;
                case "ShardStatus":
                    SetProgress(5);
                    break;
            }
        }

        private void AuthRegulator_OnError(object error)
        {
            if (error is Exception)
            {
                error = ErrorMessage.FromLiteral(error.ToString());// GameFacade.Strings.GetString("210", "17"));
            }

            if (error is ErrorMessage)
            {
                ErrorMessage errorMsg = (ErrorMessage)error;

                if (errorMsg.Message.StartsWith("INV-110")) {
                    LoginDialog.ClearPassword();
                }

                /** Error message intended for the user **/
                UIAlertOptions Options = new UIAlertOptions();
                Options.Message = errorMsg.Message;
                Options.Title = errorMsg.Title;
                Options.Buttons = errorMsg.Buttons;
                LastAlert = GlobalShowAlert(Options, true);
            }
        }

        /// <summary>
        /// Called by login button click in UILoginDialog
        /// </summary>
        public void Login()
        {
            if (LoginDialog.Username.Length == 0 || LoginDialog.Password.Length == 0) {
                if ( LastAlert != null )
                {
                    LoginScreen.RemoveDialog(LastAlert);
                }
                return;
            }

            //save the last username
            try
            {
                GlobalSettings.Default.LastUser = LoginDialog.Username;
                GlobalSettings.Default.Save();
            } catch
            {

            }

            Regulator.Login(new AuthRequest
            {
                Username = LoginDialog.Username,
                Password = LoginDialog.Password,
                ServiceID = "2147",
                Version = "2.5",
                ClientID = GetUID()
            });
        }

        private string GetUID()
        {
            var id =
            (
                from nic in NetworkInterface.GetAllNetworkInterfaces()
                where nic.OperationalStatus == OperationalStatus.Up
                select nic.GetPhysicalAddress().ToString()
            ).FirstOrDefault();

            return GetHashString(id ?? "");
        }

        public static string GetHashString(string input)
        {
            HashAlgorithm algorithm = SHA1.Create();
            StringBuilder sb = new StringBuilder();
            var hash = algorithm.ComputeHash(Encoding.UTF8.GetBytes(input));
            foreach (byte b in hash)
                sb.Append(b.ToString("X2"));

            return sb.ToString();
        }

        private void SetProgress(int stage)
        {
            var auth = FSOFacade.Kernel.Get<AuthClient>();
            LoginProgress.ProgressCaption = GameFacade.Strings.GetString("210", (stage + 3).ToString())
                .Replace("EA.COM", auth.BaseUrl.Substring(7).TrimEnd('/'));
            LoginProgress.Progress = 25 * (stage - 1);
        }

        void gameplayButton_OnButtonClick(UIElement button)
        {
            UIScreen.GlobalShowDialog(new UISandboxSelector(), true);
            return;
        }

        public override void Draw(UISpriteBatch batch)
        {
            base.Draw(batch);
        }
    }
}
