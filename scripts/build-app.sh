#!/bin/zsh
# Builds Vault.app from the Swift package. No Xcode project needed.
set -euo pipefail
cd "$(dirname "$0")/.."
# Fail before touching the existing app if signing is unavailable. An Apple-issued
# identity gives Keychain a stable team partition; self-signed identities do not.
# Pin this Mac's Apple Development certificate so every update keeps its team
# identity. If it expires or is removed, stop instead of changing identities.
IDENTITY="${VAULT_SIGNING_IDENTITY:-B565A99C767F75E757B2247FD04EDC15A31C48D9}"
if [[ "$IDENTITY" == "-" ]] || ! security find-identity -v -p codesigning | grep -Fq -- "$IDENTITY"; then
  echo "error: valid signing identity '$IDENTITY' is unavailable; existing app preserved." >&2
  echo "Use VAULT_SIGNING_IDENTITY to select an installed Apple Development or Developer ID identity." >&2
  exit 1
fi
if [[ "$IDENTITY" == "Vault Dev" ]]; then
  echo "note: local self-signed builds can still require Keychain approval after changes."
fi
scripts/prepare-tf2.sh
swift build -c release --product VaultApp 2>&1 | tail -3
swift build -c release --product VaultBrowserBridge 2>&1 | tail -3
BIN="$(swift build -c release --show-bin-path)/VaultApp"
APP="build/Vault.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/Vault"
cp "$(dirname "$BIN")/VaultBrowserBridge" "$APP/Contents/MacOS/VaultBrowserBridge"
cp Resources/Info.plist "$APP/Contents/Info.plist"
cp -R Resources/Fonts "$APP/Contents/Resources/Fonts"
cp Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
python3 scripts/package-login-assist.py Resources/LoginAssist "$APP/Contents/Resources/LoginAssist"
python3 scripts/package-login-assist.py Resources/BrowserBrand "$APP/Contents/Resources/BrowserBrand" brand.js
cp -R Resources/TF2Utility "$APP/Contents/Resources/TF2Utility"
mkdir -p "$APP/Contents/Resources/TF2Runtime"
cp .build/tf2-runtime/node .build/tf2-runtime/NODE-LICENSE "$APP/Contents/Resources/TF2Runtime/"
scripts/sign-hardened-app.sh "$APP" "$IDENTITY" local.vault
echo "signed with: $IDENTITY"
echo "built $APP ($(du -sh "$APP" | cut -f1))"
# Spotlight, Launchpad and Finder open the installed copy, so an installed copy
# is replaced with every build instead of staying on an old version.
INSTALLED="/Applications/Vault.app"
if [[ -d "$INSTALLED" ]]; then
  rm -rf "$INSTALLED"
  ditto "$APP" "$INSTALLED"
  echo "updated $INSTALLED"
fi
