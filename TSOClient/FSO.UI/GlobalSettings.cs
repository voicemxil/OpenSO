using FSO.Common;
using System;
using System.Collections.Generic;
using System.IO;

namespace FSO.Client
{
    public class GlobalSettings : IniConfig
    {
        public override string HeadingComment => "OpenSO Settings File. Properties are self explanatory.";
        private static GlobalSettings defaultInstance;

        /// <summary>True when there was no config.ini at startup (first launch of a fresh install).</summary>
        public static bool IsNewInstall { get; private set; }

        public static GlobalSettings Default
        {
            get
            {
                if (defaultInstance == null)
                {
                    var path = Path.Combine(FSOEnvironment.UserDir, "config.ini");
                    // no config yet: a brand-new install (TSOGame picks a graphics preset by hardware)
                    IsNewInstall = !File.Exists(path);
                    defaultInstance = new GlobalSettings(path);
                    if (defaultInstance.DPIScaleFactor > 4 || defaultInstance.DPIScaleFactor == 0)
                        defaultInstance.DPIScaleFactor = 1; //sanity check
                    if (defaultInstance.ChatWindowsOpacity == 0 || defaultInstance.ChatWindowsOpacity > 1)
                        defaultInstance.ChatWindowsOpacity = 1; //sanity check
                    // Rebrand: any old FreeSO API endpoint -> our OpenSO API.
                    if (defaultInstance.GameEntryUrl == "http://api.freeso.org" || defaultInstance.GameEntryUrl == "https://api.freeso.org")
                    {
                        defaultInstance.GameEntryUrl = "https://api.openso.org";
                        defaultInstance.CitySelectorUrl = "https://api.openso.org";
                        defaultInstance.Save();
                    }

                    // This fork only ever talks to a self-hosted custom server; the legacy EA login host
                    // (auth.east.ea.com) has been dead since 2008. If the debug "Use default server (TSO)"
                    // toggle ever flipped this off it would persist in config.ini and keep routing every
                    // launch to that defunct host - heal it so we never get stuck there.
                    if (!defaultInstance.UseCustomServer)
                    {
                        defaultInstance.UseCustomServer = true;
                        defaultInstance.Save();
                    }

                    if (defaultInstance.ArchiveClientGUID == "")
                    {
                        defaultInstance.ArchiveClientGUID = GenerateGUID();
                    }

                    // AutoDPI -1 = unset: a config that already carries a manual UI scale keeps it
                    // (auto off), anything else gets automatic OS scale detection each launch.
                    if (defaultInstance.AutoDPI == -1)
                    {
                        defaultInstance.AutoDPI = (defaultInstance.DPIScaleFactor == 1) ? 1 : 0;
                        defaultInstance.Save();
                    }

                    // macOS one-shot: default the render scale to 0.5 for 3D mode. Native-Retina
                    // rendering made the 3D scene draw at full panel density — a 4x pixel cost that
                    // runs laptop GPUs hot for detail 3D doesn't especially benefit from. 0.5x of
                    // Retina is point resolution for the 3D scene; 2D modes are unaffected (render
                    // scale <1 is 3D-only — World.ChangeAAMode resets it to native for the pixel-exact
                    // sprite scene). Only an untouched slider (== the old default of 1) is moved, and
                    // the flag makes this once-ever, so deliberately choosing 1.0 afterwards sticks.
                    if (!defaultInstance.MacRenderScaleDefaulted && OperatingSystem.IsMacOS())
                    {
                        if (defaultInstance.RenderScale == 1f) defaultInstance.RenderScale = 0.5f;
                        defaultInstance.MacRenderScaleDefaulted = true;
                        defaultInstance.Save();
                    }

                    // Migrate the legacy mutually-exclusive AntiAlias preset (0/1/2) into the decoupled
                    // MSAA + supersampling fields the first time we see a config without them.
                    if (defaultInstance.MSAALevel < 0)
                    {
                        switch (defaultInstance.AntiAlias)
                        {
                            case 1: defaultInstance.MSAALevel = 4; defaultInstance.SuperSampling = 1; break; //was MSAA4x
                            case 2: defaultInstance.MSAALevel = 0; defaultInstance.SuperSampling = 2; break; //was SSAA2x
                            default: defaultInstance.MSAALevel = 0; defaultInstance.SuperSampling = 1; break; //off
                        }
                        defaultInstance.Save();
                    }

                    // One-shot: split the old single render scale into output resolution + temporal ratio.
                    // Upscaler 1 used to mean "temporal upscale to the window", which is now output 100% with
                    // the render scale as the temporal ratio; any other upscale becomes a lower output.
                    if (!defaultInstance.OutputResMigrated)
                    {
                        var d = defaultInstance;
                        float rs = d.RenderScale > 0f ? d.RenderScale : 1f;
                        if (d.TAA && rs < 0.999f && d.Upscaler == 1)
                        {
                            d.OutputScale = 1f; d.TemporalScale = rs;
                        }
                        else
                        {
                            d.OutputScale = rs; d.TemporalScale = 1f;
                        }
                        if (d.Upscaler == 1) d.Upscaler = 0;
                        d.SyncRenderScale();
                        d.OutputResMigrated = true;
                        d.Save();
                    }
                }
                return defaultInstance;
            }
        }

        private static string GenerateGUID()
        {
            return Guid.NewGuid().ToString();
        }


        public GlobalSettings(string path) : base(path) { }

        private Dictionary<string, string> _DefaultValues = new Dictionary<string, string>()
        {
            { "ShowHints", "true"},
            { "CurrentLang", "english" },
            { "ClientVersion", "0"},
            { "DebugEnabled", "false"},
            { "ScaleUI", "false"},
            { "CityShadows", "false"},
            { "ShadowQuality", "2048"},
            { "SmoothZoom", "true"},
            // Default a FRESH install to a sensible medium: AntiAlias=1 + MSAALevel=-1 runs the migration
            // below (case 1 -> MSAA 4x), capped to the GPU's max by TSOGame's load-clamp (so Apple Silicon
            // lands on 4x). Existing players have their own saved AntiAlias/MSAALevel, so they're unaffected.
            { "AntiAlias", "1"}, //legacy AA preset (0/1/2). Kept in sync as a summary for UI/icon render targets.
            // Decoupled AA pipeline. MSAALevel (-1 = "unset", migrated from AntiAlias on first load).
            { "MSAALevel", "-1"},        //hardware MSAA samples: 0/2/4/8
            { "SuperSampling", "1"},     //legacy supersample factor: 1 (off) or 2; superseded by RenderScale, kept in sync
            { "RenderScale", "1"},       //render-scale slider: <1 upscales (FSR/EASU), >1 supersamples (downsample resolve)
            { "MacRenderScaleDefaulted", "false" }, //one-shot macOS 0.5x default applied (see Default getter)
            { "OutputScale", "1"},       //output resolution, fraction of the window: <1 spatial upscale to the window, >1 supersample
            { "TemporalScale", "1"},     //temporal AA input/output ratio (1 = native AA, 0.667 = Quality, ...); TAA only
            { "OutputResMigrated", "false" }, //one-shot RenderScale -> OutputScale/TemporalScale migration applied
            { "World2xScale", "false" }, //opt-in 2x 2D world enlargement; only honoured at UI scale >= 2 (integer, crisp)
            { "PostAA", "0"},            //post-process AA: 0=Off, 1=FXAA, 2=SMAA-Low, 3=SMAA-High (shader pass; built on Windows)
            { "Sharpen", "0"},           //resolve sharpening: 0=Bilinear, 1=FSR (EASU+RCAS) (shader pass; built on Windows)
            { "SharpenAmount", "0.25"},  //RCAS sharpening strength, 0..1
            { "TAA", "false"},           //temporal AA (3D mode only; needs velocity buffer)
            { "MotionBlur", "0"},        //0=Off, 1=Camera (2D zoom/pan), 2=PerPixel (3D, needs velocity)
            { "MotionBlurAmount", "0.15"},//motion blur strength 0..0.5 (shown as 0-10 in steps of 0.05; 0.15 = "3")
            { "Bloom", "false"},         //threshold bright-pass bloom (post-process)
            { "BloomThreshold", "1.0"},  //bloom luminance threshold (0..2)
            { "BloomIntensity", "0.5"},  //bloom composite strength (0..1, shader scales internally)
            { "AO", "false"},            //SSAO ambient occlusion (3D only)
            { "AORadius", "0.5"},        //world-space AO sample radius
            { "AOIntensity", "1.0"},     //AO composite strength (0..2)
            { "VelocityDebug", "false"}, //diagnostic: render the MRT1 velocity buffer to screen (3D only)
            { "VelocityDebugDepth", "false"}, //diagnostic: velocity debug shows packed DEPTH (v.b) instead of hue
            { "Upscaler", "0"},          //spatial upscaler (output < window): 0 = FSR 1 (EASU), 2 = sharp bilinear
            { "EdgeScroll", "true"},
            { "Lighting", "true"},
            { "FXVolume", "10"},
            { "MusicVolume", "10"},
            { "VoxVolume", "10"},
            { "AmbienceVolume", "8"},
            { "StartupPath", ""},
            { "DocumentsPath", ""},
            { "Windowed", "true"},
            { "GraphicsWidth", "1024"},
            { "GraphicsHeight", "768"},
            { "LastUser", ""},
            { "SkipIntro", "true"},
            { "DebugHead", "0"},
            { "DebugBody", "0"},
            { "DebugGender", "true"},
            { "DebugSkin", "0"},
            { "LanguageCode", "1"},
            { "SurroundingLotMode", "2" },

            { "UseCustomServer", "true" },
            { "ModernCAS", "true" },
            { "GameEntryUrl", "https://api.openso.org" },
            { "CitySelectorUrl", "https://api.openso.org" },

            { "TargetRefreshRate", "60" },
            { "VSync", "true" },             //sync presents to the display refresh
            { "FrameRateLimit", "0" },       //render frame cap: 0 = unlimited, -1 = display refresh, else fps
            { "DynamicResolution", "false" },//lower the 3D render scale to hold the frame-rate target

            { "TTSMode", "1" }, //disable/allow/force
            { "CompatState", "-1" },

            { "TS1HybridPath", "D:/Games/The Sims/" },
            { "TS1HybridEnable", "false" },
            { "TS1IsSteamInstall", "false" },
            { "TS1InstallationConfigured", "false" },

            { "Shadows3D", "true" },
            { "CitySkybox", "true" },

            { "LightingMode", "-1" },
            { "Weather", "true" },
            { "DirectionalLight3D", "true" },
            { "DPIScaleFactor", "1" },
            { "AutoDPI", "-1" },         //match the OS display scale at startup: -1=unset (migrated on first load), 0=manual, 1=auto
            { "TexCompression", "0" },

            { "ChatColor", "0" }, //uint packed color. 0 means choose random
            { "ChatTTSPitch", "0" }, //-100 to 100
            { "ChatOnlyEmoji", "false" },
            { "ChatShowTimestamp", "false" },
            { "ChatSizeX", "400" },
            { "ChatSizeY", "255" },
            {"ChatLocationX", "20" },
            {"ChatLocationY", "20" },
            {"ChatDeltaScale", "8" },
            { "ChatWindowsOpacity", "0.8" },

            { "ComplexShaders", "true" },
            { "GlobalGraphicsMode", "0" }, //2d, 2d hybrid, 3d
            { "EnableTransitions", "true" },

            { "ArchiveClientGUID", "" },
            { "TS1FreeWill", "true" },
            { "IgnoreVersion", "" },
        };

        public override Dictionary<string, string> DefaultValues
        {
            get { return _DefaultValues; }
            set { _DefaultValues = value; }
        }

        public string CurrentLang { get; set; }
        public string ClientVersion { get; set; }
        public bool CityShadows { get; set; }
        public int ShadowQuality { get; set; }
        public bool SmoothZoom { get; set; }
        public int AntiAlias { get; set; } //legacy AA preset summary (0/1/2), kept in sync for UI/icon render targets
        public int MSAALevel { get; set; } //hardware MSAA samples: 0/2/4/8
        public int SuperSampling { get; set; } //legacy supersample factor: 1 (off) or 2; kept in sync with RenderScale
        public float RenderScale { get; set; } //render scale: <1 upscale (FSR/EASU), 1 native, >1 supersample
        public bool MacRenderScaleDefaulted { get; set; } //one-shot macOS 0.5x render-scale default applied
        public bool World2xScale { get; set; } //opt-in 2x 2D world enlargement (UI scale >= 2 only)
        public int PostAA { get; set; } //0=Off, 1=FXAA, 2=SMAA-Low, 3=SMAA-High
        public int Sharpen { get; set; } //0=Bilinear, 1=FSR (EASU+RCAS)
        public float SharpenAmount { get; set; } //RCAS strength 0..1
        public bool TAA { get; set; } //temporal anti-aliasing (3D, needs velocity buffer)
        public int MotionBlur { get; set; } //0=Off, 1=Camera (2D), 2=PerPixel (3D)
        public float MotionBlurAmount { get; set; } //motion blur strength 0..1
        public bool Bloom { get; set; } //threshold bright-pass bloom
        public float BloomThreshold { get; set; } //bloom luminance threshold
        public float BloomIntensity { get; set; } //bloom composite strength
        public bool AO { get; set; } //SSAO ambient occlusion (3D only)
        public float AORadius { get; set; } //world-space AO sample radius
        public float AOIntensity { get; set; } //AO composite strength
        public bool VelocityDebug { get; set; } //diagnostic: visualize MRT1 velocity buffer to screen
        public bool VelocityDebugDepth { get; set; } //diagnostic: velocity debug shows packed DEPTH (v.b) instead of hue
        public int Upscaler { get; set; } //spatial upscaler: 0 = FSR 1 (EASU), 2 = sharp bilinear
        public float OutputScale { get; set; } //output resolution as a fraction of the window
        public float TemporalScale { get; set; } //temporal AA input/output ratio (TAA only)
        public bool OutputResMigrated { get; set; } //one-shot RenderScale -> OutputScale/TemporalScale migration applied

        /// <summary>
        /// The 3D scene's render (input) scale. Without temporal AA it is the output resolution. With
        /// temporal AA it is output x temporal ratio; above 100% output the temporal ratio does not apply
        /// (supersampling plus native-resolution temporal AA).
        /// </summary>
        public float GetInputScale()
        {
            float o = OutputScale > 0f ? OutputScale : 1f;
            if (!TAA || o > 1.001f) return o;
            float t = (TemporalScale > 0f && TemporalScale <= 1f) ? TemporalScale : 1f;
            return o * t;
        }

        /// <summary>
        /// Where temporal AA accumulates, as a fraction of the window (1 = window size). Only below 100%
        /// output with temporal AA; the spatial upscaler then takes it to the window.
        /// </summary>
        public float GetTemporalOutputScale()
        {
            float o = OutputScale > 0f ? OutputScale : 1f;
            return (TAA && o < 0.999f) ? o : 1f;
        }

        /// <summary>Keep the legacy RenderScale/SuperSampling fields in step with the output settings.</summary>
        public void SyncRenderScale()
        {
            RenderScale = GetInputScale();
            SuperSampling = RenderScale >= 2f ? 2 : 1;
        }

        /// <summary>
        /// Anti-aliasing and resolution back to native with no AA: MSAA, supersampling, output and
        /// temporal scale, post-AA and sharpening. TAA is left as it is. The caller saves.
        /// </summary>
        public void ResetAA()
        {
            AntiAlias = 0;
            MSAALevel = 0;
            SuperSampling = 1;
            OutputScale = 1f;
            TemporalScale = 1f;
            SyncRenderScale();
            PostAA = 0;
            Sharpen = 0;
        }

        /// <summary>The world renderer's config for these settings (WorldConfig.Current is set from this).</summary>
        public LotView.WorldConfig ToWorldConfig()
        {
            return new LotView.WorldConfig()
            {
                LightingMode = LightingMode,
                SmoothZoom = SmoothZoom,
                SurroundingLots = SurroundingLotMode,
                AA = AntiAlias,
                MSAA = MSAALevel,
                SuperSampling = SuperSampling,
                RenderScale = GetInputScale(),
                OutputScale = GetTemporalOutputScale(),
                PostAA = PostAA,
                TAA = TAA,
                MotionBlur = MotionBlur,
                MotionBlurAmount = MotionBlurAmount,
                Bloom = Bloom,
                BloomThreshold = BloomThreshold,
                BloomIntensity = BloomIntensity,
                AO = AO,
                AORadius = AORadius,
                AOIntensity = AOIntensity,
                VelocityDebug = VelocityDebug,
                VelocityDebugDepth = VelocityDebugDepth,
                Upscaler = Upscaler,
                Sharpen = Sharpen,
                SharpenAmount = SharpenAmount,
                Weather = Weather,
                Directional = DirectionalLight3D,
                Complex = ComplexShaders,
                EnableTransitions = EnableTransitions
            };
        }
        public bool EdgeScroll { get; set; }
        public bool Lighting { get; set; }
        public byte FXVolume { get; set; }
        public byte MusicVolume { get; set; }
        public byte VoxVolume { get; set; }
        public byte AmbienceVolume { get; set; }
        public string StartupPath { get; set; }
        public string DocumentsPath { get; set; }
        public bool Windowed { get; set; }
        public int GraphicsWidth { get; set; }
        public int GraphicsHeight { get; set; }
        public string LastUser { get; set; }
        public bool SkipIntro { get; set; }
        public ulong DebugHead { get; set; }
        public ulong DebugBody { get; set; }
        public bool DebugGender { get; set; }
        public int DebugSkin { get; set; }
        public byte LanguageCode { get; set; }

        public bool UseCustomServer { get; set; }
        public bool ModernCAS { get; set; }
        public string GameEntryUrl { get; set; }
        public string CitySelectorUrl { get; set; }

        public int TargetRefreshRate { get; set; }
        public bool VSync { get; set; }
        public int FrameRateLimit { get; set; } //0 = unlimited, -1 = display refresh, else fps
        public bool DynamicResolution { get; set; }
        public int TTSMode { get; set; } //disable/allow/force
        public int SurroundingLotMode { get; set; }
        public int CompatState { get; set; }

        public string TS1HybridPath { get; set; }
        public bool TS1HybridEnable { get; set; }
        public bool TS1IsSteamInstall { get; set; }
        public bool TS1InstallationConfigured { get; set; }

        public bool Shadows3D { get; set; }
        public bool CitySkybox { get; set; }

        public int LightingMode { get; set; }

        public bool Weather { get; set; }
        public bool DirectionalLight3D { get; set; }
        public float DPIScaleFactor { get; set; }
        public int AutoDPI { get; set; } //-1=unset, 0=manual, 1=match the OS display scale at startup
        public int TexCompression { get; set; } //first bit on/off, second bit is user defined or auto.

        public uint ChatColor { get; set; }
        public int ChatTTSPitch { get; set; }
        public int ChatOnlyEmoji { get; set; }
        public bool ChatShowTimestamp { get; set; }
        public float ChatSizeX { get; set; }
        public float ChatSizeY { get; set; }
        public float ChatLocationX { get; set; }
        public float ChatLocationY { get; set; }
        public int ChatDeltaScale { get; set; }
        public float ChatWindowsOpacity { get; set; }

        public bool ComplexShaders { get; set; }
        public int GlobalGraphicsMode { get; set; }
        public bool EnableTransitions { get; set; }


        public string ArchiveClientGUID { get; set; }
        public string IgnoreVersion { get; set; }

        public bool TS1FreeWill { get; set; }

        public static int TARGET_COMPAT_STATE = 2;
    }
}
