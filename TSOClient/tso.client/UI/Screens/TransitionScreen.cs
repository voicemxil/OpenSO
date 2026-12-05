using FSO.Client.UI.Archive;
using FSO.Client.UI.Controls;
using FSO.Client.UI.Framework;
using FSO.Client.UI.Panels;

namespace FSO.Client.UI.Screens
{
    public class TransitionScreen : GameScreen
    {
        protected UISetupBackground m_Background;
        protected UILabel VersionLabel;
        private UILoginProgress m_LoginProgress;
        private UIButton SandboxModeButton;

        /// <summary>
        /// Creates a new CityTransitionScreen.
        /// </summary>
        /// <param name="SelectedCity">The city being transitioned to.</param>
        /// <param name="CharacterCreated">If transitioning from CreateASim, this should be true.
        /// A CharacterCreateCity packet will be sent to the CityServer. Otherwise, this should be false.
        /// A CityToken packet will be sent to the CityServer.</param>
        public TransitionScreen()
        {
            /** Background image **/
            GameFacade.Cursor.SetCursor(Common.Rendering.Framework.CursorType.Hourglass);
            m_Background = new UISetupBackground();

            this.Add(m_Background);

            VersionLabel = new UILabel
            {
                Caption = "Version " + GlobalSettings.Default.ClientVersion,
                X = 20,
                Y = ScreenHeight - 34
            };
            this.Add(VersionLabel);

            m_LoginProgress = new UILoginProgress();
            m_LoginProgress.X = (ScreenWidth - (m_LoginProgress.Width + 20));
            m_LoginProgress.Y = (ScreenHeight - (m_LoginProgress.Height + 20));
            m_LoginProgress.Opacity = 0.9f;
            this.Add(m_LoginProgress);

            var status = new UINetStatusTray();
            Add(status);
        }

        public override void GameResized()
        {
            base.GameResized();
            VersionLabel.Y = ScreenHeight - 34;
            m_LoginProgress.X = (ScreenWidth - (m_LoginProgress.Width + 20));
            m_LoginProgress.Y = (ScreenHeight - (m_LoginProgress.Height + 20));
        }

        public bool ShowProgress
        {
            get
            {
                return m_LoginProgress.Visible;
            }
            set
            {
                m_LoginProgress.Visible = value;
            }
        }

        public void SetProgress(float progress, int stringIndex, string source = "251")
        {
            m_LoginProgress.ProgressCaption = GameFacade.Strings.GetString(source, (stringIndex).ToString());
            m_LoginProgress.Progress = progress;
        }

        public void SetProgressArchive(float progress, string message)
        {
            // TODO: localization
            m_LoginProgress.ProgressCaption = message;
            m_LoginProgress.Progress = progress;
        }

        public void ShowSandboxMode()
        {
            var ui = Content.Content.Get().CustomUI;
            var gd = GameFacade.GraphicsDevice;

            SandboxModeButton = new UIButton(ui.Get("mode_sandboxbtn.png").Get(gd))
            {
                Tooltip = GameFacade.Strings.GetString("f133", "1"),
                Y = 20,
                X = 20
            };
            this.Add(SandboxModeButton);
            SandboxModeButton.OnButtonClick += new ButtonClickDelegate(gameplayButton_OnButtonClick);
        }

        void gameplayButton_OnButtonClick(UIElement button)
        {
            UIScreen.GlobalShowDialog(new UISandboxSelector(), true);
            return;
        }

        public void SetSandboxVisibility(bool visible)
        {
            if (SandboxModeButton != null)
            {
                SandboxModeButton.Visible = visible;
            }
        }
    }

    public class TransitionScreenWithUpdate : TransitionScreen
    {
        // Upstream FreeSO hosts its in-client auto updater here. OpenSO updates through the
        // launcher instead, so this is just the plain transition screen.
        public TransitionScreenWithUpdate() : base()
        {
        }
    }
}
