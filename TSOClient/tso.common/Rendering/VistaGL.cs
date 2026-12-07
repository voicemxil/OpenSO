using FSO.Common.Utils;
using FSO.Common.Utils.Interop;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace FSO.Common.Rendering
{
    /// <summary>
    /// Vista V3 on OpenGL fragment shaders, sharing MonoGame DesktopGL's context (macOS, Linux, Windows -gl).
    ///
    /// macOS gives MonoGame a legacy OpenGL 2.1 context (GLSL 1.20), so this needs no compute: vista3.glsl
    /// is the compute port turned into three full-screen passes. STAGE writes the values each compute
    /// workgroup staged in groupshared memory, once per render pixel; PREP and RESOLVE then read them at
    /// neighbour offsets. See vista3.glsl for what differs from vista3.hlsl (only the plumbing).
    ///
    /// GL calls go straight to the driver through SDL_GL_GetProcAddress, on MonoGame's own context and
    /// thread. MonoGame caches GL state (framebuffer, program, texture bindings, enables, clear colour), so
    /// every piece of state touched here is read first and put back afterwards, leaving its cache valid.
    /// Texture handles of MonoGame targets come from Texture.glTexture (internal); the result is rendered
    /// straight into the output target's texture.
    /// </summary>
    public sealed unsafe class VistaGL : IVistaBackend
    {
        // depth range used to encode and decode depth the same way (see VistaD3D11)
        private const float NEAR_Z = 1f;
        private const float FAR_Z = 100000f;

        // texture units, the same for every pass (a sampler a pass doesn't use is compiled out)
        private static readonly string[] SamplerNames =
            { "InputColor", "InputVel", "HistColor", "HistStat", "PrevObs", "PrepEvidence", "StageAZ", "StageYP", "StageVel", "StageHD" };
        private const int U_INPUTCOLOR = 0, U_INPUTVEL = 1, U_HISTCOLOR = 2, U_HISTSTAT = 3, U_PREVOBS = 4,
            U_EVIDENCE = 5, U_STAGEAZ = 6, U_STAGEYP = 7, U_STAGEVEL = 8, U_STAGEHD = 9, UNITS = 10;

        private readonly GL Gl;
        private readonly FieldInfo GLTextureField;
        private readonly VistaSettings Tuned = VistaSettings.Load();
        private readonly Pass Stage, Prep, Resolve;
        private uint Fbo;

        private readonly Tex[] HistColor = { new Tex(), new Tex() };
        private readonly Tex[] HistStat = { new Tex(), new Tex() };
        private readonly Tex[] Obs = { new Tex(), new Tex() };
        private readonly Tex Evidence = new Tex(), StageAZ = new Tex(), StageYP = new Tex(), StageVel = new Tex(), StageHD = new Tex();
        private int Current;
        private bool ObsCarry; // first frame after a render-size change: see vista3.glsl Prep
        private int LastRenderW, LastRenderH;
        private float PrevJitterX, PrevJitterY;
        private bool Validate = true;

        private readonly GpuTimer Timer;
        private bool _Disposed;

        public bool Supported { get; }
        public bool Ready => Supported && !_Disposed;
        public string Status { get; private set; } = "not initialised";

        [DynamicDependency("glTexture", typeof(Texture))]
        public VistaGL(GraphicsDevice gd)
        {
            GLTextureField = typeof(Texture).GetField("glTexture", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (GLTextureField == null || GLTextureField.FieldType != typeof(int))
            {
                Status = "not a MonoGame OpenGL device";
                return;
            }
            Gl = GL.Load(out var missing);
            if (Gl == null)
            {
                Status = "OpenGL entry point missing: " + missing;
                return;
            }

            var version = Gl.GetString(GL.VERSION) ?? "";
            var glslVersion = Gl.GetString(GL.SHADING_LANGUAGE_VERSION) ?? "";
            var extensions = Gl.Extensions();
            int glMajor = ParseMajorMinor(version, out int glMinor);
            int glslMajor = ParseMajorMinor(glslVersion, out int glslMinor);
            bool gl3 = glMajor >= 3;
            bool glsl130 = glslMajor > 1 || (glslMajor == 1 && glslMinor >= 30);
            int maxDrawBuffers = Gl.GetInteger(GL.MAX_DRAW_BUFFERS);
            int maxUnits = Gl.GetInteger(GL.MAX_TEXTURE_IMAGE_UNITS);

            string lacking =
                !(glsl130 || extensions.Contains(" GL_EXT_gpu_shader4 ")) ? "GLSL 1.30 or GL_EXT_gpu_shader4" :
                !(gl3 || extensions.Contains(" GL_ARB_texture_float ")) ? "float textures" :
                !(gl3 || extensions.Contains(" GL_ARB_texture_rg ")) ? "RG textures" :
                !(gl3 || extensions.Contains(" GL_ARB_framebuffer_object ")) ? "GL_ARB_framebuffer_object" :
                maxDrawBuffers < 4 ? "4 draw buffers" :
                maxUnits < UNITS ? $"{UNITS} texture units" : null;
            if (lacking != null)
            {
                Status = $"needs {lacking} (OpenGL {version}, GLSL {glslVersion})";
                return;
            }

            string header = glsl130
                ? "#version 130\n#define FETCH(t, p) texelFetch(t, p, 0)\n"
                : "#version 120\n#extension GL_EXT_gpu_shader4 : require\n#define uint unsigned int\n#define FETCH(t, p) texelFetch2D(t, p, 0)\n";
            // OPENSO_VISTA_DEBUG=1: the resolve shows what it does per pixel (see VISTA_DEBUG in vista3.glsl)
            var dbg = Environment.GetEnvironmentVariable("OPENSO_VISTA_DEBUG");
            if (dbg == "1" || dbg == "2") header += "#define VISTA_DEBUG " + dbg + "\n";
            string source;
            try { source = LoadSource("vista3.glsl"); }
            catch (Exception e) { Status = e.Message; return; }

            // compile with the program binding put back afterwards (sampler units are set through it)
            int savedProgram = Gl.GetInteger(GL.CURRENT_PROGRAM);
            try
            {
                var sw = Stopwatch.StartNew();
                Stage = new Pass(Gl, header, source, "VISTA_STAGE");
                Prep = new Pass(Gl, header, source, "VISTA_PREP");
                Resolve = new Pass(Gl, header, source, "VISTA_RESOLVE");
                Console.WriteLine($"Vista V3 (OpenGL {version}, GLSL {glslVersion}): shaders built in {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception e)
            {
                Status = "shader build failed: " + e.Message;
                Stage?.Dispose(); Prep?.Dispose(); Resolve?.Dispose();
                Gl.UseProgram((uint)savedProgram);
                return;
            }
            Gl.UseProgram((uint)savedProgram);
            uint fbo;
            Gl.GenFramebuffers(1, &fbo);
            Fbo = fbo;

            // OPENSO_GFXSTATS=1: timer queries. =2: glFinish around each pass (the GFXSTATS level-2 convention),
            // because macOS's GL-on-Metal answers GL_TIME_ELAPSED with times that include queueing.
            // On macOS the level-1 numbers came out several times the whole frame time, so they're skipped there.
            bool queriesLie = version.Contains("Metal");
            if (GfxStats.Level >= 2) Timer = new GpuTimer(Gl, finish: true);
            else if (GfxStats.Enabled && Gl.HasTimerQuery && !queriesLie) Timer = new GpuTimer(Gl, finish: false);
            else if (GfxStats.Enabled) Console.WriteLine("[vista] per-pass GPU times on this driver: OPENSO_GFXSTATS=2");
            Supported = true;
            Status = "ready";
        }

        private static int ParseMajorMinor(string s, out int minor)
        {
            minor = 0;
            int i = 0;
            while (i < s.Length && !char.IsDigit(s[i])) i++;
            int major = 0;
            while (i < s.Length && char.IsDigit(s[i])) major = major * 10 + (s[i++] - '0');
            if (i < s.Length && s[i] == '.')
            {
                i++;
                while (i < s.Length && char.IsDigit(s[i])) minor = minor * 10 + (s[i++] - '0');
            }
            return major;
        }

        private static string LoadSource(string name)
        {
            var asm = typeof(VistaGL).Assembly;
            using var stream = asm.GetManifestResourceStream("Vista." + name)
                ?? throw new FileNotFoundException("embedded shader missing: " + name);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        private uint Handle(Texture t) => t == null ? 0u : (uint)(int)GLTextureField.GetValue(t);

        public bool Dispatch(GraphicsDevice gd, in VistaFrame f, RenderTarget2D output)
        {
            if (_Disposed || !Supported) return false;
            if (f.Color == null || f.Velocity == null || output == null) return false;
            // rendered size vs the size of the textures it sits in (dynamic resolution draws into part of them)
            int aw = f.Color.Width, ah = f.Color.Height;
            int rw = f.RenderWidth > 0 ? System.Math.Min(f.RenderWidth, aw) : aw;
            int rh = f.RenderHeight > 0 ? System.Math.Min(f.RenderHeight, ah) : ah;
            int dw = f.DisplayWidth, dh = f.DisplayHeight;
            if (output.Width != dw || output.Height != dh || rw <= 0 || rh <= 0 || dw <= 0 || dh <= 0) return false;
            uint colorTex = Handle(f.Color), velTex = Handle(f.Velocity), outTex = Handle(output);
            if (colorTex == 0 || velTex == 0 || outTex == 0) return false;

            long cpuStart = Timer != null ? Stopwatch.GetTimestamp() : 0;
            var saved = SavedState.Capture(Gl);
            string error = null;
            try
            {
                if (Validate) Gl.DrainErrors();
                Gl.BindFramebuffer(GL.FRAMEBUFFER, Fbo);
                Gl.Disable(GL.BLEND); Gl.Disable(GL.DEPTH_TEST); Gl.Disable(GL.STENCIL_TEST);
                Gl.Disable(GL.SCISSOR_TEST); Gl.Disable(GL.CULL_FACE);
                Gl.ColorMask(1, 1, 1, 1);

                // A display-size change invalidates the accumulated image; a render-size change alone
                // (dynamic resolution) only rebuilds the render-res textures, cleared to "no previous
                // observation", and accumulation carries on (as VistaD3D11).
                bool displayResize = HistColor[0].W != dw || HistColor[0].H != dh;
                // Vista's render-res textures follow the input textures' size; the rendered size can change
                // inside them every frame (dynamic resolution) without reallocating anything
                bool texResize = Obs[0].W != aw || Obs[0].H != ah;
                bool renderResize = texResize || LastRenderW != rw || LastRenderH != rh;
                if (displayResize)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        HistColor[i].Ensure(Gl, dw, dh, GL.RGBA16F, linear: true);
                        HistStat[i].Ensure(Gl, dw, dh, GL.RGBA16F, linear: true);
                    }
                    Validate = true;
                }
                // keep the history through a dynamic-resolution step (the rebuilt observations are empty)
                ObsCarry = renderResize && !displayResize && Obs[0].Id != 0;
                LastRenderW = rw; LastRenderH = rh;
                if (renderResize)
                {
                    // previous observations are on the old render grid: cleared, as a reallocation would
                    for (int i = 0; i < 2; i++)
                    {
                        Obs[i].Ensure(Gl, aw, ah, GL.RGBA32F, linear: false);
                        Clear(Obs[i]);
                    }
                    Evidence.Ensure(Gl, aw, ah, GL.RGBA16F, linear: false);
                    Clear(Evidence);
                }
                if (texResize)
                {
                    // Stage values are colours, velocities and a clamped linear depth: half floats hold them
                    // (28 bytes per render pixel instead of 56; Apple GPUs especially are bandwidth bound here)
                    StageAZ.Ensure(Gl, aw, ah, GL.RGBA16F, linear: false);
                    StageYP.Ensure(Gl, aw, ah, GL.RGBA16F, linear: false);
                    StageVel.Ensure(Gl, aw, ah, GL.RG16F, linear: false);
                    StageHD.Ensure(Gl, aw, ah, GL.RGBA16F, linear: false);
                    Validate = true;
                }
                bool reset = displayResize || f.Reset;
                int prev = Current ^ 1;
                Timer?.Begin();

                // Pass 0: STAGE (render res)
                Bind(U_INPUTCOLOR, colorTex); Bind(U_INPUTVEL, velTex);
                Bind(U_HISTCOLOR, HistColor[prev].Id); Bind(U_HISTSTAT, HistStat[prev].Id); Bind(U_PREVOBS, Obs[prev].Id);
                error = Draw(Stage, in f, rw, rh, dw, dh, reset, rw, rh, StageAZ.Id, StageYP.Id, StageVel.Id, StageHD.Id);
                Timer?.Next();

                // Pass 1: PrepCS (render res)
                Bind(U_STAGEAZ, StageAZ.Id); Bind(U_STAGEYP, StageYP.Id); Bind(U_STAGEVEL, StageVel.Id); Bind(U_STAGEHD, StageHD.Id);
                error ??= Draw(Prep, in f, rw, rh, dw, dh, reset, rw, rh, Evidence.Id, Obs[Current].Id);
                Timer?.Next();

                // Pass 2: ResolveCS (display res), straight into the engine's output target
                Bind(U_EVIDENCE, Evidence.Id);
                error ??= Draw(Resolve, in f, rw, rh, dw, dh, reset, dw, dh, outTex, HistColor[Current].Id, HistStat[Current].Id);
                Timer?.End(Stopwatch.GetTimestamp() - cpuStart);

                // leave nothing of the engine's attached to this framebuffer
                for (int i = 0; i < 4; i++) Gl.FramebufferTexture2D(GL.FRAMEBUFFER, GL.COLOR_ATTACHMENT0 + (uint)i, GL.TEXTURE_2D, 0, 0);

                if (error == null && Validate)
                {
                    uint e = Gl.GetError();
                    if (e != 0) error = $"GL error 0x{e:X4}";
                    Validate = false;
                }
                PrevJitterX = f.Jitter.X; PrevJitterY = f.Jitter.Y;
                Current = prev;
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            finally
            {
                saved.Restore(Gl);
            }

            if (error != null)
            {
                VistaUpscaler.MarkFailed(error);
                return false;
            }
            Timer?.Report(rw, rh, dw, dh);
            return true;
        }

        private void Bind(int unit, uint tex)
        {
            Gl.ActiveTexture(GL.TEXTURE0 + (uint)unit);
            Gl.BindTexture(GL.TEXTURE_2D, tex);
        }

        private void Clear(Tex t)
        {
            Gl.FramebufferTexture2D(GL.FRAMEBUFFER, GL.COLOR_ATTACHMENT0, GL.TEXTURE_2D, t.Id, 0);
            for (int i = 1; i < 4; i++) Gl.FramebufferTexture2D(GL.FRAMEBUFFER, GL.COLOR_ATTACHMENT0 + (uint)i, GL.TEXTURE_2D, 0, 0);
            uint buf = GL.COLOR_ATTACHMENT0;
            Gl.DrawBuffers(1, &buf);
            Gl.Viewport(0, 0, t.W, t.H);
            Gl.ClearColor(0, 0, 0, 0);
            Gl.Clear(GL.COLOR_BUFFER_BIT);
        }

        private string Draw(Pass pass, in VistaFrame f, int rw, int rh, int dw, int dh, bool reset, int vw, int vh, params uint[] targets)
        {
            var buffers = stackalloc uint[4];
            for (int i = 0; i < 4; i++)
            {
                uint tex = i < targets.Length ? targets[i] : 0;
                Gl.FramebufferTexture2D(GL.FRAMEBUFFER, GL.COLOR_ATTACHMENT0 + (uint)i, GL.TEXTURE_2D, tex, 0);
                buffers[i] = GL.COLOR_ATTACHMENT0 + (uint)i;
            }
            Gl.DrawBuffers(targets.Length, buffers);
            if (Validate)
            {
                uint status = Gl.CheckFramebufferStatus(GL.FRAMEBUFFER);
                if (status != GL.FRAMEBUFFER_COMPLETE) return $"{pass.Name} framebuffer incomplete (0x{status:X4})";
            }
            Gl.Viewport(0, 0, vw, vh);
            Gl.UseProgram(pass.Program);
            pass.SetConstants(Gl, VistaSettings.Live(Tuned), rw, rh, dw, dh, f.Jitter.X, f.Jitter.Y, PrevJitterX, PrevJitterY, reset,
                (float)f.Velocity.Width / f.Color.Width, ObsCarry); // velocity texels per colour texel
            Gl.Rectf(-1f, -1f, 1f, 1f);
            return null;
        }

        public void Dispose()
        {
            if (_Disposed) return;
            _Disposed = true;
            if (!Supported) return;
            // GL objects can only be deleted on the GL thread; Dispose comes from the game thread
            // (VistaUpscaler.Get/MarkFailed). If the context is already gone this is a no-op.
            try
            {
                foreach (var t in HistColor) t.Dispose(Gl);
                foreach (var t in HistStat) t.Dispose(Gl);
                foreach (var t in Obs) t.Dispose(Gl);
                Evidence.Dispose(Gl); StageAZ.Dispose(Gl); StageYP.Dispose(Gl); StageVel.Dispose(Gl); StageHD.Dispose(Gl);
                Stage?.Dispose(); Prep?.Dispose(); Resolve?.Dispose();
                uint fbo = Fbo;
                if (fbo != 0) Gl.DeleteFramebuffers(1, &fbo);
                Fbo = 0;
                Timer?.Dispose();
            }
            catch { }
        }

        /// <summary>One linked pass and its uniform locations.</summary>
        private sealed class Pass : IDisposable
        {
            private static readonly string[] SettingNames =
            {
                "SigmaMin", "HistorySharpness", "BlurComp", "FramesN0", "DepthTol", "NoiseFloor", "GammaMin", "GammaSteady",
                "GammaStill", "ClipTrustK", "ResampleBlur", "BlurBudget", "ChangeStrength", "BiasRate", "LockDecay", "EdgeSeed", "HullMargin", "BoundSpeed", "StillCap", "SigmaUp", "PopRule",
            };
            private static readonly FieldInfo[] SettingFields = Array.ConvertAll(SettingNames, n => typeof(VistaSettings).GetField(n));

            public readonly string Name;
            public readonly uint Program;
            private readonly GL Gl;
            private readonly uint Vs, Fs;
            private readonly int URender, UDisplay, UInvRender, UInvDisplay, UJitter, UPrevJitter, UMotion,
                UPreExposure, UNearZ, UFarZ, UReset, UReactive, UPad0, UObsCarry;
            private readonly int[] USettings = new int[SettingNames.Length];
            private VistaSettings _SettingsSet;

            public Pass(GL gl, string header, string source, string define)
            {
                Gl = gl;
                Name = define;
                Vs = Compile(GL.VERTEX_SHADER, header + "void main() { gl_Position = vec4(gl_Vertex.xy, 0.0, 1.0); }\n", define + " vs");
                Fs = Compile(GL.FRAGMENT_SHADER, header + "#define " + define + " 1\n#line 1\n" + source, define);
                Program = gl.CreateProgram();
                gl.AttachShader(Program, Vs);
                gl.AttachShader(Program, Fs);
                gl.LinkProgram(Program);
                if (gl.GetProgram(Program, GL.LINK_STATUS) == 0)
                    throw new InvalidOperationException($"{define} link: {gl.ProgramLog(Program)}");

                gl.UseProgram(Program);
                for (int i = 0; i < SamplerNames.Length; i++)
                {
                    int loc = gl.GetUniformLocation(Program, SamplerNames[i]);
                    if (loc >= 0) gl.Uniform1i(loc, i);
                }
                URender = gl.GetUniformLocation(Program, "Render");
                UDisplay = gl.GetUniformLocation(Program, "Display");
                UInvRender = gl.GetUniformLocation(Program, "InvRender");
                UInvDisplay = gl.GetUniformLocation(Program, "InvDisplay");
                UJitter = gl.GetUniformLocation(Program, "Jitter");
                UPrevJitter = gl.GetUniformLocation(Program, "PreviousJitter");
                UMotion = gl.GetUniformLocation(Program, "MotionPixels");
                UPreExposure = gl.GetUniformLocation(Program, "PreExposure");
                UNearZ = gl.GetUniformLocation(Program, "NearZ");
                UFarZ = gl.GetUniformLocation(Program, "FarZ");
                UReset = gl.GetUniformLocation(Program, "Reset");
                UObsCarry = gl.GetUniformLocation(Program, "ObsCarry");
                UReactive = gl.GetUniformLocation(Program, "ReactiveAmount");
                UPad0 = gl.GetUniformLocation(Program, "Pad0");
                for (int i = 0; i < SettingNames.Length; i++) USettings[i] = gl.GetUniformLocation(Program, SettingNames[i]);
            }

            private uint Compile(uint type, string src, string what)
            {
                uint s = Gl.CreateShader(type);
                var bytes = Encoding.ASCII.GetBytes(src + "\0");
                fixed (byte* p = bytes)
                {
                    byte* pp = p;
                    Gl.ShaderSource(s, 1, &pp, null);
                }
                Gl.CompileShader(s);
                if (Gl.GetShader(s, GL.COMPILE_STATUS) == 0)
                {
                    var log = Gl.ShaderLog(s);
                    Gl.DeleteShader(s);
                    throw new InvalidOperationException($"{what} compile: {log}");
                }
                return s;
            }

            // Vista3Constants, as VistaD3D11 fills them (program must be current)
            public void SetConstants(GL gl, VistaSettings k, int rw, int rh, int dw, int dh,
                float jx, float jy, float pjx, float pjy, bool reset, float velRatio, bool obsCarry)
            {
                gl.Uniform2i(URender, rw, rh);
                gl.Uniform2i(UDisplay, dw, dh);
                gl.Uniform2f(UInvRender, 1f / rw, 1f / rh);
                gl.Uniform2f(UInvDisplay, 1f / dw, 1f / dh);
                gl.Uniform2f(UJitter, jx, jy);
                gl.Uniform2f(UPrevJitter, pjx, pjy);
                // engine velocity is current - previous in UV; Vista wants previous - current in display px
                gl.Uniform2f(UMotion, -dw, -dh);
                gl.Uniform1f(UPreExposure, 1f);
                gl.Uniform1f(UNearZ, NEAR_Z);
                gl.Uniform1f(UFarZ, FAR_Z);
                gl.Uniform1i(UReset, reset ? 1 : 0);
                gl.Uniform1f(UObsCarry, obsCarry ? 1f : 0f);
                gl.Uniform1f(UReactive, 0f); // no reactive mask
                // velocity grid / colour grid: 1, except under supersampling (colour downsampled to native)
                gl.Uniform1f(UPad0, velRatio);
                if (_SettingsSet != k)
                {
                    for (int i = 0; i < USettings.Length; i++) gl.Uniform1f(USettings[i], (float)SettingFields[i].GetValue(k));
                    _SettingsSet = k;
                }
            }

            public void Dispose()
            {
                if (Program != 0) Gl.DeleteProgram(Program);
                if (Vs != 0) Gl.DeleteShader(Vs);
                if (Fs != 0) Gl.DeleteShader(Fs);
            }
        }

        /// <summary>A texture Vista owns: one level, clamped, nearest or linear filtering.</summary>
        private sealed class Tex
        {
            public uint Id;
            public int W, H;

            // called with the FBO bound and units saved: binds to the active unit
            public void Ensure(GL gl, int w, int h, uint internalFormat, bool linear)
            {
                if (Id != 0 && W == w && H == h) return;
                Dispose(gl);
                uint id;
                gl.GenTextures(1, &id);
                gl.ActiveTexture(GL.TEXTURE0);
                gl.BindTexture(GL.TEXTURE_2D, id);
                uint format = (internalFormat == GL.RG32F || internalFormat == GL.RG16F) ? GL.RG : GL.RGBA;
                gl.TexImage2D(GL.TEXTURE_2D, 0, (int)internalFormat, w, h, 0, format, GL.FLOAT, null);
                int filter = (int)(linear ? GL.LINEAR : GL.NEAREST);
                gl.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_MIN_FILTER, filter);
                gl.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_MAG_FILTER, filter);
                gl.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_WRAP_S, (int)GL.CLAMP_TO_EDGE);
                gl.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_WRAP_T, (int)GL.CLAMP_TO_EDGE);
                gl.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_MAX_LEVEL, 0);
                Id = id; W = w; H = h;
            }

            public void Dispose(GL gl)
            {
                uint id = Id;
                if (id != 0) gl.DeleteTextures(1, &id);
                Id = 0; W = H = 0;
            }
        }

        /// <summary>
        /// The GL state the passes change, captured before and restored after, so MonoGame's state cache
        /// (framebuffer, program, per-unit texture bindings, enables, viewport, clear colour) stays valid.
        /// </summary>
        private struct SavedState
        {
            private int DrawFbo, ReadFbo, Program, ActiveUnit;
            private fixed int Viewport[4];
            private fixed int Bindings[UNITS];
            private fixed float ClearColor[4];
            private fixed byte ColorMask[4];
            private bool Blend, Depth, Stencil, Scissor, Cull;

            public static SavedState Capture(GL gl)
            {
                var s = new SavedState();
                s.DrawFbo = gl.GetInteger(GL.DRAW_FRAMEBUFFER_BINDING);
                s.ReadFbo = gl.GetInteger(GL.READ_FRAMEBUFFER_BINDING);
                s.Program = gl.GetInteger(GL.CURRENT_PROGRAM);
                s.ActiveUnit = gl.GetInteger(GL.ACTIVE_TEXTURE);
                gl.GetIntegerv(GL.VIEWPORT, s.Viewport);
                gl.GetFloatv(GL.COLOR_CLEAR_VALUE, s.ClearColor);
                gl.GetBooleanv(GL.COLOR_WRITEMASK, s.ColorMask);
                for (int i = 0; i < UNITS; i++)
                {
                    gl.ActiveTexture(GL.TEXTURE0 + (uint)i);
                    s.Bindings[i] = gl.GetInteger(GL.TEXTURE_BINDING_2D);
                }
                s.Blend = gl.IsEnabled(GL.BLEND) != 0;
                s.Depth = gl.IsEnabled(GL.DEPTH_TEST) != 0;
                s.Stencil = gl.IsEnabled(GL.STENCIL_TEST) != 0;
                s.Scissor = gl.IsEnabled(GL.SCISSOR_TEST) != 0;
                s.Cull = gl.IsEnabled(GL.CULL_FACE) != 0;
                return s;
            }

            public void Restore(GL gl)
            {
                gl.BindFramebuffer(GL.DRAW_FRAMEBUFFER, (uint)DrawFbo);
                gl.BindFramebuffer(GL.READ_FRAMEBUFFER, (uint)ReadFbo);
                gl.UseProgram((uint)Program);
                for (int i = 0; i < UNITS; i++)
                {
                    gl.ActiveTexture(GL.TEXTURE0 + (uint)i);
                    gl.BindTexture(GL.TEXTURE_2D, (uint)Bindings[i]);
                }
                gl.ActiveTexture((uint)ActiveUnit);
                gl.Viewport(Viewport[0], Viewport[1], Viewport[2], Viewport[3]);
                gl.ClearColor(ClearColor[0], ClearColor[1], ClearColor[2], ClearColor[3]);
                gl.ColorMask(ColorMask[0], ColorMask[1], ColorMask[2], ColorMask[3]);
                Set(gl, GL.BLEND, Blend);
                Set(gl, GL.DEPTH_TEST, Depth);
                Set(gl, GL.STENCIL_TEST, Stencil);
                Set(gl, GL.SCISSOR_TEST, Scissor);
                Set(gl, GL.CULL_FACE, Cull);
            }

            private static void Set(GL gl, uint cap, bool on)
            {
                if (on) gl.Enable(cap); else gl.Disable(cap);
            }
        }

        /// <summary>
        /// Per-pass GPU time, printed as a [vista] line like VistaD3D11's under OPENSO_GFXSTATS. Either
        /// GL_TIME_ELAPSED queries read back a few frames later without stalling, or (finish mode) glFinish
        /// before and after each pass, which serialises the GPU but measures only the pass itself.
        /// </summary>
        private sealed class GpuTimer : IDisposable
        {
            private const int RING = 6, PASSES = 3, REPORT_EVERY = 120;
            private static readonly string[] PassNames = { "stage", "prep", "resolve" };
            private readonly GL Gl;
            private readonly bool FinishMode;
            private readonly double[] FinishMs = new double[PASSES];
            private long PassStart;
            private readonly uint[] Queries = new uint[RING * PASSES];
            private readonly long[] CpuTicks = new long[RING];
            private readonly bool[] Pending = new bool[RING];
            private int Slot, PassIndex;
            private readonly double[] SumMs = new double[PASSES];
            private double SumTotal, WorstTotal, SumCpu;
            private int Samples;

            public GpuTimer(GL gl, bool finish)
            {
                Gl = gl;
                FinishMode = finish;
                if (!finish) fixed (uint* q = Queries) gl.GenQueries(Queries.Length, q);
            }

            private void FinishPass()
            {
                Gl.Finish();
                long now = Stopwatch.GetTimestamp();
                FinishMs[PassIndex] = (now - PassStart) * 1000.0 / Stopwatch.Frequency;
                PassStart = now;
            }

            public void Begin()
            {
                PassIndex = 0;
                if (FinishMode)
                {
                    Gl.Finish();
                    PassStart = Stopwatch.GetTimestamp();
                    return;
                }
                Collect(Slot, wait: true); // this slot's previous frame, if it is still unread
                Gl.BeginQuery(GL.TIME_ELAPSED, Queries[Slot * PASSES]);
            }

            public void Next()
            {
                if (FinishMode)
                {
                    FinishPass();
                    PassIndex++;
                    return;
                }
                Gl.EndQuery(GL.TIME_ELAPSED);
                PassIndex++;
                Gl.BeginQuery(GL.TIME_ELAPSED, Queries[Slot * PASSES + PassIndex]);
            }

            public void End(long cpuTicks)
            {
                if (FinishMode)
                {
                    FinishPass();
                    double total = 0;
                    for (int j = 0; j < PASSES; j++) { SumMs[j] += FinishMs[j]; total += FinishMs[j]; }
                    SumTotal += total;
                    WorstTotal = Math.Max(WorstTotal, total);
                    SumCpu += cpuTicks * 1000.0 / Stopwatch.Frequency;
                    Samples++;
                    return;
                }
                Gl.EndQuery(GL.TIME_ELAPSED);
                CpuTicks[Slot] = cpuTicks;
                Pending[Slot] = true;
                Slot = (Slot + 1) % RING;
                for (int k = 0; k < RING - 1; k++) Collect((Slot + k) % RING, wait: false);
            }

            private void Collect(int i, bool wait)
            {
                if (!Pending[i]) return;
                for (int j = 0; j < PASSES; j++)
                {
                    uint q = Queries[i * PASSES + j];
                    if (!wait && Gl.GetQueryObjecti(q, GL.QUERY_RESULT_AVAILABLE) == 0) return;
                }
                Pending[i] = false;
                double total = 0;
                for (int j = 0; j < PASSES; j++)
                {
                    double ms = Gl.GetQueryObjectu64(Queries[i * PASSES + j], GL.QUERY_RESULT) / 1e6;
                    SumMs[j] += ms;
                    total += ms;
                }
                SumTotal += total;
                WorstTotal = Math.Max(WorstTotal, total);
                SumCpu += CpuTicks[i] * 1000.0 / Stopwatch.Frequency;
                Samples++;
            }

            public void Report(int rw, int rh, int dw, int dh)
            {
                if (Samples < REPORT_EVERY) return;
                var sb = new StringBuilder($"[vista] {rw}x{rh}->{dw}x{dh} gpu {SumTotal / Samples:0.000} ms (worst {WorstTotal:0.000}):");
                for (int j = 0; j < PASSES; j++) sb.Append($" {PassNames[j]} {SumMs[j] / Samples:0.000}");
                sb.Append($" | cpu {SumCpu / Samples:0.000} ms (GL, {(FinishMode ? "glFinish" : "timer queries")})");
                Console.WriteLine(sb.ToString());
                Array.Clear(SumMs);
                SumTotal = WorstTotal = SumCpu = 0;
                Samples = 0;
            }

            public void Dispose()
            {
                if (!FinishMode) fixed (uint* q = Queries) Gl.DeleteQueries(Queries.Length, q);
            }
        }

        /// <summary>The GL entry points Vista uses, loaded through SDL_GL_GetProcAddress.</summary>
        private sealed class GL
        {
            public const uint VERSION = 0x1F02, SHADING_LANGUAGE_VERSION = 0x8B8C, EXTENSIONS = 0x1F03, NUM_EXTENSIONS = 0x821D;
            public const uint MAX_DRAW_BUFFERS = 0x8824, MAX_TEXTURE_IMAGE_UNITS = 0x8872;
            public const uint FRAMEBUFFER = 0x8D40, READ_FRAMEBUFFER = 0x8CA8, DRAW_FRAMEBUFFER = 0x8CA9;
            public const uint DRAW_FRAMEBUFFER_BINDING = 0x8CA6, READ_FRAMEBUFFER_BINDING = 0x8CAA;
            public const uint COLOR_ATTACHMENT0 = 0x8CE0, FRAMEBUFFER_COMPLETE = 0x8CD5;
            public const uint TEXTURE_2D = 0x0DE1, TEXTURE0 = 0x84C0, ACTIVE_TEXTURE = 0x84E0, TEXTURE_BINDING_2D = 0x8069;
            public const uint TEXTURE_MIN_FILTER = 0x2801, TEXTURE_MAG_FILTER = 0x2800, TEXTURE_WRAP_S = 0x2802, TEXTURE_WRAP_T = 0x2803;
            public const uint TEXTURE_MAX_LEVEL = 0x813D, NEAREST = 0x2600, LINEAR = 0x2601, CLAMP_TO_EDGE = 0x812F;
            public const uint RGBA = 0x1908, RG = 0x8227, FLOAT = 0x1406;
            public const uint RGBA32F = 0x8814, RGBA16F = 0x881A, RG32F = 0x8230, RG16F = 0x822F;
            public const uint CURRENT_PROGRAM = 0x8B8D, VIEWPORT = 0x0BA2, COLOR_CLEAR_VALUE = 0x0C22, COLOR_WRITEMASK = 0x0C23;
            public const uint BLEND = 0x0BE2, DEPTH_TEST = 0x0B71, STENCIL_TEST = 0x0B90, SCISSOR_TEST = 0x0C11, CULL_FACE = 0x0B44;
            public const uint COLOR_BUFFER_BIT = 0x4000;
            public const uint VERTEX_SHADER = 0x8B31, FRAGMENT_SHADER = 0x8B30, COMPILE_STATUS = 0x8B81, LINK_STATUS = 0x8B82, INFO_LOG_LENGTH = 0x8B84;
            public const uint TIME_ELAPSED = 0x88BF, QUERY_RESULT = 0x8866, QUERY_RESULT_AVAILABLE = 0x8867;

            public delegate* unmanaged<uint, IntPtr> glGetString;
            public delegate* unmanaged<uint, uint, IntPtr> glGetStringi;
            public delegate* unmanaged<uint, int*, void> GetIntegerv;
            public delegate* unmanaged<uint, float*, void> GetFloatv;
            public delegate* unmanaged<uint, byte*, void> GetBooleanv;
            public delegate* unmanaged<uint> GetError;
            public delegate* unmanaged<uint, void> Enable, Disable;
            public delegate* unmanaged<uint, byte> IsEnabled;
            public delegate* unmanaged<int, int, int, int, void> Viewport;
            public delegate* unmanaged<byte, byte, byte, byte, void> ColorMask;
            public delegate* unmanaged<float, float, float, float, void> ClearColor;
            public delegate* unmanaged<uint, void> Clear;
            public delegate* unmanaged<float, float, float, float, void> Rectf;
            public delegate* unmanaged<void> Finish;
            public delegate* unmanaged<uint, void> ActiveTexture;
            public delegate* unmanaged<uint, uint, void> BindTexture;
            public delegate* unmanaged<int, uint*, void> GenTextures, DeleteTextures;
            public delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexImage2D;
            public delegate* unmanaged<uint, uint, int, void> TexParameteri;
            public delegate* unmanaged<int, uint*, void> GenFramebuffers, DeleteFramebuffers;
            public delegate* unmanaged<uint, uint, void> BindFramebuffer;
            public delegate* unmanaged<uint, uint, uint, uint, int, void> FramebufferTexture2D;
            public delegate* unmanaged<uint, uint> CheckFramebufferStatus;
            public delegate* unmanaged<int, uint*, void> DrawBuffers;
            public delegate* unmanaged<uint, uint> CreateShader;
            public delegate* unmanaged<uint, int, byte**, int*, void> ShaderSource;
            public delegate* unmanaged<uint, void> CompileShader, DeleteShader, LinkProgram, UseProgram, DeleteProgram;
            public delegate* unmanaged<uint, uint, int*, void> GetShaderiv, GetProgramiv;
            public delegate* unmanaged<uint, int, int*, byte*, void> GetShaderInfoLog, GetProgramInfoLog;
            public delegate* unmanaged<uint> CreateProgram;
            public delegate* unmanaged<uint, uint, void> AttachShader;
            public delegate* unmanaged<uint, byte*, int> glGetUniformLocation;
            public delegate* unmanaged<int, int, void> Uniform1i;
            public delegate* unmanaged<int, float, void> Uniform1f;
            public delegate* unmanaged<int, float, float, void> Uniform2f;
            public delegate* unmanaged<int, int, int, void> Uniform2i;
            public delegate* unmanaged<int, uint*, void> GenQueries, DeleteQueries;
            public delegate* unmanaged<uint, uint, void> BeginQuery;
            public delegate* unmanaged<uint, void> EndQuery;
            public delegate* unmanaged<uint, uint, int*, void> GetQueryObjectiv;
            public delegate* unmanaged<uint, uint, ulong*, void> GetQueryObjectui64v;

            public bool HasTimerQuery => GenQueries != null && BeginQuery != null && EndQuery != null
                && GetQueryObjectiv != null && GetQueryObjectui64v != null;

            private static IntPtr Proc(string name) => SDL2Interop.GLGetProcAddress?.Invoke(name) ?? IntPtr.Zero;

            /// <summary>Null (with the first missing name) when a required entry point is absent.</summary>
            public static GL Load(out string missing)
            {
                missing = null;
                var gl = new GL();
                string miss = null;
                IntPtr P(params string[] names)
                {
                    foreach (var n in names)
                    {
                        var p = Proc(n);
                        if (p != IntPtr.Zero) return p;
                    }
                    miss ??= names[0];
                    return IntPtr.Zero;
                }
                IntPtr Opt(params string[] names)
                {
                    foreach (var n in names)
                    {
                        var p = Proc(n);
                        if (p != IntPtr.Zero) return p;
                    }
                    return IntPtr.Zero;
                }

                gl.glGetString = (delegate* unmanaged<uint, IntPtr>)P("glGetString");
                gl.glGetStringi = (delegate* unmanaged<uint, uint, IntPtr>)Opt("glGetStringi");
                gl.GetIntegerv = (delegate* unmanaged<uint, int*, void>)P("glGetIntegerv");
                gl.GetFloatv = (delegate* unmanaged<uint, float*, void>)P("glGetFloatv");
                gl.GetBooleanv = (delegate* unmanaged<uint, byte*, void>)P("glGetBooleanv");
                gl.GetError = (delegate* unmanaged<uint>)P("glGetError");
                gl.Enable = (delegate* unmanaged<uint, void>)P("glEnable");
                gl.Disable = (delegate* unmanaged<uint, void>)P("glDisable");
                gl.IsEnabled = (delegate* unmanaged<uint, byte>)P("glIsEnabled");
                gl.Viewport = (delegate* unmanaged<int, int, int, int, void>)P("glViewport");
                gl.ColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)P("glColorMask");
                gl.ClearColor = (delegate* unmanaged<float, float, float, float, void>)P("glClearColor");
                gl.Clear = (delegate* unmanaged<uint, void>)P("glClear");
                gl.Rectf = (delegate* unmanaged<float, float, float, float, void>)P("glRectf");
                gl.Finish = (delegate* unmanaged<void>)P("glFinish");
                gl.ActiveTexture = (delegate* unmanaged<uint, void>)P("glActiveTexture", "glActiveTextureARB");
                gl.BindTexture = (delegate* unmanaged<uint, uint, void>)P("glBindTexture");
                gl.GenTextures = (delegate* unmanaged<int, uint*, void>)P("glGenTextures");
                gl.DeleteTextures = (delegate* unmanaged<int, uint*, void>)P("glDeleteTextures");
                gl.TexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)P("glTexImage2D");
                gl.TexParameteri = (delegate* unmanaged<uint, uint, int, void>)P("glTexParameteri");
                // core / ARB_framebuffer_object names: split draw and read bindings, which MonoGame uses
                gl.GenFramebuffers = (delegate* unmanaged<int, uint*, void>)P("glGenFramebuffers");
                gl.DeleteFramebuffers = (delegate* unmanaged<int, uint*, void>)P("glDeleteFramebuffers");
                gl.BindFramebuffer = (delegate* unmanaged<uint, uint, void>)P("glBindFramebuffer");
                gl.FramebufferTexture2D = (delegate* unmanaged<uint, uint, uint, uint, int, void>)P("glFramebufferTexture2D");
                gl.CheckFramebufferStatus = (delegate* unmanaged<uint, uint>)P("glCheckFramebufferStatus");
                gl.DrawBuffers = (delegate* unmanaged<int, uint*, void>)P("glDrawBuffers", "glDrawBuffersARB");
                gl.CreateShader = (delegate* unmanaged<uint, uint>)P("glCreateShader");
                gl.ShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)P("glShaderSource");
                gl.CompileShader = (delegate* unmanaged<uint, void>)P("glCompileShader");
                gl.DeleteShader = (delegate* unmanaged<uint, void>)P("glDeleteShader");
                gl.GetShaderiv = (delegate* unmanaged<uint, uint, int*, void>)P("glGetShaderiv");
                gl.GetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)P("glGetShaderInfoLog");
                gl.CreateProgram = (delegate* unmanaged<uint>)P("glCreateProgram");
                gl.AttachShader = (delegate* unmanaged<uint, uint, void>)P("glAttachShader");
                gl.LinkProgram = (delegate* unmanaged<uint, void>)P("glLinkProgram");
                gl.GetProgramiv = (delegate* unmanaged<uint, uint, int*, void>)P("glGetProgramiv");
                gl.GetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)P("glGetProgramInfoLog");
                gl.UseProgram = (delegate* unmanaged<uint, void>)P("glUseProgram");
                gl.DeleteProgram = (delegate* unmanaged<uint, void>)P("glDeleteProgram");
                gl.glGetUniformLocation = (delegate* unmanaged<uint, byte*, int>)P("glGetUniformLocation");
                gl.Uniform1i = (delegate* unmanaged<int, int, void>)P("glUniform1i");
                gl.Uniform1f = (delegate* unmanaged<int, float, void>)P("glUniform1f");
                gl.Uniform2f = (delegate* unmanaged<int, float, float, void>)P("glUniform2f");
                gl.Uniform2i = (delegate* unmanaged<int, int, int, void>)P("glUniform2i");
                // timing only (OPENSO_GFXSTATS): GL 1.5 queries + EXT/ARB_timer_query
                gl.GenQueries = (delegate* unmanaged<int, uint*, void>)Opt("glGenQueries");
                gl.DeleteQueries = (delegate* unmanaged<int, uint*, void>)Opt("glDeleteQueries");
                gl.BeginQuery = (delegate* unmanaged<uint, uint, void>)Opt("glBeginQuery");
                gl.EndQuery = (delegate* unmanaged<uint, void>)Opt("glEndQuery");
                gl.GetQueryObjectiv = (delegate* unmanaged<uint, uint, int*, void>)Opt("glGetQueryObjectiv");
                gl.GetQueryObjectui64v = (delegate* unmanaged<uint, uint, ulong*, void>)Opt("glGetQueryObjectui64v", "glGetQueryObjectui64vEXT");

                if (miss != null) { missing = miss; return null; }
                return gl;
            }

            public string GetString(uint name) => Marshal.PtrToStringAnsi(glGetString(name));

            /// <summary>Extension names, space-padded for " name " lookups (legacy string or glGetStringi).</summary>
            public string Extensions()
            {
                var legacy = glGetString(EXTENSIONS);
                if (legacy != IntPtr.Zero) return " " + Marshal.PtrToStringAnsi(legacy) + " ";
                DrainErrors();
                var sb = new StringBuilder(" ");
                if (glGetStringi != null)
                {
                    int n = GetInteger(NUM_EXTENSIONS);
                    for (uint i = 0; i < n; i++) sb.Append(Marshal.PtrToStringAnsi(glGetStringi(EXTENSIONS, i))).Append(' ');
                }
                return sb.ToString();
            }

            public int GetInteger(uint name)
            {
                int v = 0;
                GetIntegerv(name, &v);
                return v;
            }

            public void DrainErrors()
            {
                for (int i = 0; i < 16 && GetError() != 0; i++) { }
            }

            public int GetShader(uint s, uint p) { int v; GetShaderiv(s, p, &v); return v; }
            public int GetProgram(uint s, uint p) { int v; GetProgramiv(s, p, &v); return v; }
            public int GetQueryObjecti(uint q, uint p) { int v; GetQueryObjectiv(q, p, &v); return v; }
            public ulong GetQueryObjectu64(uint q, uint p) { ulong v; GetQueryObjectui64v(q, p, &v); return v; }

            public string ShaderLog(uint s)
            {
                var buf = new byte[16384];
                int len;
                fixed (byte* p = buf) GetShaderInfoLog(s, buf.Length, &len, p);
                return Encoding.ASCII.GetString(buf, 0, Math.Max(0, len)).Trim();
            }

            public string ProgramLog(uint s)
            {
                var buf = new byte[16384];
                int len;
                fixed (byte* p = buf) GetProgramInfoLog(s, buf.Length, &len, p);
                return Encoding.ASCII.GetString(buf, 0, Math.Max(0, len)).Trim();
            }

            public int GetUniformLocation(uint program, string name)
            {
                var bytes = Encoding.ASCII.GetBytes(name + "\0");
                fixed (byte* p = bytes) return glGetUniformLocation(program, p);
            }
        }
    }
}
