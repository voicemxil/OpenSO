using FSO.Client.UI.Controls;
using FSO.Client.UI.Framework;
using FSO.Client.UI.Screens;
using FSO.Client.Utils;
using FSO.Common;
using FSO.Common.Rendering.Framework.Model;
using FSO.Common.Utils;
using FSO.LotView;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace FSO.Client.UI.Panels
{
    /// <summary>
    /// Graphics options: a category list on the left and one page of settings on the right. Every page
    /// uses the same row grammar (label column, control column, optional value), sub-settings appear
    /// indented under their parent only while it is on, and a help line at the bottom explains the row
    /// under the mouse. All controls are the game's own (stock checkbox, combobox, slider, button).
    /// </summary>
    public class UIGraphicsOptionsDialog : UIDialog
    {
        // --- layout ---------------------------------------------------------------------------------
        private const int DIALOG_W = 720, DIALOG_H = 500;
        // the preset picker sits above the category list: it sets values on every page
        private const int PRESET_Y = 46, PRESET_CTRL_Y = 66;
        private const int NAV_X = 20, NAV_Y = 108, NAV_W = 130, NAV_H = 30, NAV_STEP = 34;
        private const int PRESET_CUSTOM = -1;
        private const int PANE_X = 175, PANE_Y = 44, PANE_W = 520;
        private const int LABEL_X = 10, INDENT = 16, CONTROL_X = 200, COMBO_W = 220, SLIDER_W = 160;
        private const int ROW_H = 30, HEADER_H = 26, HELP_Y = 400;

        private const ulong CheckboxImage = 0x0000049300000001; // options_checkBoxBtn.bmp (stock)
        private const ulong SliderImage = 0x42500000001;

        // Temporal AA quality modes: input / output ratio, the standard upscaler tiers (output / input =
        // 1.0, 1.3, 1.5, 1.7, 2.0, 3.0). key = ratio in thousandths (combo values are ints).
        private static readonly (string name, int key, float ratio)[] TemporalModes =
        {
            ("Native AA (100%)",        1000, 1f),
            ("Ultra Quality (77%)",     769,  1f / 1.3f),
            ("Quality (67%)",           667,  1f / 1.5f),
            ("Balanced (59%)",          588,  1f / 1.7f),
            ("Performance (50%)",       500,  1f / 2.0f),
            ("Ultra Performance (33%)", 333,  1f / 3.0f),
        };

        // Output resolution slider range, percent of the window (above 100 supersamples).
        private const int OUTPUT_MIN = 25, OUTPUT_MAX = 200;

        private const int FRAME_LIMIT_DISPLAY = -1; // GlobalSettings.FrameRateLimit: match display refresh
        private const int VIEW_VELOCITY = 1, VIEW_DEPTH = 2;  // debug buffer view combo values
        private const int MOTION_BLUR_STEPS = 10;            // strength slider 0..10
        private const float MOTION_BLUR_STEP = 0.05f;        // MotionBlurAmount per step (10 = 0.5)

        // Unified anti-aliasing modes: mutually-exclusive (MSAA, PostAA) combinations — MSAA and SMAA are
        // never enabled together. The dropdown value is the index into this table. MSAA tiers above the GPU's
        // FSOEnvironment.MaxMSAA are filtered out when the dropdown is built (so 8× is hidden on Apple Silicon).
        // PostAA: 0=none, 1=FXAA, 3=SMAA (high). (PostAA 2 "SMAA Low" was dropped — it hit the same shader.)
        // taa: 0=off, 1=Cosmic TAA (our temporal AA; also the temporal upscaler, see Quality), 2=Cosmic TAA
        // Lite (same pipeline — jitter/velocity/history/TAAU all identical — but the lighter TAALite resolve
        // technique: fewer fetches, no lock/evidence machinery; for weaker GPUs).
        // Mutually exclusive with the other modes here (the engine composes spatial+temporal internally, but
        // the menu presents one AA choice; TAA forces MSAA off anyway — multisampled velocity corrupts it).
        // NOTE (user decision 2026-07-05): the Cosmic TAA rows deliberately keep PostAA=0 — no FXAA
        // pre-pass before the temporal resolve, even though the chain would compose them.
        private static readonly (string label, int msaa, int postAA, int taa)[] AAModes =
        {
            ("Off",                 0, 0, 0),
            ("FXAA",                0, 1, 0),
            ("SMAA",                0, 3, 0),
            ("Cosmic TAA",          0, 0, 1),
            ("Cosmic TAA Lite",     0, 0, 2),
            ("MSAA 2×",             2, 0, 0),
            ("MSAA 4×",             4, 0, 0),
            ("MSAA 8×",             8, 0, 0),
        };

        // Vista V3 replaces both Cosmic resolves wherever it runs (D3D11 compute on DirectX, GL fragment shaders elsewhere): the
        // temporal AA entry is labelled Vista V3 there, and Cosmic TAA Lite is
        // hidden (Vista ignores TAALite). Elsewhere the Cosmic entries stay as they are.
        private static bool Vista => FSO.Common.Rendering.VistaUpscaler.Supported(GameFacade.GraphicsDevice);
        private static string TemporalAAName => Vista ? "Vista V3" : "Cosmic TAA";

        // --- pages and rows -------------------------------------------------------------------------
        private class Row
        {
            public string Help;
            public bool Header;
            public bool Indented;
            public Func<bool> VisibleWhen;   // null = always
            public List<UIElement> Elements = new List<UIElement>();
            public List<int> XOffsets = new List<int>();
            public List<int> YOffsets = new List<int>();
            public int Y;                    // laid-out y (pane-local), valid while visible
            public bool Shown;
        }

        private class Page
        {
            public string Name;
            public string Description;
            public UIContainer Container = new UIContainer();
            public List<Row> Rows = new List<Row>();
            public UIButton NavButton;
        }

        private readonly List<Page> Pages = new List<Page>();
        private Page CurrentPage;
        private Page BuildingPage;
        private UILabel HelpLabel;
        private bool InternalChange;
        private readonly bool ShowDebug;

        // controls read back by RefreshSelections
        private UIButton TransitionsCheck, WeatherCheck, CityShadowsCheck, EdgeScrollCheck, CompressionCheck,
            SkyboxCheck, DirectionalCheck, ComplexShadersCheck;
        private UICombobox VSyncCombo, FrameLimitCombo, DynResCombo, UpscalerCombo, AACombo, ShadowCombo,
            LightingCombo, BloomCombo, MotionBlurCombo, AOCombo, SurroundingCombo, TAADebugCombo, BufferViewCombo, PerfOverlayCombo;
        private UICombobox TemporalQualityCombo, PresetCombo;
        private UISlider OutputSlider, SharpenSlider, MotionBlurSlider, BloomThresholdSlider,
            BloomIntensitySlider, AORadiusSlider, AOIntensitySlider;
        private UILabel OutputValue, TemporalQualityValue, SharpenValue, MotionBlurValue, BloomThresholdValue, BloomIntensityValue,
            AORadiusValue, AOIntensityValue, MSAANote;
        private UIButton SwitchModeButton;

        public UIGraphicsOptionsDialog() : base(UIDialogStyle.OK, true)
        {
            // Heal a stale on-disk PostAA==2 ("SMAA Low", removed from the AAModes table) to 3 so the saved
            // config agrees with what the engine has always run for it (World.ChangeAAMode: PostAA >= 2 =>
            // SMAA) — not just what CurrentAAIndex resolves it to in memory.
            if (GlobalSettings.Default.PostAA == 2)
            {
                GlobalSettings.Default.PostAA = 3;
                GlobalSettings.Default.Save();
            }

            // debug views (TAA accumulation, velocity/depth buffers) are for development: open the dialog
            // with Shift held to show their page
            var keys = Keyboard.GetState();
            ShowDebug = keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift);

            Caption = GameFacade.Strings.GetString("f103", "21"); // "Graphics Options"
            SetSize(DIALOG_W, DIALOG_H);

            BuildDisplayPage();
            BuildPerformancePage();
            BuildQualityPage();
            BuildEffectsPage();
            BuildWorldPage();
            if (ShowDebug) BuildDebugPage();

            for (int i = 0; i < Pages.Count; i++)
            {
                var page = Pages[i];
                page.Container.Position = new Vector2(PANE_X, PANE_Y);
                // rows are added last-to-first so each combobox's drop-down draws over the rows below it
                for (int r = page.Rows.Count - 1; r >= 0; r--)
                    foreach (var elem in page.Rows[r].Elements) page.Container.Add(elem);
                DynamicOverlay.Add(page.Container);

                var nav = new UIButton()
                {
                    Caption = page.Name,
                    Size = new Vector2(NAV_W, NAV_H),
                    Position = new Vector2(NAV_X, NAV_Y + i * NAV_STEP)
                };
                var target = page;
                nav.OnButtonClick += (btn) => ShowPage(target);
                page.NavButton = nav;
                DynamicOverlay.Add(nav);
            }

            BuildPresetPicker();

            HelpLabel = new UILabel()
            {
                Position = new Vector2(PANE_X + LABEL_X, HELP_Y),
                Size = new Vector2(PANE_W - 2 * LABEL_X, 50),
                Wrapped = true,
                Alignment = TextAlignment.Left | TextAlignment.Top,
            };
            DynamicOverlay.Add(HelpLabel);

            RefreshSelections();
            ShowPage(Pages[0]);

            OKButton.OnButtonClick += (btn) => UIScreen.RemoveDialog(this);
            GraphicsModeControl.ModeChanged += UpdateModeText;
        }

        // --- presets --------------------------------------------------------------------------------

        private void BuildPresetPicker()
        {
            var style = TextStyle.DefaultTitle.Clone();
            style.Size = 11;
            DynamicOverlay.Add(new UILabel() { CaptionStyle = style, Caption = "Preset", Position = new Vector2(NAV_X, PRESET_Y) });

            var items = new List<UIComboboxItem>();
            for (int i = 0; i < GraphicsPresets.Names.Length; i++)
                items.Add(new UIComboboxItem { Name = GraphicsPresets.Names[i], Value = i });
            // shown whenever the settings match no preset; never picked directly
            items.Add(new UIComboboxItem { Name = "Custom", Value = PRESET_CUSTOM, Disabled = true });
            PresetCombo = new UICombobox() { Width = NAV_W, Position = new Vector2(NAV_X, PRESET_CTRL_Y) };
            PresetCombo.Items = items;
            PresetCombo.OnSelect += (o) =>
            {
                if (InternalChange || o == null || (int)o == PRESET_CUSTOM) return;
                ApplyPreset((GraphicsPresets.Preset)(int)o);
            };
            // added after the nav buttons so its drop-down draws over them
            DynamicOverlay.Add(PresetCombo);
        }

        /// <summary>Write every value of a preset, then save and apply them like hand-made changes.</summary>
        private void ApplyPreset(GraphicsPresets.Preset preset)
        {
            var s = GlobalSettings.Default;
            GraphicsPresets.Write(s, preset);
            if (!FSOEnvironment.MSAASupport) s.MSAALevel = 0;
            SaveAndApplyWorld();   // world config, AA chain, surroundings
            ApplyFrameSettings();  // frame limit, dynamic resolution
        }

        // --- pages ----------------------------------------------------------------------------------

        private void BuildDisplayPage()
        {
            BeginPage("Display", "Screen, interface and camera settings.");

            Header("Graphics Mode");
            SwitchModeButton = new UIButton() { Size = new Vector2(COMBO_W, 30) };
            SwitchModeButton.OnButtonClick += SwitchModeButton_OnButtonClick;
            ControlRow("2D / 3D", GameFacade.Strings.GetString("f103", "40"), SwitchModeButton,
                visibleWhen: () => GraphicsModeControl.Mode != LotView.Model.GlobalGraphicsMode.Full2D);

            Header("Interface");
            var dpi = new UIButton() { Size = new Vector2(COMBO_W, 30), Caption = GameFacade.Strings.GetString("f103", "13") };
            dpi.OnButtonClick += (btn) => UIScreen.GlobalShowDialog(new UIDPIScaleDialog(), true);
            ControlRow("UI Scale", "Sets the size of the interface, and on high-DPI screens whether the 2D world is drawn at 2x.", dpi);
            EdgeScrollCheck = CheckRow("Edge Scrolling", "Scroll the camera when the mouse touches the edge of the window.",
                s => s.EdgeScroll = !s.EdgeScroll);
        }

        private void BuildPerformancePage()
        {
            BeginPage("Performance", "Frame rate and output resolution. Lower settings run cooler and save battery.");

            Header("Frame Rate");
            VSyncCombo = ComboRow("Vertical Sync", "Syncs frames to the display refresh to avoid tearing.",
                new[] { "Off", "On" }, new[] { 0, 1 },
                v => { GlobalSettings.Default.VSync = v == 1; ApplyFrameSettings(); });
            FrameLimitCombo = ComboRow("Frame Rate Limit",
                "Caps the frame rate with even frame pacing; lower caps save heat and battery. The game always drops to 30 fps while its window is in the background.",
                new[] { "Unlimited", "Display refresh", "30 fps", "60 fps", "90 fps", "120 fps", "144 fps" },
                new[] { 0, FRAME_LIMIT_DISPLAY, 30, 60, 90, 120, 144 },
                v => { GlobalSettings.Default.FrameRateLimit = v; ApplyFrameSettings(); });

            Header("Resolution (3D)");
            // Output resolution: what anti-aliasing and the post effects work at. Below 100% the spatial
            // upscaler takes it to the window; above 100% it supersamples. The interface stays native.
            OutputSlider = SliderRow("Output Resolution",
                "Resolution the 3D world is finished at, before it is scaled to the window. Below 100% the spatial upscaler fills the window; above 100% it supersamples. Temporal AA can render below this and reconstruct it (Quality, on the Quality page). The interface always stays sharp.",
                OUTPUT_MIN, OUTPUT_MAX, out OutputValue, v =>
                {
                    var s = GlobalSettings.Default;
                    float o = (float)Math.Round(v) / 100f;
                    if (Math.Abs(o - s.OutputScale) < 0.001f) return;
                    s.OutputScale = o;
                    s.SyncRenderScale();
                    Apply(light: true);
                }, allowDecimals: false);
            DynResCombo = ComboRow("Dynamic Resolution",
                "Lowers the render resolution (down to half of what it would be, and never below 25% of the window) to hold the frame rate limit, and raises it again when there is headroom. The output resolution stays put; temporal AA or the spatial upscaler makes up the difference.",
                new[] { "Off", "On" }, new[] { 0, 1 },
                v => { GlobalSettings.Default.DynamicResolution = v == 1; ApplyFrameSettings(); });
            UpscalerCombo = ComboRow("Spatial Upscaler",
                "How the output image is scaled up to the window when it is smaller. FSR 1 is smooth and sharp; Sharp Bilinear keeps crisp pixel blocks.",
                new[] { "FSR 1", "Sharp Bilinear" }, new[] { 0, 2 },
                v =>
                {
                    GlobalSettings.Default.Upscaler = v;
                    Apply(light: false);
                },
                indented: true,
                visibleWhen: () =>
                {
                    var g = GlobalSettings.Default;
                    return g.OutputScale < 0.999f || (g.DynamicResolution && !g.TAA);
                });
            SharpenSlider = SliderRow("Sharpening", "FSR RCAS sharpening, applied at any render scale.",
                0f, 1f, out SharpenValue, v =>
                {
                    var s = GlobalSettings.Default;
                    s.SharpenAmount = (float)(Math.Round(v * 20.0) / 20.0);
                    s.Sharpen = (s.SharpenAmount > 0f) ? 1 : 0;
                    Apply(light: true);
                });
        }

        private void BuildQualityPage()
        {
            BeginPage("Quality", "Image quality: anti-aliasing, shadows, lighting and shaders.");

            Header("Anti-Aliasing and Super Resolution");
            // Unified AA selector; MSAA tiers capped to the GPU max. Value = index into AAModes.
            var aaNames = new List<string>();
            var aaValues = new List<int>();
            bool vista = Vista;
            for (int i = 0; i < AAModes.Length; i++)
            {
                if (vista && AAModes[i].taa == 2) continue; // no Lite tier under Vista
                if (AAModes[i].msaa == 0 || (FSOEnvironment.MSAASupport && AAModes[i].msaa <= FSOEnvironment.MaxMSAA))
                { aaNames.Add(AAModes[i].taa == 1 ? TemporalAAName : AAModes[i].label); aaValues.Add(i); }
            }
            AACombo = ComboRow("Method",
                $"Smooths jagged edges. FXAA and SMAA are cheap; {TemporalAAName} is temporal and can also render below the output resolution and reconstruct it (Quality); MSAA smooths geometry edges only.",
                aaNames.ToArray(), aaValues.ToArray(), OnAAMode);
            // temporal super resolution: the input / output ratio. Above 100% output it supersamples
            // instead, so the row hides there.
            TemporalQualityCombo = ComboRow("Quality",
                $"{TemporalAAName} renders at this fraction of the output resolution and reconstructs the rest over several frames. Native AA renders at the output resolution.",
                TemporalModes.Select(t => t.name).ToArray(), TemporalModes.Select(t => t.key).ToArray(),
                key =>
                {
                    var s = GlobalSettings.Default;
                    s.TemporalScale = RatioForKey(key);
                    s.SyncRenderScale();
                    Apply(light: true);
                },
                indented: true,
                visibleWhen: () => GlobalSettings.Default.TAA && GlobalSettings.Default.OutputScale <= 1.001f);
            TemporalQualityValue = new UILabel() { Caption = "" };
            Place(BuildingPage.Rows[BuildingPage.Rows.Count - 1], TemporalQualityValue, CONTROL_X + COMBO_W + 12, 2);
            // The engine zeroes 3D MSAA while SSAO is on (World.ChangeAAMode: a multisampled G-buffer
            // resolve averages depth/normals at exactly the silhouettes AO needs clean) — say so, or MSAA
            // appears to silently stop working after enabling AO.
            MSAANote = new UILabel() { Caption = "MSAA is off in 3D mode while ambient occlusion is on." };
            NoteRow(MSAANote, "Ambient occlusion needs clean depth at edges, so it turns hardware MSAA off in 3D.",
                () => { var s = GlobalSettings.Default; return s.MSAALevel > 0 && s.AO && s.AOIntensity > 0 && FSOEnvironment.Enable3D; });

            Header("Shadows and Lighting");
            ShadowCombo = ComboRow(GameFacade.Strings.GetString("f103", "4"), "Shadow map resolution (Low 512 / Medium 1024 / High 2048).",
                new[] { "Low", "Medium", "High" }, new[] { 512, 1024, 2048 },
                v => { GlobalSettings.Default.ShadowQuality = v; SaveAndApplyWorld(); });
            LightingCombo = ComboRow("Advanced Lighting",
                "Off uses the original lighting. FSO adds smooth lighting and shadows, then walls and objects can cast shadows too.",
                new[] { "Off", "FSO", "+ Walls", "+ Objects" }, new[] { 0, 1, 2, 3 },
                v => { GlobalSettings.Default.LightingMode = v; SaveAndApplyWorld(); });
            DirectionalCheck = CheckRow(GameFacade.Strings.GetString("f103", "18"), "Sunlight with a direction in 3D, instead of flat ambient light.",
                s => s.DirectionalLight3D = !s.DirectionalLight3D);

            Header("Shaders and Textures");
            ComplexShadersCheck = CheckRow(GameFacade.Strings.GetString("f103", "26"), GameFacade.Strings.GetString("f103", "27"),
                s => s.ComplexShaders = !s.ComplexShaders);
            CompressionCheck = CheckRow(GameFacade.Strings.GetString("f103", "23"), GameFacade.Strings.GetString("f103", "24") + " " + GameFacade.Strings.GetString("f103", "25"),
                s =>
                {
                    s.TexCompression = ((s.TexCompression & 1) ^ 1) | 2;
                    ShowRestartWarning();
                });
            CompressionCheck.Disabled = !FSOEnvironment.TexCompressSupport;
        }

        private void BuildEffectsPage()
        {
            BeginPage("Effects", "Post-processing and ambient effects. The extras here cost the most on weaker GPUs.");

            Header("Post-Processing (3D)");
            BloomCombo = ComboRow("Bloom", "Bright areas glow softly into their surroundings.",
                new[] { "Off", "On" }, new[] { 0, 1 },
                v => { GlobalSettings.Default.Bloom = v == 1; Apply(light: true); });
            BloomThresholdSlider = SliderRow("Threshold", "How bright a pixel must be before it glows.",
                0f, 2f, out BloomThresholdValue, v =>
                {
                    GlobalSettings.Default.BloomThreshold = (float)(Math.Round(v * 20.0) / 20.0);
                    Apply(light: true);
                }, indented: true, visibleWhen: () => GlobalSettings.Default.Bloom);
            BloomIntensitySlider = SliderRow("Intensity", "Strength of the glow.",
                0f, 1f, out BloomIntensityValue, v =>
                {
                    GlobalSettings.Default.BloomIntensity = (float)(Math.Round(v * 20.0) / 20.0);
                    Apply(light: true);
                }, indented: true, visibleWhen: () => GlobalSettings.Default.Bloom);

            MotionBlurCombo = ComboRow("Motion Blur", "Per-pixel motion blur when the camera or objects move.",
                new[] { "Off", "On" }, new[] { 0, 2 },  // 2 = per-pixel 3D
                v => { GlobalSettings.Default.MotionBlur = v; Apply(light: true); });
            // A 0-10 scale (as in GTA): each step is 0.05 of shutter, so 10 = 0.5, the film-standard 180
            // degree shutter (higher is far too strong), and the default 3 = 0.15.
            MotionBlurSlider = SliderRow("Strength", "How much motion blurs, from 0 to 10. 10 matches a film camera's shutter.",
                0f, MOTION_BLUR_STEPS, out MotionBlurValue, v =>
                {
                    GlobalSettings.Default.MotionBlurAmount = (float)Math.Round(v) * MOTION_BLUR_STEP;
                    Apply(light: true);
                }, indented: true, visibleWhen: () => GlobalSettings.Default.MotionBlur == 2, allowDecimals: false);

            AOCombo = ComboRow("Ambient Occlusion", "Soft contact shadows in corners and under objects.",
                new[] { "Off", "On" }, new[] { 0, 1 },
                v => { GlobalSettings.Default.AO = v == 1; Apply(light: true); });
            AORadiusSlider = SliderRow("Radius", "How far the contact shadows reach.",
                0.1f, 2f, out AORadiusValue, v =>
                {
                    GlobalSettings.Default.AORadius = (float)(Math.Round(v * 20.0) / 20.0);
                    Apply(light: true);
                }, indented: true, visibleWhen: () => GlobalSettings.Default.AO);
            AOIntensitySlider = SliderRow("Intensity", "How dark the contact shadows are.",
                0f, 2f, out AOIntensityValue, v =>
                {
                    GlobalSettings.Default.AOIntensity = (float)(Math.Round(v * 20.0) / 20.0);
                    Apply(light: true);
                }, indented: true, visibleWhen: () => GlobalSettings.Default.AO);

            Header("Ambient");
            WeatherCheck = CheckRow(GameFacade.Strings.GetString("f103", "20"), "Rain and snow on lots and in the city.",
                s => s.Weather = !s.Weather);
            TransitionsCheck = CheckRow(GameFacade.Strings.GetString("f103", "6"), "Animated 3D transitions when rotating or zooming in 2D mode.",
                s => s.EnableTransitions = !s.EnableTransitions);
        }

        private void BuildWorldPage()
        {
            BeginPage("World", "What is drawn around your lot and in the city view.");

            Header("Lot Surroundings");
            // "Surrounding Lots" with the stock None/Empty/Full descriptions
            SurroundingCombo = ComboRow(GameFacade.Strings.GetString("f103", "1"),
                GameFacade.Strings.GetString("f103", "8") + " " + GameFacade.Strings.GetString("f103", "9") + " " + GameFacade.Strings.GetString("f103", "10"),
                new[] { "None", "Empty", "Full" }, new[] { 0, 1, 2 },
                v => { GlobalSettings.Default.SurroundingLotMode = v; SaveAndApplyWorld(); });

            Header("City");
            CityShadowsCheck = CheckRow(GameFacade.Strings.GetString("f103", "2"), "Terrain and building shadows in the city view.",
                s => s.CityShadows = !s.CityShadows);
            SkyboxCheck = CheckRow(GameFacade.Strings.GetString("f103", "12"), "Draw the sky behind the city view.",
                s => s.CitySkybox = !s.CitySkybox);
        }

        private void BuildDebugPage()
        {
            BeginPage("Debug", "Development views. Shown because the dialog was opened with Shift held.");

            Header("Buffers");
            BufferViewCombo = ComboRow("Buffer View", "Replaces the 3D image with the velocity or depth buffer.",
                new[] { "Off", "Velocity", "Depth" }, new[] { 0, VIEW_VELOCITY, VIEW_DEPTH },
                v =>
                {
                    var s = GlobalSettings.Default;
                    s.VelocityDebug = v != 0;
                    s.VelocityDebugDepth = v == VIEW_DEPTH;
                    Apply(light: true);
                });
            TAADebugCombo = ComboRow("Cosmic TAA Debug", "Visualises Cosmic TAA's history accumulation.",
                new[] { "Off", "On" }, new[] { 0, 1 },
                v => { GlobalSettings.Default.TAADebug = v == 1; Apply(light: false); },
                visibleWhen: () => GlobalSettings.Default.TAA);

            Header("Overlay");
            PerfOverlayCombo = ComboRow("Performance Overlay", "Frame rate, frame times, render resolution and dynamic resolution, in the top-left corner.",
                new[] { "Off", "On" }, new[] { 0, 1 },
                v => FSO.Client.UI.PerfOverlay.Enabled = v == 1);
        }

        // --- row builders ---------------------------------------------------------------------------

        private void BeginPage(string name, string description)
        {
            BuildingPage = new Page() { Name = name, Description = description };
            Pages.Add(BuildingPage);
        }

        private Row AddRow(string help, bool indented, Func<bool> visibleWhen)
        {
            var row = new Row() { Help = help, Indented = indented, VisibleWhen = visibleWhen };
            BuildingPage.Rows.Add(row);
            return row;
        }

        private static void Place(Row row, UIElement elem, int x, int y = 0)
        {
            row.Elements.Add(elem);
            row.XOffsets.Add(x);
            row.YOffsets.Add(y);
        }

        private void Header(string caption)
        {
            var style = TextStyle.DefaultTitle.Clone();
            style.Size = 11;
            var row = AddRow(null, false, null);
            row.Header = true;
            Place(row, new UILabel() { CaptionStyle = style, Caption = caption }, LABEL_X, 4);
        }

        private UILabel RowLabel(Row row, string caption)
        {
            var label = new UILabel() { Caption = caption };
            Place(row, label, LABEL_X + (row.Indented ? INDENT : 0), 2);
            return label;
        }

        private void ControlRow(string label, string help, UIElement control, Func<bool> visibleWhen = null)
        {
            var row = AddRow(help, false, visibleWhen);
            RowLabel(row, label);
            Place(row, control, CONTROL_X, -4);
        }

        private void NoteRow(UILabel note, string help, Func<bool> visibleWhen)
        {
            var row = AddRow(help, true, visibleWhen);
            Place(row, note, LABEL_X + INDENT, 2);
        }

        private UIButton CheckRow(string label, string help, Action<GlobalSettings> flip)
        {
            var row = AddRow(help, false, null);
            RowLabel(row, label);
            var check = new UIButton(GetTexture(CheckboxImage));
            check.OnButtonClick += (btn) =>
            {
                if (InternalChange) return;
                flip(GlobalSettings.Default);
                SaveAndApplyWorld();
            };
            Place(row, check, CONTROL_X, 0);
            return check;
        }

        private UICombobox ComboRow(string label, string help, string[] names, int[] values, Action<int> onPick,
            bool indented = false, Func<bool> visibleWhen = null)
        {
            var row = AddRow(help, indented, visibleWhen);
            RowLabel(row, label);
            var items = new List<UIComboboxItem>();
            for (int i = 0; i < values.Length; i++)
                items.Add(new UIComboboxItem() { Name = names[i], Value = values[i] });
            var combo = new UICombobox() { Width = COMBO_W };
            combo.Items = items;
            combo.OnSelect += (o) => { if (!InternalChange && o != null) onPick((int)o); };
            Place(row, combo, CONTROL_X, 0);
            return combo;
        }

        private UISlider SliderRow(string label, string help, float min, float max, out UILabel value, Action<float> onChange,
            bool indented = false, Func<bool> visibleWhen = null, bool allowDecimals = true)
        {
            var row = AddRow(help, indented, visibleWhen);
            RowLabel(row, label);
            var slider = new UISlider()
            {
                Orientation = 0,
                Texture = GetTexture(SliderImage),
                MinValue = min,
                MaxValue = max,
                AllowDecimals = allowDecimals,
            };
            slider.SetSize(SLIDER_W, 0f);
            slider.OnChange += (elem) => { if (!InternalChange) onChange(slider.Value); };
            Place(row, slider, CONTROL_X, 8);
            value = new UILabel() { Caption = "" };
            Place(row, value, CONTROL_X + SLIDER_W + 12, 2);
            return slider;
        }

        // --- page display ---------------------------------------------------------------------------

        private void ShowPage(Page page)
        {
            CurrentPage = page;
            foreach (var p in Pages)
            {
                p.Container.Visible = p == page;
                p.NavButton.Selected = p == page;
            }
            LayoutPage(page);
            HelpLabel.Caption = page.Description;
        }

        /// <summary>Stack the page's visible rows top to bottom; hidden sub-rows leave no gap.</summary>
        private void LayoutPage(Page page)
        {
            int y = 0;
            bool first = true;
            foreach (var row in page.Rows)
            {
                bool shown = row.VisibleWhen?.Invoke() ?? true;
                row.Shown = shown;
                for (int i = 0; i < row.Elements.Count; i++)
                {
                    var elem = row.Elements[i];
                    elem.Visible = shown;
                    if (shown) elem.Position = new Vector2(row.XOffsets[i], y + (row.Header && !first ? 6 : 0) + row.YOffsets[i]);
                }
                if (!shown) continue;
                if (row.Header && !first) y += 6; // a little air above every group but the first
                row.Y = y;
                y += row.Header ? HEADER_H : ROW_H;
                first = false;
            }
        }

        public override void Update(UpdateState state)
        {
            base.Update(state);
            if (CurrentPage == null || HelpLabel == null) return;

            // help line follows the row under the mouse; the page description otherwise
            var mouse = GetMousePosition(state.MouseState);
            string help = CurrentPage.Description;
            if (mouse.X >= PANE_X && mouse.X < PANE_X + PANE_W)
            {
                float py = mouse.Y - PANE_Y;
                foreach (var row in CurrentPage.Rows)
                {
                    if (!row.Shown || row.Help == null) continue;
                    if (py >= row.Y - 2 && py < row.Y + ROW_H - 2) { help = row.Help; break; }
                }
            }
            else if (mouse.X >= NAV_X && mouse.X < NAV_X + NAV_W && mouse.Y >= PRESET_Y && mouse.Y < NAV_Y - 8)
                help = "Sets the options on every page at once. Changing any of them afterwards shows Custom. "
                     + "Vertical sync, interface scale and the graphics mode are left as they are.";
            if (HelpLabel.Caption != help) HelpLabel.Caption = help;
        }

        // --- applying settings ----------------------------------------------------------------------

        private void SwitchModeButton_OnButtonClick(UIElement button)
        {
            if (GraphicsModeControl.Mode == LotView.Model.GlobalGraphicsMode.Hybrid2D)
                GraphicsModeControl.ChangeMode(LotView.Model.GlobalGraphicsMode.Full3D);
            else if (GraphicsModeControl.Mode == LotView.Model.GlobalGraphicsMode.Full3D)
                GraphicsModeControl.ChangeMode(LotView.Model.GlobalGraphicsMode.Hybrid2D);
        }

        private void UpdateModeText(LotView.Model.GlobalGraphicsMode mode)
        {
            if (SwitchModeButton == null) return;
            switch (mode)
            {
                case LotView.Model.GlobalGraphicsMode.Full3D:
                    SwitchModeButton.Caption = GameFacade.Strings.GetString("f103", "42"); // Switch to Hybrid 2D
                    break;
                case LotView.Model.GlobalGraphicsMode.Hybrid2D:
                    SwitchModeButton.Caption = GameFacade.Strings.GetString("f103", "41"); // Switch to 3D Mode
                    break;
            }
            if (CurrentPage != null) LayoutPage(CurrentPage);
            Invalidate();
        }

        private void ShowRestartWarning()
        {
            UIAlert alert = null;
            alert = UIScreen.GlobalShowAlert(new UIAlertOptions()
            {
                Message = GameFacade.Strings.GetString("f103", "25"),
                Buttons = UIAlertButton.Ok(x => {
                    UIScreen.RemoveDialog(alert);
                })
            }, true);
        }

        private void ApplyFrameSettings()
        {
            GlobalSettings.Default.Save();
            (GameFacade.Game as TSOGame)?.ApplyFrameSettings();
            RefreshSelections();
        }

        private static LotView.WorldConfig BuildWorldConfig(GlobalSettings s)
        {
            return new LotView.WorldConfig()
            {
                LightingMode = s.LightingMode,
                SmoothZoom = s.SmoothZoom,
                SurroundingLots = s.SurroundingLotMode,
                AA = s.AntiAlias,
                MSAA = s.MSAALevel,
                SuperSampling = s.SuperSampling,
                RenderScale = s.GetInputScale(),
                OutputScale = s.GetTemporalOutputScale(),
                PostAA = s.PostAA,
                TAA = s.TAA,
                TAALite = s.TAALite,
                MotionBlur = s.MotionBlur,
                MotionBlurAmount = s.MotionBlurAmount,
                Bloom = s.Bloom,
                BloomThreshold = s.BloomThreshold,
                BloomIntensity = s.BloomIntensity,
                AO = s.AO,
                AORadius = s.AORadius,
                AOIntensity = s.AOIntensity,
                VelocityDebug = s.VelocityDebug,
                VelocityDebugDepth = s.VelocityDebugDepth,
                TAADebug = s.TAADebug,
                Upscaler = s.Upscaler,
                Sharpen = s.Sharpen,
                SharpenAmount = s.SharpenAmount,
                Weather = s.Weather,
                Directional = s.DirectionalLight3D,
                Complex = s.ComplexShaders,
                EnableTransitions = s.EnableTransitions
            };
        }

        /// <summary>
        /// Save and push the AA / render-scale / post settings. light = only the AA pipeline changed
        /// (World.ChangeAAMode); otherwise the whole world config is re-applied.
        /// </summary>
        private void Apply(bool light)
        {
            var s = GlobalSettings.Default;
            if (!FSOEnvironment.MSAASupport) s.MSAALevel = 0;
            s.AntiAlias = (s.RenderScale > 1f) ? 2 : ((s.MSAALevel > 0 || s.PostAA > 0) ? 1 : 0);
            s.Save();
            LotView.WorldConfig.Current = BuildWorldConfig(s);

            var vm = (GameFacade.Screens.CurrentUIScreen as IGameScreen)?.vm;
            if (vm != null)
            {
                if (light) vm.Context.World.ChangeAAMode(GameFacade.GraphicsDevice);
                else vm.Context.World.ChangedWorldConfig(GameFacade.GraphicsDevice);
            }
            RefreshSelections();
        }

        /// <summary>Save and push world settings (lighting, shadows, surroundings, toggles).</summary>
        private void SaveAndApplyWorld()
        {
            var s = GlobalSettings.Default;
            s.Save();
            FSOEnvironment.TexCompress = (s.TexCompression & 1) > 0;
            var oldSurrounding = LotView.WorldConfig.Current.SurroundingLots;
            LotView.WorldConfig.Current = BuildWorldConfig(s);

            var vm = (GameFacade.Screens.CurrentUIScreen as IGameScreen)?.vm;
            if (vm != null)
            {
                vm.Context.World.ChangedWorldConfig(GameFacade.GraphicsDevice);
                if (oldSurrounding != s.SurroundingLotMode)
                    SimAntics.Utils.VMLotTerrainRestoreTools.RestoreSurroundings(vm, vm.HollowAdj, true);
            }
            RefreshSelections();
        }

        private void OnAAMode(int index)
        {
            if (index < 0 || index >= AAModes.Length) return;
            var s = GlobalSettings.Default;
            s.MSAALevel = AAModes[index].msaa;
            s.PostAA = AAModes[index].postAA;
            s.TAA = AAModes[index].taa >= 1;
            s.TAALite = AAModes[index].taa == 2; // lighter resolve technique; false for all other AA modes
            if (!s.TAA) s.TAADebug = false; // debug rides on TAA
            // the render resolution depends on TAA (output x temporal ratio with it, output without)
            s.SyncRenderScale();
            Apply(light: false);
        }

        // World.ChangeAAMode picks the SMAA pass with "cfg.PostAA >= 2" — so a legacy stored PostAA==2
        // ("SMAA Low", dropped from the AAModes table above) still runs SMAA at the engine, but has no exact
        // match in the table (which only has 0/1/3). Collapse it to the SMAA entry (3) so the dropdown shows
        // what's actually running instead of falling through to the FXAA fallback below.
        private static int NormalizedPostAA(int postAA) => (postAA >= 2) ? 3 : postAA;

        // Map the current (MSAALevel, PostAA, TAA) settings back to an AAModes index for the dropdown. TAA
        // wins (it's mutually exclusive in the menu); then exact match; otherwise prefer the hardware MSAA
        // tier if one is set, else the post-AA method, else Off.
        private int CurrentAAIndex()
        {
            var s = GlobalSettings.Default;
            if (s.TAA)
                for (int i = 0; i < AAModes.Length; i++)
                    if (AAModes[i].taa == ((s.TAALite && !Vista) ? 2 : 1)) return i;
            int postAA = NormalizedPostAA(s.PostAA);
            for (int i = 0; i < AAModes.Length; i++)
                if (AAModes[i].msaa == s.MSAALevel && AAModes[i].postAA == postAA && AAModes[i].taa == 0) return i;
            if (s.MSAALevel > 0)
                for (int i = 0; i < AAModes.Length; i++)
                    if (AAModes[i].msaa == s.MSAALevel && AAModes[i].postAA == 0 && AAModes[i].taa == 0) return i;
            if (postAA > 0)
                for (int i = 0; i < AAModes.Length; i++)
                    if (AAModes[i].msaa == 0 && AAModes[i].postAA != 0) return i;
            return 0; // Off
        }

        // --- reading settings back into the controls ------------------------------------------------

        private static void Select(UICombobox combo, int value)
        {
            if (combo == null) return;
            foreach (var item in combo.Items)
                if ((int)item.Value == value) { combo.SelectedItem = item.Value; return; }
            if (combo.Items.Count > 0) combo.SelectedItem = combo.Items[0].Value;
        }

        private static float RatioForKey(int key)
        {
            foreach (var t in TemporalModes) if (t.key == key) return t.ratio;
            return key / 1000f; // a "Custom" entry carries its own value
        }

        /// <summary>"W×H" for a fraction of the window, or "" before there is a device.</summary>
        private static string ResolutionText(float scale)
        {
            var gd = GameFacade.GraphicsDevice;
            if (gd == null) return "";
            if (scale <= 0f) scale = 1f;
            int w = Math.Max(1, (int)Math.Round(gd.Viewport.Width * scale));
            int h = Math.Max(1, (int)Math.Round(gd.Viewport.Height * scale));
            return w + "×" + h;
        }

        private static void SetSlider(UISlider slider, UILabel value, float v, string caption)
        {
            if (slider == null) return;
            slider.Value = v;
            if (value != null) value.Caption = caption;
        }

        private void RefreshSelections()
        {
            var s = GlobalSettings.Default;
            InternalChange = true;

            // checkboxes
            TransitionsCheck.Selected = s.EnableTransitions;
            WeatherCheck.Selected = s.Weather;
            CityShadowsCheck.Selected = s.CityShadows;
            EdgeScrollCheck.Selected = s.EdgeScroll;
            SkyboxCheck.Selected = s.CitySkybox;
            DirectionalCheck.Selected = s.DirectionalLight3D;
            ComplexShadersCheck.Selected = s.ComplexShaders;
            FSOEnvironment.TexCompress = (s.TexCompression & 1) > 0;
            CompressionCheck.Selected = FSOEnvironment.TexCompress;

            // preset: derived from the values, never stored
            var match = GraphicsPresets.Match(s);
            Select(PresetCombo, match.HasValue ? (int)match.Value : PRESET_CUSTOM);

            // performance
            Select(VSyncCombo, s.VSync ? 1 : 0);
            Select(FrameLimitCombo, s.FrameRateLimit);
            Select(DynResCombo, s.DynamicResolution ? 1 : 0);
            int outPct = (int)Math.Round((s.OutputScale > 0f ? s.OutputScale : 1f) * 100);
            SetSlider(OutputSlider, OutputValue, Math.Clamp(outPct, OUTPUT_MIN, OUTPUT_MAX),
                outPct + "%  " + ResolutionText(s.OutputScale));
            Select(UpscalerCombo, s.Upscaler == 2 ? 2 : 0);
            // a ratio that is not one of the modes (hand-edited, migrated) shows as its own Custom entry
            var modeItems = TemporalModes.Select(t => new UIComboboxItem { Name = t.name, Value = t.key }).ToList();
            float ratio = (s.TemporalScale > 0f && s.TemporalScale <= 1f) ? s.TemporalScale : 1f;
            int modeKey = -1;
            foreach (var t in TemporalModes) if (Math.Abs(t.ratio - ratio) < 0.005f) modeKey = t.key;
            if (modeKey < 0)
            {
                modeKey = (int)Math.Round(ratio * 1000);
                modeItems.Add(new UIComboboxItem { Name = "Custom (" + Math.Round(ratio * 100) + "%)", Value = modeKey });
            }
            TemporalQualityCombo.Items = modeItems;
            Select(TemporalQualityCombo, modeKey);
            TemporalQualityValue.Caption = ResolutionText(s.GetInputScale());
            SetSlider(SharpenSlider, SharpenValue, s.SharpenAmount, (s.SharpenAmount > 0f) ? s.SharpenAmount.ToString("0.0#") : "Off");

            // quality
            Select(AACombo, CurrentAAIndex());
            Select(ShadowCombo, (s.ShadowQuality <= 512) ? 512 : (s.ShadowQuality <= 1024 ? 1024 : 2048));
            Select(LightingCombo, s.LightingMode);

            // effects
            Select(BloomCombo, s.Bloom ? 1 : 0);
            SetSlider(BloomThresholdSlider, BloomThresholdValue, s.BloomThreshold, s.BloomThreshold.ToString("0.0#"));
            SetSlider(BloomIntensitySlider, BloomIntensityValue, s.BloomIntensity, s.BloomIntensity.ToString("0.0#"));
            Select(MotionBlurCombo, (s.MotionBlur == 2) ? 2 : 0);
            // legacy configs may hold up to 1.0; show the nearest step, capped at 10
            int mbSteps = Math.Min(MOTION_BLUR_STEPS, (int)Math.Round(s.MotionBlurAmount / MOTION_BLUR_STEP));
            SetSlider(MotionBlurSlider, MotionBlurValue, mbSteps, mbSteps.ToString());
            Select(AOCombo, s.AO ? 1 : 0);
            SetSlider(AORadiusSlider, AORadiusValue, s.AORadius, s.AORadius.ToString("0.0#"));
            SetSlider(AOIntensitySlider, AOIntensityValue, s.AOIntensity, s.AOIntensity.ToString("0.0#"));

            // world
            Select(SurroundingCombo, s.SurroundingLotMode);

            // debug
            Select(BufferViewCombo, s.VelocityDebug ? (s.VelocityDebugDepth ? VIEW_DEPTH : VIEW_VELOCITY) : 0);
            Select(PerfOverlayCombo, FSO.Client.UI.PerfOverlay.Enabled ? 1 : 0);
            Select(TAADebugCombo, s.TAADebug ? 1 : 0);

            UpdateModeText(GraphicsModeControl.Mode);
            InternalChange = false;
            if (CurrentPage != null) LayoutPage(CurrentPage); // sub-rows follow their parents
        }

        public override void Removed()
        {
            base.Removed();
            GraphicsModeControl.ModeChanged -= UpdateModeText;
        }
    }

    public class UIDPIScaleDialog : UIDialog
    {
        public UILabel DPILabel;
        public UISlider DPISlider;
        public UIButton AutoButton;
        public UIButton World2xButton;
        public UILabel World2xLabel;
        private bool InternalChange;

        /// <summary>UI scale at/above which the 2x world enlargement is offered. Below this the
        /// multiplier would be fractional and the further zooms blur (see the ctor).</summary>
        private const float WORLD2X_MIN_DPI = 2f;

        public UIDPIScaleDialog() : base(UIDialogStyle.OK, true) {

            DPILabel = new UILabel();
            DPILabel.Position = new Vector2(25, 50);
            DPILabel.Size = new Vector2(350f, 0f);
            DPILabel.Alignment = TextAlignment.Center;
            DynamicOverlay.Add(DPILabel);

            DPISlider = new UISlider();
            DPISlider.Orientation = 0;
            DPISlider.Texture = GetTexture(0x42500000001);
            DPISlider.MinValue = 4f;
            DPISlider.MaxValue = 12f;
            DPISlider.AllowDecimals = false;
            DPISlider.Position = new Vector2(25, 80);
            DPISlider.SetSize(350f, 0f);

            DPISlider.Value = FSOEnvironment.DPIScaleFactor * 4;
            DynamicOverlay.Add(DPISlider);

            DPISlider.OnChange += DPISlider_OnChange;

            AutoButton = new UIButton();
            AutoButton.Size = new Vector2(100, 35);
            AutoButton.Caption = "Auto";
            AutoButton.Tooltip = "Match your operating system's display scale";
            AutoButton.Position = new Vector2(25, 105);
            AutoButton.OnButtonClick += AutoButton_OnButtonClick;
            DynamicOverlay.Add(AutoButton);

            // Opt-in 2x world enlargement. The 2D sprite tiers can shift up one level so the world is
            // drawn twice as large, matching a 2x-scaled UI instead of sitting small beside it. It lives
            // here rather than in the graphics dialog because it only makes sense against this slider.
            //
            // Gated at >= 200% ON PURPOSE: the enlargement multiplies the sprite scale, and only an
            // INTEGER multiplier survives the composite blit's point sampling. At 125/150/175% it
            // produced a fractional scale and the further zooms went visibly blurry - which is exactly
            // how this shipped by accident when the tier selection keyed off DPI scale directly.
            World2xButton = new UIButton();
            World2xButton.Size = new Vector2(100, 35);
            World2xButton.Caption = "2x World";
            World2xButton.Position = new Vector2(140, 105);
            World2xButton.OnButtonClick += World2xButton_OnButtonClick;
            DynamicOverlay.Add(World2xButton);

            World2xLabel = new UILabel();
            World2xLabel.Position = new Vector2(245, 112);
            World2xLabel.Size = new Vector2(140f, 0f);
            World2xLabel.Alignment = TextAlignment.Left;
            DynamicOverlay.Add(World2xLabel);

            RefreshWorld2x();

            SetSize(400, 150);

            OKButton.OnButtonClick += (btn) =>
            {
                UIScreen.RemoveDialog(this);
            };
        }

        private void AutoButton_OnButtonClick(UIElement button)
        {
            GlobalSettings.Default.AutoDPI = 1;
            InternalChange = true;
            DPISlider.Value = Utils.DPIScaleDetect.GetSnappedScale() * 4;
            InternalChange = false;
            GlobalSettings.Default.Save(); //persist the auto flag even when the scale didn't change
        }

        private void World2xButton_OnButtonClick(UIElement button)
        {
            if (FSOEnvironment.DPIScaleFactor < WORLD2X_MIN_DPI) return; // disabled; ignore stray clicks
            GlobalSettings.Default.World2xScale = !GlobalSettings.Default.World2xScale;
            GlobalSettings.Default.Save();
            RefreshWorld2x();
        }

        /// <summary>Button state + caption for the current UI scale. Re-run whenever the slider moves,
        /// so raising the scale to 200% un-grays it immediately.</summary>
        private void RefreshWorld2x()
        {
            // Native-Retina macOS already draws the world at 2x via WindowPixelRatio, so this setting
            // can neither add nor remove anything there — UILotControl takes the max of the two. Show it
            // locked ON rather than off-and-toggleable, because that is the true state of the renderer.
            if (FSOEnvironment.WindowPixelRatio >= WORLD2X_MIN_DPI)
            {
                World2xButton.Disabled = true;
                World2xButton.Selected = true;
                World2xButton.Tooltip = "This display already renders the world at 2x, so it is always on here.";
                World2xLabel.Caption = "World: 2x";
                World2xLabel.Tooltip = World2xButton.Tooltip;
                return;
            }

            var eligible = FSOEnvironment.DPIScaleFactor >= WORLD2X_MIN_DPI;
            World2xButton.Disabled = !eligible;
            World2xButton.Selected = eligible && GlobalSettings.Default.World2xScale;
            World2xButton.Tooltip = eligible
                ? "Draw the 2D world twice as large, to match the scaled interface."
                : "Needs a UI scale of 200% or more — at smaller scales the world would blur.";
            World2xLabel.Caption = eligible
                ? (GlobalSettings.Default.World2xScale ? "World: 2x" : "World: 1x")
                : "200%+ only";
            World2xLabel.Tooltip = World2xButton.Tooltip;
        }

        private void DPISlider_OnChange(UIElement element)
        {
            var manual = !InternalChange;
            GameThread.NextUpdate((cb) =>
            {
                if (manual) GlobalSettings.Default.AutoDPI = 0;
                FSOEnvironment.DPIScaleFactor = DPISlider.Value / 4f;
                GlobalSettings.Default.DPIScaleFactor = FSOEnvironment.DPIScaleFactor;

                // ClientBounds is in WINDOW UNITS — points on macOS Retina, where the backbuffer is
                // WindowPixelRatio times larger. Using it raw laid the UI out for a half-size screen, so
                // anchored elements (the bottom-left toolbar) snapped to the pre-Retina dimensions and
                // only corrected on the next real resize event. Convert to render pixels first, exactly
                // as the Alt+Enter path in UILayer.ToggleFullscreenMode does.
                var width = (int)(Math.Max(1, GameFacade.Game.Window.ClientBounds.Width) * FSOEnvironment.WindowPixelRatio);
                var height = (int)(Math.Max(1, GameFacade.Game.Window.ClientBounds.Height) * FSOEnvironment.WindowPixelRatio);

                UIScreen.Current.ScaleX = UIScreen.Current.ScaleY = FSOEnvironment.DPIScaleFactor;

                GlobalSettings.Default.GraphicsWidth = (int)(width / FSOEnvironment.DPIScaleFactor);
                GlobalSettings.Default.GraphicsHeight = (int)(height / FSOEnvironment.DPIScaleFactor);

                UIScreen.Current.GameResized();
                GlobalSettings.Default.Save();
                RefreshWorld2x(); // eligibility follows the scale that was just applied
            });
        }

        public override void Update(UpdateState state)
        {
            ScaleX = 1f / FSOEnvironment.DPIScaleFactor;
            ScaleY = 1f / FSOEnvironment.DPIScaleFactor;
            DPILabel.Caption = (FSOEnvironment.DPIScaleFactor * 100).ToString() + "%"
                + ((GlobalSettings.Default.AutoDPI == 1) ? " (Auto)" : "");
            base.Update(state);
            Position = Vector2.Zero;
        }
    }

}
