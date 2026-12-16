#!/usr/bin/env bash
# Builds TracyClient.dll (Windows x64) for profiling the plugin with Tracy.
# Debug builds copy it next to the plugin when it's here; Release builds,
# and so the published plugin, never do.
#
# Needs mingw64-gcc-c++ (Fedora) or g++-mingw-w64-x86-64 (Debian/Ubuntu).
# The version must match the profiler you connect with (tracy --version).
set -euo pipefail

VERSION="${1:-0.15.0}"
HERE="$(cd "$(dirname "$0")" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

curl -fsSL "https://github.com/wolfpld/tracy/archive/refs/tags/v${VERSION}.tar.gz" | tar xz -C "$WORK"
SRC="$WORK/tracy-${VERSION}/public"

# Inside the game: no crash handler (the game and Dalamud have theirs), no
# sampling or system tracing (they need ETW, which Wine doesn't have), no
# call stacks (they'd be .NET frames Tracy can't name). Only listens on
# localhost and collects only while a profiler is connected. Manual
# lifetime so it starts when the plugin says, not inside DllMain; the plugin
# never shuts it down (see Tracy.cs for why).
x86_64-w64-mingw32-g++ -std=c++17 -O2 -shared -o "$HERE/TracyClient.dll" "$SRC/TracyClient.cpp" \
    -DTRACY_ENABLE -DTRACY_EXPORTS -DTRACY_ON_DEMAND \
    -DTRACY_MANUAL_LIFETIME -DTRACY_DELAYED_INIT \
    -DTRACY_NO_CRASH_HANDLER -DTRACY_NO_SAMPLING -DTRACY_NO_SYSTEM_TRACING \
    -DTRACY_NO_CONTEXT_SWITCH -DTRACY_NO_CALLSTACK -DTRACY_NO_CODE_TRANSFER \
    -DTRACY_NO_FRAME_IMAGE -DTRACY_NO_VSYNC_CAPTURE -DTRACY_ONLY_LOCALHOST \
    -static -static-libgcc -static-libstdc++ \
    -lws2_32 -ldbghelp -ladvapi32 -luser32 -lsecur32

echo "Built $HERE/TracyClient.dll (Tracy $VERSION)"
