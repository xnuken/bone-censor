#!/usr/bin/env bash
# Draws every page of the settings window to PNG files, outside the game,
# with Dalamud's own ImGui (see BoneCensor.UiPreview). On Linux it runs under
# XIVLauncher's Wine and Windows .NET, in a Wine prefix of its own.
#
#   tools/ui-preview.sh [--advanced] [--scale 1.7] [--only control] [--defaults] [--fixed]
#
# Pictures go to .context/ui-preview/, one per page and sub-tab, each as
# long as the page (--fixed: cut off at the window's height, as in game). The settings shown are a copy of your
# own (~/.xlcore/pluginConfigs/BoneCensor.json), read and never written;
# --defaults shows a fresh install's instead. Other arguments are passed on.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
xl="${XLCORE:-$HOME/.xlcore}"
out="$root/.context/ui-preview"
config="$xl/pluginConfigs/BoneCensor.json"

args=()
scale=""
for a in "$@"; do
    case "$a" in
        --defaults) config="" ;;
        *) args+=("$a") ;;
    esac
done
# Dalamud's UI scale, unless one was given.
if [[ " ${args[*]-} " != *" --scale "* ]]; then
    scale="$(grep -o '"GlobalUiScale": *[0-9.]*' "$xl/dalamudConfig.json" 2>/dev/null | grep -o '[0-9.]*$' || true)"
    args+=(--scale "${scale:-1}")
fi

dotnet build "$root/BoneCensor.UiPreview" -c Release -v quiet -nologo -clp:NoSummary >&2
bin="$root/BoneCensor.UiPreview/bin/Release/net10.0-windows"

wine="$(ls -d "$xl"/compatibilitytool/wine/*/bin/wine 2>/dev/null | sort -V | tail -n 1)"
[[ -x "$wine" ]] || { echo "No Wine under $xl/compatibilitytool/wine" >&2; exit 1; }
dotnet="$xl/runtime/dotnet.exe"
[[ -f "$dotnet" ]] || { echo "No Windows .NET at $dotnet" >&2; exit 1; }

win() { echo "Z:${1//\//\\}"; }
mkdir -p "$out"
rm -f "$out"/*.png
export WINEPREFIX="${UI_PREVIEW_PREFIX:-$HOME/.cache/bonecensor-ui-preview/prefix}"
export WINEDEBUG=-all WINEDLLOVERRIDES="mshtml="
mkdir -p "$WINEPREFIX"

"$wine" "$dotnet" "$(win "$bin/BoneCensor.UiPreview.dll")" \
    --out "$(win "$out")" \
    --dalamud "$(win "$xl/dalamud/Hooks/dev")" \
    --fonts "$(win "$xl/dalamudAssets/dev/UIRes")" \
    ${config:+--config "$(win "$config")"} \
    "${args[@]}"
