#!/bin/bash
set -euo pipefail

if [[ "$(uname -s)" != Darwin ]]; then
  echo "Build requires macOS and Xcode Command Line Tools." >&2
  exit 1
fi

source_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
app="${1:-$source_dir/build/CodexTool.app}"
mkdir -p "$app/Contents/MacOS"
xcrun swiftc -O -framework AppKit "$source_dir/main.swift" -o "$app/Contents/MacOS/CodexTool"
cp "$source_dir/Info.plist" "$app/Contents/Info.plist"
codesign --force --sign - "$app"
echo "$app"
