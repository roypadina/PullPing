#!/usr/bin/env bash
# Builds the Windows package on macOS or Linux: build.sh [version]
# Result: windows/out/PullPing/ (the folder install.ps1 is run from) and windows/out/pullping-windows-x64.tgz.
set -euo pipefail

[[ $# -le 1 && "${1:-}" != -* ]] || { echo "usage: $0 [version]" >&2; exit 2; }
windows_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$windows_dir"

out="$windows_dir/out"
app="$out/PullPing"
market="$app/claude-marketplace"
archive="$out/pullping-windows-x64.tgz"
mkdir -p "$out"
echo '*' > "$out/.gitignore"  # build results never get into git
rm -rf -- "$app" "$archive"
stage="$(mktemp -d "$out/.publish.XXXXXX")"
trap 'rm -rf -- "$stage"' EXIT

publish=(-c Release -r win-x64 --self-contained -v q -m:1 --disable-build-servers
         -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
         -p:DebugType=None -p:DebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false)
[[ -z "${1:-}" ]] || publish+=("-p:Version=$1")

# WPF cannot be trimmed. The command line is trimmed and precompiled: every hook starts it anew.
dotnet publish src/App/App.csproj "${publish[@]}" -o "$stage/app" -p:PublishTrimmed=false
dotnet publish src/Cli/Cli.csproj "${publish[@]}" -o "$stage/cli" -p:PublishTrimmed=true -p:PublishReadyToRun=true

bash Scripts/make-plugin.sh "$market" ${1:+"$1"}
mkdir -p "$market/plugin/bin"
cp "$stage/app/PullPingApp.exe" "$app/"
cp "$stage/cli/pullping.exe" "$market/plugin/bin/"
cp install/install.ps1 install/uninstall.ps1 "$app/"

# No ._ files of macOS in the archive.
COPYFILE_DISABLE=1 tar -czf "$archive" -C "$out" PullPing
du -h "$app/PullPingApp.exe" "$market/plugin/bin/pullping.exe" "$archive"
