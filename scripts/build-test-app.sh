#!/bin/zsh
# Separate debug-only, passwordless app. Never opens the production vault.
set -euo pipefail
cd "$(dirname "$0")/.."
IDENTITY="${VAULT_SIGNING_IDENTITY:-B565A99C767F75E757B2247FD04EDC15A31C48D9}"
if [[ "$IDENTITY" == "-" ]] || ! security find-identity -v -p codesigning | grep -Fq -- "$IDENTITY"; then
  echo "error: valid Apple signing identity is required." >&2
  exit 1
fi
scripts/prepare-tf2.sh
swift build --product VaultApp 2>&1 | tail -5
swift build --product VaultBrowserBridge 2>&1 | tail -3
BIN="$(swift build --show-bin-path)/VaultApp"
APP="build/Vault Test.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/Vault Test"
cp "$(dirname "$BIN")/VaultBrowserBridge" "$APP/Contents/MacOS/VaultBrowserBridge"
python3 - "$APP" <<'PY'
import plistlib, sys
from pathlib import Path
info = plistlib.loads(Path('Resources/Info.plist').read_bytes())
info.update(CFBundleExecutable='Vault Test', CFBundleIdentifier='local.vault.testing', CFBundleName='Vault Test', LSUIElement=False)
info['CFBundleURLTypes'] = [{'CFBundleURLName': 'local.vault.testing', 'CFBundleURLSchemes': ['vault-test']}]
Path(sys.argv[1], 'Contents/Info.plist').write_bytes(plistlib.dumps(info))
PY
cp -R Resources/Fonts "$APP/Contents/Resources/Fonts"
cp Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
python3 scripts/package-login-assist.py Resources/LoginAssist "$APP/Contents/Resources/LoginAssist"
python3 scripts/package-login-assist.py Resources/BrowserBrand "$APP/Contents/Resources/BrowserBrand" brand.js
cp -R Resources/TF2Utility "$APP/Contents/Resources/TF2Utility"
mkdir -p "$APP/Contents/Resources/TF2Runtime"
cp .build/tf2-runtime/node .build/tf2-runtime/NODE-LICENSE "$APP/Contents/Resources/TF2Runtime/"
scripts/sign-hardened-app.sh "$APP" "$IDENTITY" local.vault.testing
echo "built $APP"
