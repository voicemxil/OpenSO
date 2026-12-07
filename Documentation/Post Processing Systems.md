# Post Processing Systems

A post processing pipeline was created to test the ablity to add new shaders and rendering improvements.
It features an optional velocity and depth buffer that is enabled only when needed. The effects include
temporal anti-aliasing and upscaling (Vista V3), Ambient Occlusion (not ready-needs redone), Bloom, Motion Blur,
FXAA/SMAA, and FSR1/RCAS upscaling.

# Temporal AA: Vista V3
Temporal anti-aliasing nudges the camera by a fraction of a pixel every frame and blends the last
several frames together, so edges stop looking jagged and thin details stop shimmering. The same pass
is the **temporal upscaler**: the game can render below the output resolution (the Quality setting)
and reconstruct a sharp output-resolution image. Vista V3 is the only temporal resolve, with two backends:

| Backend | Where |
|---|---|
| D3D11 compute (`FSO.Windows/Rendering/Vista/VistaD3D11.cs`, `vista3.hlsl`) | Windows, DirectX |
| OpenGL fragment shaders (`tso.common/Rendering/VistaGL.cs`, `Vista/vista3.glsl`) | macOS, Linux, Windows `-gl` |

Each platform launcher registers its backend in `VistaUpscaler.CreateBackend`; iOS and Android register
none. Where Vista can't run (no backend, a device that lacks what it needs, a runtime failure reported
through `VistaUpscaler.MarkFailed`, or `OPENSO_VISTA=off`) there is no temporal AA at all: no jitter,
no temporal mip bias, the render scale goes back to the output resolution, and FXAA runs in its place.
The graphics dialog hides the Vista V3 option there.

## How the code is organized

| File | Role |
|---|---|
| `tso.world/World.cs` | `ChangeAAMode` (lot) and `ConfigureCityAA` (3D city) configure the shared `PPXDepthEngine` from `WorldConfig`. `TaaCapable` is the one test (TAA on and Vista available) every temporal gate uses. `PreDraw` jitters the projection (cycled Halton, `R2Jitter.SampleHalton`) only while the resolve is wired and ready. |
| `tso.client/Rendering/City/Terrain.cs` | The same jitter for the 3D city view. |
| `tso.common/Utils/PPXDepthEngine.cs` | The post chain (`DrawBackbuffer`): scale-resolve or temporal upscale, temporal AA, motion blur, post-AA, AO, bloom, sharpen, then the spatial upscale when the output is below the window. |
| `tso.world/Utils/VistaResolve.cs` | Runs as `PPXDepthEngine.TAAFunc`: hands the color and velocity targets and the jitter to the backend. Passes the frame through un-resolved while the backend's shaders are still compiling. |
| `tso.common/Utils/TemporalHistoryState.cs` | Bookkeeping for Vista's history (which lives in the backend): camera cuts, lot/city switches and frames presented without a resolve make the next resolve reset it. |
| `tso.common/Rendering/VistaSettings.cs` | Vista's tuning values. `OPENSO_VISTA="Name=value;..."` overrides them at startup and `OPENSO_VISTA_FILE` names a file that is re-read while the game runs. |

The velocity buffer is drawn by a single-sampled prepass of the 3D lot (`PPXDepthEngine.BeginPrepass`),
or as an extra render target in the city. Temporal AA turns hardware MSAA off, because a multisampled
velocity buffer averages motion at silhouettes.

# Motion Blur

Motion blur has two modes. **Camera** blur is a work in progress simple 2D effect derived from camera movement and
has nothing to do with the temporal systems. **Per-pixel** blur reads the same per-frame motion-vector
("velocity") buffer that temporal AA uses to track where each pixel moved. The engine renders that buffer
whenever either effect asks for it, so the two can run together or independently.
