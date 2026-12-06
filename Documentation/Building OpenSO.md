# Building OpenSO

> This document originally described FreeSO's legacy Visual Studio/.NET Framework build (targeting
> pack workarounds, Protobuild, Azure Pipelines). OpenSO has since moved the whole solution to
> modern SDK-style projects on a single .NET SDK, so that history no longer applies — this page
> describes the current build.

Historically FreeSO's client and server targeted different, older runtimes and had to be built on
Windows even in CI. OpenSO's client and server now both build against the **same .NET 10 SDK**, and
build/publish cleanly from the `dotnet` CLI on Windows, Linux, and macOS (see `.github/workflows/dotnet.yml`
and `release.yml`, which build every supported platform on every push/release). Visual Studio is still a
perfectly good editor for the solution, but it is no longer required.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download) — the only SDK required for the client and server.
- Git, cloned **with submodules** (`git clone --recurse-submodules`, or `git submodule update --init` after
  a plain clone) — `Other/libs/FSOMonoGame`, `Other/libs/FSOMina.NET`, and `Other/libs/assimp-net` are
  submodules that a handful of `Other/libs/*` projects in the solution reference directly.
- Visual Studio 2022 (optional) or any editor/IDE that understands SDK-style `.csproj` files.

MonoGame itself comes in via NuGet (`MonoGame.Framework.DesktopGL` / `MonoGame.Framework.WindowsDX`,
referenced directly by the client projects) — no separate MonoGame install or Protobuild project
generation step is needed.

One exception: `FSO.TAALab`, a standalone TAA-tuning dev harness (not part of the shipped client or
server), still targets `net9.0-windows` — it's an experimental tool, not a production
project, so it doesn't need to factor into your SDK choice. See
[`TSOClient/FSO.TAALab/README.md`](../TSOClient/FSO.TAALab/README.md) for what it does, what production
TAA code it mirrors, and how to build/run it.

## Build Process

Open `./TSOClient/FreeSO.sln` in Visual Studio, or build individual projects from the command line with
`dotnet build`/`dotnet publish`. Change the active/target project to change which aspect you build:

- `FSO.Windows`: The Windows-only client (`OpenSO.exe`).
- `FSO.IDE`: The Windows client bundled with Volcanic. This is the project CI publishes for the Windows
  release asset — its output folder contains the full client plus the IDE/JIT tooling.
  - Don't always use this as your run target — the IDE can run out of memory or misbehave in multiplayer;
    it's not meant for normal play.
- `FSO.Unix`: The cross-platform client (macOS/Linux, also produces `OpenSO.exe`), published for
  `linux-x64`/`osx-x64`/`osx-arm64`.
- `FSO.Server.Core`: The server. Publish it and launch the output with `dotnet FSO.Server.Core.dll run`
  (framework-dependent) or run the self-contained executable directly, depending on how you published it.
- `FSOFacadeWorker`: A worker application that builds 3D thumbnails for properties that have been updated since their last thumbnail upload. A bit memory hungry, so closes itself after processing a few.
- `FSO.Server.Watchdog`: A legacy helper that tries to self-update the server using update data it downloaded. Superseded for Docker deployments by the image-based auto-update flow in `docker/DEPLOY.md`.

Building in Debug does make it a lot easier to make changes and debug when anything goes wrong, but it impacts performance very significantly. Don't distribute a debug build to players.

## Content Build

Fonts and textures ship prebuilt in `TSOClient/tso.content/Content`, but the **effect shaders are not
committed**: `Content/DX/Effects` and `Content/OGL/Effects` are gitignored and built from
`TSOClient/tso.content/ContentSrc/Effects/*.fx` by one script, used by CI and local builds alike:

```bash
bash .github/scripts/compile-shaders.sh
```

It runs `dotnet tool restore` (the pinned `dotnet-mgcb` from `TSOClient/tso.content/.config/dotnet-tools.json`)
and builds every desktop effect. On Windows (Git Bash) it builds both sets: `DX` for the DirectX client and
`OGL` for DesktopGL. Pass `dx` or `ogl` to build just one. Rerun it after editing a `.fx`. The client projects
check for this: `FSO.Unix` (needs `OGL`) and `FSO.Windows` (needs `DX` and `OGL`) fail the build when a set is
missing, and warn when a `.fx` is newer than its `.xnb`. `-p:SkipShaderCheck=true` turns the check off.

Committed shader binaries used to go stale whenever their source changed and nobody rebuilt them. That shipped
real bugs, like a Vitaboy shader missing a technique the C# code indexed. Building them from source on every
path removes that whole class of bug.

### Compiling shaders on macOS / Linux

MonoGame's effect compiler calls Microsoft's HLSL compiler, which only runs on Windows, so on macOS and Linux it
runs under [Wine](https://www.winehq.org/). This follows MonoGame's
[Wine setup guide](https://docs.monogame.net/articles/getting_started/tools/wine_setup.html). One-time setup on
macOS (Apple Silicon needs [Rosetta](https://support.apple.com/en-us/102527), because the Wine build is x86_64):

1. Install 7-Zip (`brew install p7zip`), then download Wine Stable from
   [Gcenx/macOS_Wine_builds](https://github.com/Gcenx/macOS_Wine_builds/releases) (`wine-stable-*-macos-x64.tar.xz`).
   The Homebrew `wine-stable` cask is disabled because it fails Gatekeeper. Unpack it into `~/Applications`
   (no sudo needed) and clear the quarantine flag:

   ```bash
   tar -xJf wine-stable-11.0_1-macos-x64.tar.xz && mv "Wine Stable.app" ~/Applications/ && xattr -dr com.apple.quarantine ~/Applications/"Wine Stable.app"
   ```

2. Run MonoGame's prefix setup script, [`net9_mgfxc_wine_setup.sh`](https://monogame.net/downloads/net9_mgfxc_wine_setup.sh),
   with Wine on the `PATH`. It creates `~/.winemonogame` and downloads the Windows .NET SDK, `d3dcompiler_47.dll`
   and MonoGame's `fxccs` helper into it (about 335 MB). Delete `~/.winemonogame` to undo it. It also appends
   `MGFXC_WINE_PATH` and a `PATH` entry to `~/.profile` and `~/.zprofile`. You can drop those lines:
   `compile-shaders.sh` finds `~/Applications/Wine Stable.app` (or `/Applications`) and `~/.winemonogame` on its own.

   ```bash
   PATH="$HOME/Applications/Wine Stable.app/Contents/Resources/wine/bin:$PATH" bash net9_mgfxc_wine_setup.sh
   ```

After that, `bash .github/scripts/compile-shaders.sh` builds the `OGL` set (the one the Mac and Linux clients
load). A full cold build takes about 3–4 minutes on an M-series Mac. Later runs only recompile the effects whose
`.fx` changed. Known limits:

- **DX only builds on Windows.** For the DirectX target, mgcb post-processes the bytecode with a native
  `d3dcompiler_47` call outside Wine, which can't load on macOS or Linux. CI builds DX for the Windows client.
- **Paths with spaces.** mgcb hands source paths to Wine unquoted, so the script builds in a space-free mirror
  under `$TMPDIR` and copies the `.xnb` back.
- **Mac output matches CI with one exception.** Apart from host-specific details (CRLF vs LF in the generated GLSL
  and zero padding), a Mac `OGL` build matches CI's Windows build for every effect except `LightMap2D`. The Wine
  prefix gets an older `d3dcompiler_47` (10.0.15063, taken from a Firefox installer), which schedules the
  float `%` code differently. The instructions are the same, but their order differs. Shipped builds always use CI's shaders.

You can find the content projects for each target in `TSOClient/tso.content/ContentSrc/`:

- TSOClientContent.mgcb: OpenGL content
- TSOClientContentDX.mgcb: DirectX content
- TSOClientContentiOS.mgcb: iOS content. Not really used now - makes some changes to shaders for OpenGL ES 2.0 support.

## CI

OpenSO builds on GitHub Actions:

- `.github/workflows/compile-shaders.yml` — reusable job (Windows) that compiles the DX and OGL shader sets
  and uploads them as the `shaders-dx` / `shaders-ogl` artifacts. Every workflow below that builds a client
  calls it first.
- `.github/workflows/dotnet.yml` — per-push CI. Compiles shaders, then publishes the client (`FSO.IDE` for
  Windows, `FSO.Unix` for linux/osx-x64/osx-arm64) and the server (`FSO.Server.Core`, linux-x64/win-x64) as
  build artifacts. Doesn't cut a release.
- `.github/workflows/release.yml` — tag-triggered release build. Same client/server matrix, plus
  version-stamping, delta-patch generation, and the per-RID distribution manifest. See
  [Updates.md](./Updates.md) and [update-manifest.md](./update-manifest.md) for what it publishes.
- `.github/workflows/docker.yml` — builds and pushes the server's Docker image on every push to `main`.

FreeSO's original Azure Pipelines build (`windows-2019`, frozen to dodge a .NET Framework targeting-pack
issue on newer images) is no longer used by this fork.
