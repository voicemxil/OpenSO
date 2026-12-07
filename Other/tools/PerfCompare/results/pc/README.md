# PerfCompare results: Windows PC (RX 7900 GRE, 360 Hz display)

Upstream FreeSO vs OpenSO frame cost, lot `nightclub00_01.xml`, 1920x1080 windowed, DirectX and OpenGL.
3 runs per configuration, 15 s per zoom level (near / medium / far), builds alternated.

- Machine: Windows 11, AMD Radeon RX 7900 GRE, display 2560x1440 @ 360 Hz, window 1920x1080, nothing else on the GPU.
- A, upstream: `riperiperi/FreeSO` branch `archive` at `26173f63d` (2026-12-06) + `upstream-bench.patch` + `BenchHook.cs`. FSO.IDE win-x64 Release.
- B/C, OpenSO: `tools/perf-compare` at `f05b4c787`, FSO.IDE win-x64 Release, shaders compiled first.
- OpenGL OpenSO runs use the same build plus a one-line local fix (see "Two OpenSO bugs found"). Nothing of that is pushed.
- "cost" = update + draw submit + GPU wait (`glFinish`, OpenGL only). On DirectX gpu is 0, so DirectX cost is CPU only.
  Frame *intervals* are not costs: see "Pacing".

## Configurations

| | what | notes |
|---|---|---|
| A | upstream, its generated defaults + `AntiAlias=1` (4x MSAA) | auto-selects the display refresh rate (360), fixed timestep, vsync forced on |
| B | OpenSO first-run defaults | preset picked: **High** (RX 7900 GRE): `TAA=True`, `RenderScale=0.769`, no MSAA, bloom on; DirectX uses Vista V3, OpenGL falls back to Cosmic TAA. `VSync=True`, `FrameRateLimit=-1` |
| B2 | B with `VSync=False`, `FrameRateLimit=0` | same as B but not paced, for cost comparison |
| C | OpenSO matched to A | `OutputScale=RenderScale=TemporalScale=1`, `Upscaler=2`, `Sharpen=0`, `MSAALevel=4`, `AntiAlias=1`, `TAA=False`, `AO/Bloom=False`, `MotionBlur=0`, `LightingMode=3`, `ShadowQuality=2048`, `CityShadows=False`, `VSync=False`, `FrameRateLimit=0`, `TargetRefreshRate=60`. `[gfx]` line confirms `1920x1080 msaa4 scale1` |

`AutoDPI=0, DPIScaleFactor=1` were also set for B/C, otherwise OpenSO scaled the window.
C is uncapped on purpose (see "Pacing"). Configs are in `config/` (URL, GUID, account and path lines removed).

## Results (mean of 3 runs; ms per frame)

### A vs C, like for like (4x MSAA, same pixels)

DirectX (CPU cost: update + draw submit)

| zoom | A upstream | C OpenSO | C vs A |
|---|---|---|---|
| near | 0.468 | 0.374 | -20% |
| medium | 0.519 | 0.398 | -23% |
| far | 0.596 | 0.442 | -26% |

OpenGL (cost incl. GPU wait)

| zoom | A cost (draw / gpu) | C cost (draw / gpu) | C vs A |
|---|---|---|---|
| near | 1.642 (0.744 / 0.852) | 1.368 (0.585 / 0.750) | -17% |
| medium | 1.721 (0.786 / 0.888) | 1.459 (0.656 / 0.765) | -15% |
| far | 2.034 (0.902 / 1.084) | 1.590 (0.729 / 0.824) | -22% |

Update is tiny in both (A 0.04-0.06 ms, C 0.03-0.04 ms). Run-to-run spread is small (C: <=0.04 ms; A: <=0.15 ms, far DirectX 0.54-0.69).
The gap grows with zoom-out, i.e. with object count.

### Default experience (B/B2) vs upstream defaults (A)

| zoom | DX A | DX B (vsync, 350 fps) | DX B2 (uncapped) | GL A | GL B2 (uncapped) |
|---|---|---|---|---|---|
| near | 0.468 | 0.701 | 0.614 | 1.642 | 3.065 (gpu 1.823) |
| medium | 0.519 | 0.757 | 0.689 | 1.721 | 3.146 (gpu 1.766) |
| far | 0.596 | 0.836 | 0.774 | 2.034 | 3.359 (gpu 1.775) |

OpenSO's High preset costs about 30-50% more CPU than upstream defaults on DirectX (TAA/Vista + bloom + render scale) and
roughly 1.7-1.9x on OpenGL (GPU 1.8 ms vs 0.85-1.08 ms). That is the price of TAA + bloom, not of the engine.
B on OpenGL is capped at 60 fps by a bug (below): its cost (3.5-3.9 ms) is probably inflated by GPU clock-down at 60 fps and is not comparable.

### Where the OpenGL time goes (C, `OPENSO_GFXSTATS=2`, `logs/C-opengl-GFXSTATS2.log`)

The stage timers add their own sync points (frame ~2.2-2.4 ms vs 1.4 ms normally); relative sizes:

| stage | cpu ms | gpu ms |
|---|---|---|
| colour pass (world draw, 4x MSAA) | 1.3-1.5 | 0.75-0.78 |
| present + update | 0.37 | 0.19-0.21 |
| MSAA resolve ("before-resolve") | 0.12-0.16 | 0.12-0.15 |
| blit to backbuffer | 0.17-0.19 | 0.15-0.17 |
| ui + rest | 0.19-0.23 | 0 |
| world-setup | 0.04 | 0 |

The world colour pass is ~60% of the frame; everything else is small.

### Memory (mean of runs; DirectX / OpenGL)

| | managed heap MB | working set MB | alloc per frame |
|---|---|---|---|
| A | 251 / 242 | 743 / 815 | ~0.056 MB (DX) |
| B | 255 / 249 | 976 / 1195 | |
| C | 154 / 153 | 940 / 1019 | ~0.059 MB (DX) |

On this PC OpenSO's managed heap is **not** larger than upstream's (C is 40% smaller, B equal); its working set is 20-30% larger
(native/GPU-side memory). That differs from the Mac reference (~400 vs ~240 MB managed).
Lot open time is the same (1.3-1.6 s; B on OpenGL 3.4 s).

## Pacing (read before trusting any fps number)

- On this 360 Hz monitor upstream auto-selects `RefreshRate = 360` (`f4c4b25b8`, 2026-08-31), runs a **fixed 360 Hz timestep** with vsync forced on.
  Its ~357 fps is therefore pacing, not speed. Its `paced fps` dips to ~300 at medium/far zoom (missed frames).
- C is uncapped: DirectX ~1,100 fps, OpenGL ~650 fps. Costs, not fps, are the comparison.
- A runs with GPU idle between paced frames, which can let the GPU clock down and inflate its GPU ms. The OpenGL A-vs-C gap
  (GPU -12% to -24%) may include some of that. An upstream build with vsync/fixed step disabled would remove the doubt. Not done.

## Two OpenSO bugs found (not fixed in the repo)

1. `FSO.Windows/Program.cs` calls `startProxy.Start(UseDX)` with a static `UseDX = true` that nothing updates. With `-gl`, OpenGL is
   used but `GameFacade/World/FSOEnvironment.DirectX` are forced true by `GameStartProxy.Start`. The bench hook then reports `backend=dx11` and
   skips the GPU wait. Local fix: `var fsoProgram = new FSOProgram(); ... startProxy.Start(fsoProgram.UseDX);`.
   Runs from the unfixed build are kept in `csv/not-valid-as-opengl/` (they ran ~1,450 fps because no GPU wait was measured) and are not used.
2. Default `FrameRateLimit=-1` ("auto") resolves `DisplayHz` through `NativeWindow.GetDisplayInfo`. On Windows OpenGL the SDL window is not a
   WinForms form, so that lookup throws and returns 0, and `QueryDisplayHz()` skips its SDL fallback on Windows (`!OperatingSystem.IsWindows()`),
   returning 60. Result: default OpenSO on Windows + OpenGL is capped at 60 fps on a 360 Hz display (B: 56-60 fps).
   Probable fix: drop the `!IsWindows()` condition. DirectX is unaffected (B ran 350 fps, vsync-paced).

## Not covered / unverified

- `-3d`: A's cost changes with `-3d`, but C's does not (identical to its default run), so I cannot confirm C was in a different camera mode between the sets. No screenshots were taken; same framing between A and C is not visually confirmed.
- DirectX GPU cost is not measured (CPU only).
- Window 1920x1080 on a 2560x1440 display; RivaTuner/AMD overlays were installed on the machine (not confirmed hooked).
- 800x600 and earlier trial runs (display was 1024x768 and PrismLab was running) were discarded.

## Files

- `csv/dx`, `csv/opengl`: per-run CSVs (`<cfg>-<set>-r<n>.csv`; `-3d` and `-b2` sets included). `csv/not-valid-as-opengl`: see bug 1.
- `aggregate-tables.md`: all means (`agg.py` generates it); `compare-py-run1.md`: `compare.py` output for run 1.
- `config/`: the four `config.ini` files (A, B, B2, C).
