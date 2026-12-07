# PerfCompare

Compares the client's frame cost between builds, mainly OpenSO against upstream FreeSO
(`riperiperi/FreeSO`, branch `archive`).

Both builds get the same small hook, `TSOClient/tso.client/BenchHook.cs`. With `OPENSO_BENCH` set the client
skips the login screen, opens a lot in sandbox mode, measures every frame for a fixed time at near, medium
and far zoom, writes a CSV and exits. No server and no account are involved.

## What is measured

Per frame: time in `Update`, time `Draw` took to submit, and how long the GPU then needed to finish
(`glFinish`, OpenGL only). Their sum is the frame's **cost**. The frame cap and vsync are left as each build
has them, because the two builds pace frames differently (upstream runs a fixed timestep with vsync forced
on; OpenSO runs a variable timestep with its own pacer), so a raw frame rate would compare the caps and not
the work. The CSV header also records lot open time, garbage collections, allocation and memory.

On DirectX the GPU wait is not measured (the column is 0), so there the cost is CPU time only.

## Running it

OpenSO, from a client build:

    OPENSO_BENCH=Content/Blueprints/nightclub00_01.xml OPENSO_BENCH_OUT=ours.csv ./OpenSO 1280x720 w

Upstream, from a checkout of `archive`:

    git apply /path/to/OpenSO/Other/tools/PerfCompare/upstream-bench.patch
    cp /path/to/OpenSO/TSOClient/tso.client/BenchHook.cs TSOClient/tso.client/
    dotnet publish TSOClient/FSO.Unix -c Release -r osx-arm64 --self-contained -o out   # FSO.IDE and win-x64 on Windows
    cd out && OPENSO_BENCH=Content/Blueprints/nightclub00_01.xml OPENSO_BENCH_OUT=up.csv ./FreeSO 1280x720 w

On Windows set the variables with `set` or `$env:` first. On an Apple silicon Mac a locally published
upstream binary has to be signed before it will start: `codesign -s - --force out/FreeSO`.

Then:

    python3 compare.py upstream=up.csv openso=ours.csv

`OPENSO_BENCH_SECS` changes the seconds measured per zoom level (default 15). The blueprints in
`Content/Blueprints` ship with both builds; any `.xml` blueprint or `.fsov` save works.

## Getting a fair comparison

- **Same pixels.** OpenSO has three resolutions: the upscaler's input, the output resolution (where
  anti-aliasing runs) and the window, which the output is spatially upscaled to. Set `OutputScale` so the
  output resolution equals what upstream renders (1 on an ordinary display; 0.5 on a Retina Mac, where the
  window is twice upstream's size in pixels), keep `RenderScale` equal to it and `TemporalScale=1`, and use the
  sharp bilinear upscaler (`Upscaler=2`, `Sharpen=0`). Setting `RenderScale` alone does not change the output
  resolution. A short run with `OPENSO_GFXSTATS=1` prints what is really drawn, e.g. `1280x720 msaa4 scale0.5`.
- **Same anti-aliasing.** Upstream only has the legacy `AntiAlias` setting. Use its middle value on both:
  `AntiAlias=1` upstream, and `AntiAlias=1`, `MSAALevel=4`, `SuperSampling=1`, `PostAA=0`, `TAA=False` in
  OpenSO (4x MSAA, no supersampling, no post-process AA).
- **Same mode.** Upstream and OpenSO both start with the 2D camera; `-3d` starts either in the 3D camera.
  Compare like with like, then OpenSO's defaults separately as "what players get".
- **Same settings.** Each build reads its own `Content/config.ini`. For the like-for-like runs also set, in
  OpenSO's: `IsNewInstall=False`, `DynamicResolution=False`, `AO=False`, `Bloom=False`, `MotionBlur=0`,
  `LightingMode=3`, `ComplexShaders=True`, `ShadowQuality=2048`, `CityShadows=False`, and `FrameRateLimit` and
  `TargetRefreshRate` equal to upstream's `TargetRefreshRate`. A lower frame cap raises the measured cost of
  the same work, because the machine clocks down.
- **Window in front.** OpenSO drops to 30 fps when its window loses focus, so leave the window focused for
  the whole run. `paced fps` in the output shows whether that happened.
- **Quiet machine.** Close other clients and anything else using the GPU, and run each configuration a few
  times.
