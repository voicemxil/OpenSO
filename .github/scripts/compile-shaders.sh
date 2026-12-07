#!/usr/bin/env bash
# Compile the desktop effect shaders (ContentSrc/Effects/*.fx) from source into the platform content dirs:
# Content/DX/Effects (Windows client) and Content/OGL/Effects (DesktopGL: linux/osx clients).
#
#   bash .github/scripts/compile-shaders.sh          # Windows: DX + OGL.  macOS/Linux: OGL (see below)
#   bash .github/scripts/compile-shaders.sh ogl      # just one target (dx | ogl)
#
# Compiled effect .xnb files are NOT committed (they're gitignored): every build path compiles them from
# source with this script — CI (dotnet.yml, release.yml, mac-test.yml) and local builds alike. A .fx edit
# used to leave a committed .xnb silently stale, which shipped real bugs (TAA source changes that never took
# effect; a Vitaboy .xnb missing a technique the C# indexed, crashing non-Windows clients).
#
# Platforms:
#   Windows       — runs natively (Git Bash) and builds both targets. This is what CI uses.
#   macOS / Linux — MonoGame's effect compiler runs Microsoft's HLSL compiler under Wine. One-time setup:
#                   "Compiling shaders on macOS / Linux" in Documentation/Building OpenSO.md. The script finds
#                   Wine Stable.app and the ~/.winemonogame prefix itself, so no shell-profile edits are needed.
#                   Only the OGL (DesktopGL) target builds here: mgcb's DX path post-processes the bytecode with
#                   a native d3dcompiler_47 call outside Wine, which can't load on macOS/Linux. The Mac and
#                   Linux clients only load OGL, so that's the set you iterate on locally; CI builds DX.
#                   mgfxc also passes source paths to Wine unquoted, so a checkout path with spaces breaks it:
#                   the build runs in a space-free mirror under $TMPDIR (kept between runs, so mgcb's
#                   incremental build only recompiles changed effects) and the .xnb are copied back.
#
# Excludes:
#   *iOS*.fx        — iOS-only variants (GLVer==2 path, iOS/Android only; desktop's WorldContent.EffectSuffix
#                     is "" so it always loads the non-iOS effects — confirmed, they're never loaded on
#                     desktop). Their .fx SOURCE stays for the iOS target (TSOClientContentiOS.mgcb) but they
#                     don't compile for the desktop profile (X5426), so this glob-based build must skip them.
#   LightingCommon.fx — an #include, not a standalone effect (no technique); never in the .mgcb build lists.
set -euo pipefail

CONTENT_DIR="$(cd "$(dirname "$0")/../../TSOClient/tso.content" && pwd)"

use_wine=0
case "$(uname -s)" in
  Darwin | Linux) use_wine=1 ;;
esac

targets=()
for arg in "$@"; do
  case "$(printf '%s' "$arg" | tr '[:upper:]' '[:lower:]')" in
    dx) targets+=(DX) ;;
    ogl | gl | desktopgl) targets+=(OGL) ;;
    *) echo "usage: $0 [dx] [ogl]" >&2; exit 2 ;;
  esac
done
if [ ${#targets[@]} -eq 0 ]; then
  if [ "$use_wine" = 1 ]; then targets=(OGL); else targets=(DX OGL); fi
fi

# Content root the build runs in: the repo itself on Windows; a space-free mirror with Wine.
ROOT="$CONTENT_DIR"

if [ "$use_wine" = 1 ]; then
  for t in "${targets[@]}"; do
    if [ "$t" = DX ]; then
      echo "error: the DX target only builds on Windows (mgcb's DX path needs a native d3dcompiler_47)." >&2
      echo "       Build OGL here (the Mac/Linux clients' set); CI compiles DX for the Windows client." >&2
      exit 2
    fi
  done

  export MGFXC_WINE_PATH="${MGFXC_WINE_PATH:-$HOME/.winemonogame}"
  if ! command -v wine >/dev/null 2>&1; then
    for d in "$HOME/Applications/Wine Stable.app/Contents/Resources/wine/bin" \
             "/Applications/Wine Stable.app/Contents/Resources/wine/bin"; do
      if [ -x "$d/wine" ]; then export PATH="$d:$PATH"; break; fi
    done
  fi
  # MonoGame's setup script drops a wine64 -> wine wrapper into the prefix (Wine 11 is wow64-only).
  export PATH="$PATH:$MGFXC_WINE_PATH"
  export WINEDEBUG="${WINEDEBUG:--all}"
  if ! command -v wine >/dev/null 2>&1 || [ ! -e "$MGFXC_WINE_PATH/drive_c/fxccs.dll" ]; then
    echo "error: MonoGame's Wine shader toolchain isn't set up (need 'wine' and $MGFXC_WINE_PATH)." >&2
    echo "       See 'Compiling shaders on macOS / Linux' in Documentation/Building OpenSO.md." >&2
    exit 1
  fi

  key="$(printf '%s' "$CONTENT_DIR" | cksum | cut -d' ' -f1)"
  ROOT="${TMPDIR:-/tmp}"
  ROOT="${ROOT%/}/openso-shaders-$key"
  case "$ROOT" in *" "*) ROOT="/tmp/openso-shaders-$key" ;; esac
  mkdir -p "$ROOT/.config" "$ROOT/ContentSrc/Effects"
  cp "$CONTENT_DIR/.config/dotnet-tools.json" "$ROOT/.config/"
  rsync -a --delete "$CONTENT_DIR/ContentSrc/Effects/" "$ROOT/ContentSrc/Effects/"
fi

cd "$ROOT"
dotnet tool restore >/dev/null

resp=""
trap 'if [ -n "$resp" ]; then rm -f "$resp"; fi' EXIT

build() {  # <outdir> <platform>
  # Separate `local` statements: on one line (`local a=$1 b=${a}`) bash expands every argument BEFORE
  # running the assignments, so ${outdir} would still be unbound and `set -u` would abort ("unbound variable").
  local outdir="$1"
  local platform="$2"
  resp="ContentSrc/_ci_${outdir}.mgcb"
  {
    echo "/outputDir:../Content/$outdir"
    echo "/intermediateDir:obj/ci_$outdir"
    echo "/platform:$platform"
    echo "/profile:Reach"
    echo "/compress:False"
    for fx in ContentSrc/Effects/*.fx; do
      b="$(basename "$fx")"
      case "$b" in *iOS*.fx | LightingCommon.fx) continue ;; esac
      name="Effects/$b"
      printf '#begin %s\n/importer:EffectImporter\n/processor:EffectProcessor\n/processorParam:DebugMode=Auto\n/build:%s\n' "$name" "$name"
    done
  } > "$resp"
  echo "== Compiling desktop effects for $platform -> Content/$outdir/Effects =="
  ( cd ContentSrc && dotnet mgcb "/@:$(basename "$resp")" )
  rm -f "$resp"
  resp=""
  if [ "$ROOT" != "$CONTENT_DIR" ]; then
    mkdir -p "$CONTENT_DIR/Content/$outdir/Effects"
    rsync -a --delete "$ROOT/Content/$outdir/Effects/" "$CONTENT_DIR/Content/$outdir/Effects/"
  fi
}

for t in "${targets[@]}"; do
  case "$t" in
    DX) build DX Windows ;;
    OGL) build OGL DesktopGL ;;
  esac
done
