#!/bin/sh
# Puts the Windows claude-marketplace folder together: make-plugin.sh <folder> [version]
# windows/plugin, when there is one, is the content of <folder>/plugin. plugin/bin/pullping.exe is the packaging step's.
# The marketplace file is the Mac's (one source), pointing at that folder.
set -eu
[ $# -eq 1 ] || [ $# -eq 2 ] || { echo "usage: make-plugin.sh <folder> [version]" >&2; exit 2; }
win=$(cd "$(dirname "$0")/.." && pwd)
version=${2:-$(sed -n 's|.*<Version>\([0-9A-Za-z.+-]*\)</Version>.*|\1|p' "$win/Directory.Build.props")}
[ -n "$version" ] || { echo "make-plugin: no <Version> in Directory.Build.props" >&2; exit 1; }
mkdir -p "$1/.claude-plugin" "$1/plugin"
sed 's|"source": *"\./pullping"|"source": "./plugin"|' "$win/../plugin/.claude-plugin/marketplace.json" > "$1/.claude-plugin/marketplace.json"
grep -q '"\./plugin"' "$1/.claude-plugin/marketplace.json" || { echo "make-plugin: the Mac's marketplace.json changed its source" >&2; exit 1; }
if [ -d "$win/plugin" ]; then
  cp -R "$win/plugin/." "$1/plugin/"
  # The source stays the Mac's; the made one has the version of the program in it.
  sed "s|\"version\": *\"[^\"]*\"|\"version\": \"$version\"|" "$win/plugin/.claude-plugin/plugin.json" > "$1/plugin/.claude-plugin/plugin.json"
  grep -qF "\"version\": \"$version\"" "$1/plugin/.claude-plugin/plugin.json" || { echo "make-plugin: no version in plugin.json" >&2; exit 1; }
fi
