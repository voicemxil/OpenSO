using FSO.Common;
using FSO.Common.Rendering;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using D3D = SharpDX.Direct3D11;
using DXGI = SharpDX.DXGI;
using XnaGraphics = Microsoft.Xna.Framework.Graphics;

namespace FSO.Windows.Rendering.Vista
{
    /// <summary>
    /// Vista V3 on Direct3D 11 compute, sharing MonoGame's WindowsDX device.
    ///
    /// MonoGame has no compute API, so this reaches its native device, context and textures through
    /// internal members (GraphicsDevice._d3dDevice/_d3dContext, Texture.GetTexture/GetShaderResourceView),
    /// compiles the shaders at runtime with d3dcompiler_47, and owns every UAV-capable texture itself
    /// (MonoGame render targets lack the unordered-access bind flag). The result is copied into a
    /// MonoGame render target so the rest of the post chain stays unchanged.
    ///
    /// Per frame: InputCS (adapt engine color/velocity) -> PrepCS -> ResolveCS (vista3.hlsl, verbatim)
    /// -> OutputCS (back to gamma-encoded RGBA8) -> CopyResource into the output target.
    /// </summary>
    public sealed class VistaD3D11 : IVistaBackend
    {
        // depth range used to encode (VistaIO InputCS) and decode (vista3 LinearDepth) the same way;
        // only relative depth reaches Vista's tests, so these needn't match the camera. FAR_Z is where the
        // sky and empty pixels land: far past the 800-unit range geometry can write, so a silhouette
        // against the sky always reads as a large depth step (disocclusion) even at the horizon.
        private const float NEAR_Z = 1f;
        private const float FAR_Z = 100000f;

        private readonly D3D.Device Device;
        private readonly D3D.DeviceContext Context;
        private readonly MethodInfo GetNativeTexture, GetNativeSRV;

        private D3D.ComputeShader InputCS, PrepCS, ResolveCS, OutputCS;
        private readonly D3D.Buffer VistaCB, IOCB;
        private readonly D3D.SamplerState Linear, Point;

        private readonly Tex[] HistColor = { new Tex(), new Tex() };
        private readonly Tex[] HistStat = { new Tex(), new Tex() };
        private readonly Tex[] Obs = { new Tex(), new Tex() };
        private readonly Tex Evidence = new Tex(), InColor = new Tex(), InMotion = new Tex(), InDepth = new Tex();
        private readonly Tex Result = new Tex(), ResultLdr = new Tex();
        private int Current;
        private float PrevJitterX, PrevJitterY;

        // per-pass GPU timing, only with OPENSO_GFXSTATS set (a [vista] line next to the [gfx] ones)
        private readonly GpuTimer Timer;

        private volatile string _Status = "compiling shaders";
        private volatile bool _Ready;
        private bool _Disposed;

        public bool Supported { get; }

        // Defaults plus any OPENSO_VISTA overrides, read once per backend. For tuning without a rebuild:
        //   OPENSO_VISTA="ChangeStrength=1.5;ClipTrustK=1.0"
        // Names are the Vista3Constants setting fields (SigmaMin ... EdgeSeed). Unknown names are ignored.
        private readonly VistaConstants Tuned = LoadTuning();

        private static VistaConstants LoadTuning()
        {
            var k = VistaConstants.Defaults();
            var env = Environment.GetEnvironmentVariable("OPENSO_VISTA");
            if (string.IsNullOrWhiteSpace(env)) return k;
            object boxed = k;
            foreach (var part in env.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=');
                if (kv.Length != 2) continue;
                var field = typeof(VistaConstants).GetField(kv[0].Trim());
                if (field == null || field.FieldType != typeof(float)) continue;
                if (float.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var value))
                {
                    field.SetValue(boxed, value);
                    Console.WriteLine($"Vista V3 tuning: {field.Name} = {value}");
                }
            }
            return (VistaConstants)boxed;
        }
        public bool Ready => _Ready && !_Disposed;
        public string Status => _Status;

        public VistaD3D11(XnaGraphics.GraphicsDevice gd)
        {
            var bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            Device = typeof(XnaGraphics.GraphicsDevice).GetField("_d3dDevice", bf)?.GetValue(gd) as D3D.Device;
            Context = typeof(XnaGraphics.GraphicsDevice).GetField("_d3dContext", bf)?.GetValue(gd) as D3D.DeviceContext;
            GetNativeTexture = typeof(XnaGraphics.Texture).GetMethod("GetTexture", bf, null, Type.EmptyTypes, null);
            GetNativeSRV = typeof(XnaGraphics.Texture).GetMethod("GetShaderResourceView", bf, null, Type.EmptyTypes, null);

            if (Device == null || Context == null || GetNativeTexture == null || GetNativeSRV == null)
            {
                _Status = "not a Direct3D 11 MonoGame device";
                return;
            }
            if (Device.FeatureLevel < SharpDX.Direct3D.FeatureLevel.Level_11_0)
            {
                _Status = $"needs Direct3D feature level 11_0 (device is {Device.FeatureLevel})";
                return;
            }
            Supported = true;
            if (FSO.Common.Utils.GfxStats.Enabled) Timer = new GpuTimer(Device);

            VistaCB = new D3D.Buffer(Device, Marshal.SizeOf<VistaConstants>(), D3D.ResourceUsage.Default,
                D3D.BindFlags.ConstantBuffer, D3D.CpuAccessFlags.None, D3D.ResourceOptionFlags.None, 0);
            IOCB = new D3D.Buffer(Device, Marshal.SizeOf<IOConstants>(), D3D.ResourceUsage.Default,
                D3D.BindFlags.ConstantBuffer, D3D.CpuAccessFlags.None, D3D.ResourceOptionFlags.None, 0);
            Linear = new D3D.SamplerState(Device, new D3D.SamplerStateDescription
            {
                Filter = D3D.Filter.MinMagMipLinear,
                AddressU = D3D.TextureAddressMode.Clamp,
                AddressV = D3D.TextureAddressMode.Clamp,
                AddressW = D3D.TextureAddressMode.Clamp,
                ComparisonFunction = D3D.Comparison.Never,
                MaximumLod = float.MaxValue,
            });
            Point = new D3D.SamplerState(Device, new D3D.SamplerStateDescription
            {
                Filter = D3D.Filter.MinMagMipPoint,
                AddressU = D3D.TextureAddressMode.Clamp,
                AddressV = D3D.TextureAddressMode.Clamp,
                AddressW = D3D.TextureAddressMode.Clamp,
                ComparisonFunction = D3D.Comparison.Never,
                MaximumLod = float.MaxValue,
            });

            // compiling vista3.hlsl takes a few seconds cold; keep it off the game thread. Until it
            // finishes, Ready is false and the post chain shows the un-resolved frame.
            Task.Run(CompileShaders);
        }

        private void CompileShaders()
        {
            try
            {
                string vista = LoadSource("vista3.hlsl");
                string io = LoadSource("VistaIO.hlsl");
                var prep = VistaShaderCompiler.Compile(vista, "vista3.hlsl", "PrepCS", ("VISTA3_PREP", "1"));
                var resolve = VistaShaderCompiler.Compile(vista, "vista3.hlsl", "ResolveCS");
                var input = VistaShaderCompiler.Compile(io, "VistaIO.hlsl", "InputCS", ("VISTA_IO_INPUT", "1"));
                var output = VistaShaderCompiler.Compile(io, "VistaIO.hlsl", "OutputCS", ("VISTA_IO_OUTPUT", "1"));
                if (_Disposed) return;
                PrepCS = new D3D.ComputeShader(Device, prep);
                ResolveCS = new D3D.ComputeShader(Device, resolve);
                InputCS = new D3D.ComputeShader(Device, input);
                OutputCS = new D3D.ComputeShader(Device, output);
                _Status = "ready";
                _Ready = true;
                Console.WriteLine("Vista V3 ready (shaders compiled or loaded from ShaderCache)");
            }
            catch (Exception e)
            {
                _Status = "shader compile failed: " + e.Message;
                Console.WriteLine("Vista V3 " + _Status);
                // reported on the game thread at the next Dispatch
            }
        }

        private static string LoadSource(string name)
        {
            var asm = typeof(VistaD3D11).Assembly;
            using var stream = asm.GetManifestResourceStream("Vista." + name)
                ?? throw new FileNotFoundException("embedded shader missing: " + name);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public bool Dispatch(XnaGraphics.GraphicsDevice gd, in VistaFrame f, XnaGraphics.RenderTarget2D output)
        {
            if (_Disposed || !Supported) return false;
            if (!_Ready)
            {
                if (_Status.StartsWith("shader compile failed")) VistaUpscaler.MarkFailed(_Status);
                return false;
            }
            if (f.Color == null || f.Velocity == null || output == null) return false;

            int rw = f.Color.Width, rh = f.Color.Height;
            int dw = f.DisplayWidth, dh = f.DisplayHeight;
            if (output.Width != dw || output.Height != dh || rw <= 0 || rh <= 0 || dw <= 0 || dh <= 0) return false;

            try
            {
                var colorSRV = (D3D.ShaderResourceView)GetNativeSRV.Invoke(f.Color, null);
                var velocitySRV = (D3D.ShaderResourceView)GetNativeSRV.Invoke(f.Velocity, null);
                var outputTex = (D3D.Resource)GetNativeTexture.Invoke(output, null);
                if (colorSRV == null || velocitySRV == null || outputTex == null) return false;

                // A display-size change invalidates the accumulated image. A render-size change alone
                // (dynamic resolution, render-scale steps) does not: the colour/stat history lives on the
                // display grid and is sampled by UV, so only the render-res observation/evidence textures
                // are rebuilt, cleared to "no previous observation" (valid bit 0), and accumulation carries on.
                bool displayResize = HistColor[0].W != dw || HistColor[0].H != dh;
                bool renderResize = Obs[0].W != rw || Obs[0].H != rh;
                if (displayResize)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        HistColor[i].Ensure(Device, dw, dh, DXGI.Format.R16G16B16A16_Float);
                        HistStat[i].Ensure(Device, dw, dh, DXGI.Format.R16G16B16A16_Float);
                    }
                    Result.Ensure(Device, dw, dh, DXGI.Format.R16G16B16A16_Float);
                    ResultLdr.Ensure(Device, dw, dh, DXGI.Format.R8G8B8A8_UNorm);
                }
                if (renderResize)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        Obs[i].Ensure(Device, rw, rh, DXGI.Format.R32G32_UInt);
                        Context.ClearUnorderedAccessView(Obs[i].UAV, new SharpDX.Mathematics.Interop.RawInt4(0, 0, 0, 0));
                    }
                    Evidence.Ensure(Device, rw, rh, DXGI.Format.R16G16B16A16_Float);
                    Context.ClearUnorderedAccessView(Evidence.UAV, new SharpDX.Mathematics.Interop.RawVector4(0, 0, 0, 0));
                    InColor.Ensure(Device, rw, rh, DXGI.Format.R16G16B16A16_Float);
                    InMotion.Ensure(Device, rw, rh, DXGI.Format.R16G16_Float);
                    InDepth.Ensure(Device, rw, rh, DXGI.Format.R32_Float);
                }
                bool reset = displayResize || f.Reset;

                // A texture bound for output can't also be read: the runtime silently nulls the read.
                // The engine may still have the scene color/velocity bound as render targets, so unbind
                // the output merger for the dispatches and put back exactly what was there (going through
                // MonoGame's SetRenderTarget would clear DiscardContents targets).
                var savedRTVs = Context.OutputMerger.GetRenderTargets(8, out D3D.DepthStencilView savedDSV);
                Context.OutputMerger.ResetTargets();

                var cs = Context.ComputeShader;
                int prev = Current ^ 1;
                long cpuStart = Timer != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                Timer?.Begin(Context);

                // Pass 0: engine inputs -> Vista inputs (render res)
                var io = new IOConstants
                {
                    SizeX = rw, SizeY = rh, InvSizeX = 1f / rw, InvSizeY = 1f / rh,
                    DepthScale = f.VelocityDepthScale, NearZ = NEAR_Z, FarZ = FAR_Z,
                };
                Context.UpdateSubresource(ref io, IOCB);
                cs.Set(InputCS);
                cs.SetConstantBuffer(0, IOCB);
                cs.SetSampler(0, Point);
                cs.SetShaderResources(0, new[] { colorSRV, velocitySRV });
                cs.SetUnorderedAccessViews(0, new[] { InColor.UAV, InMotion.UAV, InDepth.UAV });
                Context.Dispatch((rw + 7) / 8, (rh + 7) / 8, 1);
                cs.SetShaderResources(0, NoSRVs(2));
                cs.SetUnorderedAccessViews(0, NoUAVs(3));
                Timer?.Stamp(Context, 1);

                // Vista constants (Vista3Constants in vista3.hlsl)
                var k = Tuned;
                k.RenderX = rw; k.RenderY = rh; k.DisplayX = dw; k.DisplayY = dh;
                k.InvRenderX = 1f / rw; k.InvRenderY = 1f / rh; k.InvDisplayX = 1f / dw; k.InvDisplayY = 1f / dh;
                k.JitterX = f.Jitter.X; k.JitterY = f.Jitter.Y;
                k.PrevJitterX = PrevJitterX; k.PrevJitterY = PrevJitterY;
                // engine velocity is current - previous in UV; Vista wants previous - current in display px
                k.MotionPixelsX = -dw; k.MotionPixelsY = -dh;
                k.PreExposure = 1f; k.NearZ = NEAR_Z; k.FarZ = FAR_Z;
                k.Reset = reset ? 1u : 0u;
                k.ReactiveAmount = 0f; // no reactive mask
                Context.UpdateSubresource(ref k, VistaCB);
                PrevJitterX = f.Jitter.X; PrevJitterY = f.Jitter.Y;

                // Pass 1: PrepCS (render res)
                cs.Set(PrepCS);
                cs.SetConstantBuffer(0, VistaCB);
                cs.SetSampler(0, Linear);
                cs.SetShaderResources(0, new[] { InColor.SRV, InDepth.SRV, InMotion.SRV, null,
                    HistColor[prev].SRV, HistStat[prev].SRV, Obs[prev].SRV });
                cs.SetUnorderedAccessViews(0, new[] { Evidence.UAV, Obs[Current].UAV });
                Context.Dispatch((rw + 7) / 8, (rh + 7) / 8, 1);
                cs.SetUnorderedAccessViews(0, NoUAVs(2));
                Timer?.Stamp(Context, 2);

                // Pass 2: ResolveCS (display res)
                cs.Set(ResolveCS);
                cs.SetShaderResources(0, new[] { InColor.SRV, InDepth.SRV, InMotion.SRV, null,
                    HistColor[prev].SRV, HistStat[prev].SRV, Obs[prev].SRV, Evidence.SRV });
                cs.SetUnorderedAccessViews(0, new[] { Result.UAV, HistColor[Current].UAV, HistStat[Current].UAV });
                Context.Dispatch((dw + 7) / 8, (dh + 7) / 8, 1);
                cs.SetShaderResources(0, NoSRVs(8));
                cs.SetUnorderedAccessViews(0, NoUAVs(3));
                Timer?.Stamp(Context, 3);

                // Pass 3: linear result -> gamma-encoded RGBA8, then into the engine's target
                io.SizeX = dw; io.SizeY = dh; io.InvSizeX = 1f / dw; io.InvSizeY = 1f / dh;
                Context.UpdateSubresource(ref io, IOCB);
                cs.Set(OutputCS);
                cs.SetConstantBuffer(0, IOCB);
                cs.SetShaderResource(2, Result.SRV);
                cs.SetUnorderedAccessView(0, ResultLdr.UAV);
                Context.Dispatch((dw + 7) / 8, (dh + 7) / 8, 1);
                cs.SetShaderResource(2, null);
                cs.SetUnorderedAccessView(0, null);
                cs.Set(null);
                Timer?.Stamp(Context, 4);
                Context.CopyResource(ResultLdr.Texture, outputTex);
                Timer?.Stamp(Context, 5);

                Context.OutputMerger.SetRenderTargets(savedDSV, savedRTVs);
                savedDSV?.Dispose();
                if (savedRTVs != null) foreach (var v in savedRTVs) v?.Dispose();

                Current = prev;
                if (Timer != null)
                {
                    Timer.End(Context, System.Diagnostics.Stopwatch.GetTimestamp() - cpuStart);
                    Timer.Report(rw, rh, dw, dh);
                }
                return true;
            }
            catch (Exception e)
            {
                VistaUpscaler.MarkFailed(e.Message);
                return false;
            }
        }

        private static readonly D3D.ShaderResourceView[][] _NoSRVs = new D3D.ShaderResourceView[9][];
        private static readonly D3D.UnorderedAccessView[][] _NoUAVs = new D3D.UnorderedAccessView[4][];
        private static D3D.ShaderResourceView[] NoSRVs(int n) => _NoSRVs[n] ??= new D3D.ShaderResourceView[n];
        private static D3D.UnorderedAccessView[] NoUAVs(int n) => _NoUAVs[n] ??= new D3D.UnorderedAccessView[n];

        public void Dispose()
        {
            if (_Disposed) return;
            _Disposed = true;
            _Ready = false;
            foreach (var t in HistColor) t.Dispose();
            foreach (var t in HistStat) t.Dispose();
            foreach (var t in Obs) t.Dispose();
            Evidence.Dispose(); InColor.Dispose(); InMotion.Dispose(); InDepth.Dispose();
            Result.Dispose(); ResultLdr.Dispose();
            InputCS?.Dispose(); PrepCS?.Dispose(); ResolveCS?.Dispose(); OutputCS?.Dispose();
            VistaCB?.Dispose(); IOCB?.Dispose(); Linear?.Dispose(); Point?.Dispose();
            Timer?.Dispose();
        }

        /// <summary>
        /// D3D11 timestamp queries around each pass, read back a few frames later without stalling.
        /// Stamps: 0 start, 1 InputCS, 2 PrepCS, 3 ResolveCS, 4 OutputCS, 5 CopyResource.
        /// </summary>
        private sealed class GpuTimer : IDisposable
        {
            private const int RING = 6, STAMPS = 6, REPORT_EVERY = 120;
            private static readonly string[] PassNames = { "input", "prep", "resolve", "output", "copy" };
            private readonly D3D.Query[] Disjoint = new D3D.Query[RING];
            private readonly D3D.Query[,] Stamps = new D3D.Query[RING, STAMPS];
            private readonly long[] CpuTicks = new long[RING];
            private readonly bool[] Pending = new bool[RING];
            private int Slot;
            private readonly double[] SumMs = new double[STAMPS - 1];
            private double SumTotal, WorstTotal, SumCpu;
            private int Samples;

            public GpuTimer(D3D.Device device)
            {
                for (int i = 0; i < RING; i++)
                {
                    Disjoint[i] = new D3D.Query(device, new D3D.QueryDescription { Type = D3D.QueryType.TimestampDisjoint });
                    for (int j = 0; j < STAMPS; j++)
                        Stamps[i, j] = new D3D.Query(device, new D3D.QueryDescription { Type = D3D.QueryType.Timestamp });
                }
            }

            public void Begin(D3D.DeviceContext ctx)
            {
                Collect(ctx, Slot); // this slot's previous frame, if it is still unread
                ctx.Begin(Disjoint[Slot]);
                ctx.End(Stamps[Slot, 0]);
            }

            public void Stamp(D3D.DeviceContext ctx, int n) => ctx.End(Stamps[Slot, n]);

            public void End(D3D.DeviceContext ctx, long cpuTicks)
            {
                ctx.End(Disjoint[Slot]);
                CpuTicks[Slot] = cpuTicks;
                Pending[Slot] = true;
                Slot = (Slot + 1) % RING;
                // read whatever has finished (oldest first) without waiting on the GPU
                for (int k = 0; k < RING - 1; k++) Collect(ctx, (Slot + k) % RING, wait: false);
            }

            private void Collect(D3D.DeviceContext ctx, int i, bool wait = true)
            {
                if (!Pending[i]) return;
                var flags = D3D.AsynchronousFlags.DoNotFlush;
                if (!ctx.GetData(Disjoint[i], flags, out D3D.QueryDataTimestampDisjoint dj))
                {
                    if (!wait) return;
                    while (!ctx.GetData(Disjoint[i], D3D.AsynchronousFlags.None, out dj)) { }
                }
                Pending[i] = false;
                if (dj.Disjoint || dj.Frequency == 0) return;
                var t = new long[STAMPS];
                for (int j = 0; j < STAMPS; j++)
                    if (!ctx.GetData(Stamps[i, j], D3D.AsynchronousFlags.None, out t[j])) return;
                double toMs = 1000.0 / dj.Frequency;
                for (int j = 0; j < STAMPS - 1; j++) SumMs[j] += (t[j + 1] - t[j]) * toMs;
                double total = (t[STAMPS - 1] - t[0]) * toMs;
                SumTotal += total;
                WorstTotal = Math.Max(WorstTotal, total);
                SumCpu += CpuTicks[i] * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Samples++;
            }

            public void Report(int rw, int rh, int dw, int dh)
            {
                if (Samples < REPORT_EVERY) return;
                var sb = new StringBuilder($"[vista] {rw}x{rh}->{dw}x{dh} gpu {SumTotal / Samples:0.000} ms (worst {WorstTotal:0.000}):");
                for (int j = 0; j < PassNames.Length; j++) sb.Append($" {PassNames[j]} {SumMs[j] / Samples:0.000}");
                sb.Append($" | cpu {SumCpu / Samples:0.000} ms");
                Console.WriteLine(sb.ToString());
                Array.Clear(SumMs);
                SumTotal = WorstTotal = SumCpu = 0;
                Samples = 0;
            }

            public void Dispose()
            {
                for (int i = 0; i < RING; i++)
                {
                    Disjoint[i]?.Dispose();
                    for (int j = 0; j < STAMPS; j++) Stamps[i, j]?.Dispose();
                }
            }
        }

        /// <summary>A texture Vista reads and writes: SRV + UAV, one mip, no MSAA.</summary>
        private sealed class Tex : IDisposable
        {
            public D3D.Texture2D Texture;
            public D3D.ShaderResourceView SRV;
            public D3D.UnorderedAccessView UAV;
            public int W, H;

            public void Ensure(D3D.Device device, int w, int h, DXGI.Format format)
            {
                if (Texture != null && W == w && H == h) return;
                Dispose();
                Texture = new D3D.Texture2D(device, new D3D.Texture2DDescription
                {
                    Width = w,
                    Height = h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = format,
                    SampleDescription = new DXGI.SampleDescription(1, 0),
                    Usage = D3D.ResourceUsage.Default,
                    BindFlags = D3D.BindFlags.ShaderResource | D3D.BindFlags.UnorderedAccess,
                    CpuAccessFlags = D3D.CpuAccessFlags.None,
                    OptionFlags = D3D.ResourceOptionFlags.None,
                });
                SRV = new D3D.ShaderResourceView(device, Texture);
                UAV = new D3D.UnorderedAccessView(device, Texture);
                W = w; H = h;
            }

            public void Dispose()
            {
                UAV?.Dispose(); SRV?.Dispose(); Texture?.Dispose();
                UAV = null; SRV = null; Texture = null;
                W = H = 0;
            }
        }

        // cbuffer Vista3Constants (vista3.hlsl), 9 x 16 bytes
        [StructLayout(LayoutKind.Sequential)]
        private struct VistaConstants
        {
            public int RenderX, RenderY, DisplayX, DisplayY;
            public float InvRenderX, InvRenderY, InvDisplayX, InvDisplayY;
            public float JitterX, JitterY, PrevJitterX, PrevJitterY;
            public float MotionPixelsX, MotionPixelsY, PreExposure, NearZ;
            public float FarZ;
            public uint Reset;
            public float SigmaMin, HistorySharpness;
            public float BlurComp, FramesN0, DepthTol, NoiseFloor;
            public float GammaMin, GammaSteady, GammaStill, ClipTrustK;
            public float ResampleBlur, BlurBudget, ChangeStrength, BiasRate;
            public float LockDecay, EdgeSeed, ReactiveAmount, Pad0;

            // Vista3Settings defaults (vista3.h), except where OpenSO's content wants otherwise
            public static VistaConstants Defaults() => new VistaConstants
            {
                SigmaMin = 0.35f, HistorySharpness = 0.65f, BlurComp = 0.45f, FramesN0 = 16f,
                DepthTol = 0.04f, NoiseFloor = 0.0055f, GammaMin = 1f, GammaSteady = 2.5f,
                GammaStill = 4f, ClipTrustK = 0.6f, ResampleBlur = 0.35f, BlurBudget = 1f,
                // 1.0 upstream. The game's fine surface detail (8-bit sRGB textures, high contrast at
                // small scale) normalises its change score down, so shading changes there were
                // detected too late and left faint ghosts; 1.25 flushes them sooner.
                ChangeStrength = 1.25f, BiasRate = 0.015f, LockDecay = 0.9f, EdgeSeed = 1f,
                ReactiveAmount = 1f, Pad0 = 0f,
            };
        }

        // cbuffer VistaIOConstants (VistaIO.hlsl), 2 x 16 bytes
        [StructLayout(LayoutKind.Sequential)]
        private struct IOConstants
        {
            public int SizeX, SizeY;
            public float InvSizeX, InvSizeY;
            public float DepthScale, NearZ, FarZ, Pad0;
        }
    }

    /// <summary>
    /// Runtime HLSL compile through d3dcompiler_47 (ships with Windows 10+), cached on disk by
    /// source hash so only the first launch after a shader change pays the compile.
    /// </summary>
    internal static class VistaShaderCompiler
    {
        private const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = 1u << 15;

        [StructLayout(LayoutKind.Sequential)]
        private struct ShaderMacro { public IntPtr Name, Definition; }

        [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3DCompile(byte[] srcData, IntPtr srcDataSize,
            [MarshalAs(UnmanagedType.LPStr)] string sourceName, ShaderMacro[] defines, IntPtr include,
            [MarshalAs(UnmanagedType.LPStr)] string entryPoint, [MarshalAs(UnmanagedType.LPStr)] string target,
            uint flags1, uint flags2, out IntPtr code, out IntPtr errors);

        public static byte[] Compile(string source, string name, string entry, params (string name, string value)[] defines)
        {
            const string target = "cs_5_0";
            var key = new StringBuilder(source).Append('|').Append(entry).Append('|').Append(target);
            foreach (var d in defines) key.Append('|').Append(d.name).Append('=').Append(d.value);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())))[..16];
            string cachePath = null;
            try
            {
                var dir = Path.Combine(FSOEnvironment.UserDir, "ShaderCache");
                cachePath = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)}-{entry}-{hash}.cso");
                if (File.Exists(cachePath)) return File.ReadAllBytes(cachePath);
            }
            catch { cachePath = null; }

            var macros = new ShaderMacro[defines.Length + 1];
            try
            {
                for (int i = 0; i < defines.Length; i++)
                {
                    macros[i].Name = Marshal.StringToHGlobalAnsi(defines[i].name);
                    macros[i].Definition = Marshal.StringToHGlobalAnsi(defines[i].value);
                }
                var src = Encoding.UTF8.GetBytes(source);
                int hr = D3DCompile(src, (IntPtr)src.Length, name, macros, IntPtr.Zero, entry, target,
                    D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, out IntPtr code, out IntPtr errors);
                string errorText = ReadBlobString(errors);
                if (hr < 0 || code == IntPtr.Zero)
                {
                    if (code != IntPtr.Zero) Marshal.Release(code);
                    throw new InvalidOperationException($"{name}:{entry} 0x{hr:X8} {errorText}");
                }
                var bytes = ReadBlob(code);
                try
                {
                    if (cachePath != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                        File.WriteAllBytes(cachePath, bytes);
                    }
                }
                catch { /* cache is optional */ }
                return bytes;
            }
            finally
            {
                foreach (var m in macros)
                {
                    if (m.Name != IntPtr.Zero) Marshal.FreeHGlobal(m.Name);
                    if (m.Definition != IntPtr.Zero) Marshal.FreeHGlobal(m.Definition);
                }
            }
        }

        // ID3DBlob vtable: 0-2 IUnknown, 3 GetBufferPointer, 4 GetBufferSize
        private static unsafe byte[] ReadBlob(IntPtr blob)
        {
            if (blob == IntPtr.Zero) return null;
            try
            {
                var vtbl = *(IntPtr**)blob;
                var getPtr = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vtbl[3];
                var getSize = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vtbl[4];
                var ptr = getPtr(blob);
                int size = (int)getSize(blob);
                var bytes = new byte[size];
                Marshal.Copy(ptr, bytes, 0, size);
                return bytes;
            }
            finally { Marshal.Release(blob); }
        }

        private static string ReadBlobString(IntPtr blob)
        {
            var bytes = ReadBlob(blob);
            return bytes == null ? "" : Encoding.ASCII.GetString(bytes).TrimEnd('\0');
        }
    }
}
