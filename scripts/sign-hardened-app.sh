#!/bin/zsh
# Shared signing policy for Vault and its separate test app.
set -euo pipefail
cd "$(dirname "$0")/.."
APP="$1"
IDENTITY="$2"
IDENTIFIER="$3"
codesign --force --sign "$IDENTITY" --options runtime --timestamp=none "$APP/Contents/MacOS/VaultBrowserBridge"
codesign --force --sign "$IDENTITY" --options runtime --timestamp=none --entitlements scripts/node.entitlements "$APP/Contents/Resources/TF2Runtime/node"
codesign --force --sign "$IDENTITY" --options runtime --timestamp=none --identifier "$IDENTIFIER" "$APP"
codesign --verify --strict --deep "$APP"
swift scripts/verify-hardened-app.swift "$APP"
