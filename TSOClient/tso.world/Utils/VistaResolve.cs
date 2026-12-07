using FSO.Common.Rendering;
using FSO.Common.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FSO.LotView.Utils
{
    /// <summary>
    /// Vista V3 temporal resolve: runs as PPXDepthEngine.TAAFunc in place of TAAResolve when the
    /// platform has a Vista backend (D3D11 compute on DirectX, VistaGL on OpenGL). Same slots and output plumbing
    /// as TAAResolve: in the upscale slot (TAAUpscaleMode) it reconstructs native resolution from the
    /// render-res frame; in the native slot it anti-aliases 1:1.
    ///
    /// History lives in the backend. TemporalHistoryState runs in External mode purely for its
    /// bookkeeping, so the existing invalidation points (camera cuts, lot/city switches, render-scale
    /// changes, frames presented without a resolve) reset Vista exactly as they reset Cosmic TAA.
    /// </summary>
    public static class VistaResolve
    {
        // part of the history signature: bump when the backend's inputs or encoding change
        private const int RESOLVE_VERSION = 1;

        // far plane the velocity pass normalizes depth by (VelocityCommon.fxh PackDepth)
        private const float VELOCITY_DEPTH_SCALE = 800f;

        private static RenderTarget2D Output;
        private static SpriteBatch _BlitSB;

        public static void Draw(GraphicsDevice gd, RenderTarget2D src)
        {
            var backend = VistaUpscaler.Get(gd);
            bool upscale = PPXDepthEngine.TAAUpscaleMode;
            float ss = PPXDepthEngine.SSAA;
            // upscale slot: the chain bound the native-size destination; native slot: 1:1 with the input
            int dw = upscale ? gd.Viewport.Width : src.Width;
            int dh = upscale ? gd.Viewport.Height : src.Height;
            var velocity = PPXDepthEngine.GetVelocityTarget();
            var history = PPXDepthEngine.TAAHistory;

            // velocity shares the color grid except under supersampling (the backend samples it by UV)
            bool inputsOk = velocity != null
                && (ss > 1.001f || (velocity.Width == src.Width && velocity.Height == src.Height));
            if (backend == null || !backend.Ready || !inputsOk)
            {
                // shaders still compiling, or inputs not there yet: pass through un-resolved. No Commit,
                // so the frame-gap check resets Vista when it next runs.
                PassThrough(gd, src);
                return;
            }

            var c = new TemporalFrameContract
            {
                Color = src,
                Velocity = velocity,
                History = history,
                Tier = TemporalHistoryState.ResolveTier.External,
                Upscale = upscale,
                OutputWidth = dw,
                OutputHeight = dh,
                FrameId = PPXDepthEngine.FrameId,
                ResolveVersion = RESOLVE_VERSION,
                RenderScale = ss,
                JitterPhases = R2Jitter.HaltonCycle(ss),
            };
            bool reset = history.BeginResolve(gd, in c);

            EnsureOutput(gd, dw, dh);
            var j = PPXDepthEngine.TAAJitterNDC;
            // the rendered part of src (all of it unless dynamic resolution draws into part of the targets)
            var rs = (src == PPXDepthEngine.GetBackbuffer()) ? PPXDepthEngine.RenderSize : new Point(src.Width, src.Height);
            var frame = new VistaFrame
            {
                Color = src,
                Velocity = velocity,
                DisplayWidth = dw,
                DisplayHeight = dh,
                RenderWidth = rs.X,
                RenderHeight = rs.Y,
                // NDC translation -> render pixels, FSR convention (projection += 2jx/W, -2jy/H)
                Jitter = new Vector2(j.X * rs.X * 0.5f, -j.Y * rs.Y * 0.5f),
                VelocityDepthScale = VELOCITY_DEPTH_SCALE,
                Reset = reset,
            };
            if (!backend.Dispatch(gd, in frame, Output))
            {
                PassThrough(gd, src);
                return;
            }

            if (PPXDepthEngine.TAASkipFinalBlit)
            {
                // a later stage consumes the result directly
                PPXDepthEngine.TAAOutput = Output;
            }
            else
            {
                // final stage: copy onto the chain's bound target (screen or next ping-pong RT)
                Blit(gd, Output);
            }
            history.Commit(c.FrameId);
        }

        private static void PassThrough(GraphicsDevice gd, RenderTarget2D src)
        {
            if (src == PPXDepthEngine.GetBackbuffer() && PPXDepthEngine.RenderRectActive)
            {
                // the scene fills only part of src (dynamic resolution): later stages read their input whole,
                // so stretch the used part over a full-size copy (or straight onto the bound target)
                var used = PPXDepthEngine.RenderSize;
                var vp = gd.Viewport;
                if (PPXDepthEngine.TAASkipFinalBlit)
                {
                    var bound = gd.GetRenderTargets();
                    EnsureOutput(gd, vp.Width, vp.Height);
                    gd.SetRenderTarget(Output);
                    Blit(gd, src, new Rectangle(0, 0, used.X, used.Y));
                    gd.SetRenderTargets(bound);
                    PPXDepthEngine.TAAOutput = Output;
                }
                else Blit(gd, src, new Rectangle(0, 0, used.X, used.Y));
                return;
            }
            if (PPXDepthEngine.TAASkipFinalBlit)
            {
                // hand the raw frame on; later stages sample by UV, so a render-res frame still fills the screen
                PPXDepthEngine.TAAOutput = src;
                return;
            }
            Blit(gd, src);
        }

        private static void Blit(GraphicsDevice gd, Texture2D tex, Rectangle? source = null)
        {
            if (_BlitSB == null || _BlitSB.GraphicsDevice != gd)
            {
                _BlitSB?.Dispose();
                _BlitSB = new SpriteBatch(gd);
            }
            gd.BlendState = BlendState.Opaque;
            _BlitSB.Begin(blendState: BlendState.Opaque, samplerState: SamplerState.LinearClamp);
            _BlitSB.Draw(tex, new Rectangle(0, 0, gd.Viewport.Width, gd.Viewport.Height), source, Color.White);
            _BlitSB.End();
        }

        private static void EnsureOutput(GraphicsDevice gd, int w, int h)
        {
            if (Output != null && Output.Width == w && Output.Height == h && Output.GraphicsDevice == gd) return;
            Output?.Dispose();
            Output = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
        }

        /// <summary>Free the output target when Vista is not the active resolve.</summary>
        public static void Release()
        {
            Output?.Dispose();
            Output = null;
        }
    }
}
