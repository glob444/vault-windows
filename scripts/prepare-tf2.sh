#!/bin/zsh
# Pinned official runtime; isolated from Homebrew and the user's Node settings.
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=24.20.0
case "$(uname -m)" in
  arm64) ARCH=arm64; SHA=40e5607e5ecb3db9192723776da2d75d966260fc74a7a9e731c1bd67dda96bc8 ;;
  x86_64) ARCH=x64; SHA=9e5b2644cf107befb6aefca676b96d3296bc10138096f022ed378d6233ed81f4 ;;
  *) echo 'Unsupported Mac architecture' >&2; exit 1 ;;
esac
DIST="node-v${VERSION}-darwin-${ARCH}"
CACHE="$PWD/.build/tf2-runtime"
mkdir -p "$CACHE"
if [[ ! -x "$CACHE/$DIST/bin/node" ]]; then
  curl --fail --location --silent --show-error "https://nodejs.org/dist/v${VERSION}/${DIST}.tar.gz" -o "$CACHE/download.tar.gz"
  ACTUAL="$(shasum -a 256 "$CACHE/download.tar.gz" | cut -d ' ' -f1)"
  [[ "$ACTUAL" == "$SHA" ]] || { echo 'Node runtime checksum mismatch' >&2; exit 1; }
  tar -xzf "$CACHE/download.tar.gz" -C "$CACHE"
  rm "$CACHE/download.tar.gz"
fi
LOCK="$(shasum -a 256 Resources/TF2Utility/package-lock.json | cut -d ' ' -f1)"
if [[ ! -d Resources/TF2Utility/node_modules || ! -f "$CACHE/dependencies.sha256" || "$(cat "$CACHE/dependencies.sha256")" != "$LOCK" ]]; then
  PATH="$CACHE/$DIST/bin:/usr/bin:/bin" "$CACHE/$DIST/bin/node" "$CACHE/$DIST/lib/node_modules/npm/bin/npm-cli.js" ci --ignore-scripts --omit=dev --no-audit --no-fund --prefix Resources/TF2Utility
  print -r -- "$LOCK" > "$CACHE/dependencies.sha256"
fi
cp "$CACHE/$DIST/bin/node" "$CACHE/node"
cp "$CACHE/$DIST/LICENSE" "$CACHE/NODE-LICENSE"
