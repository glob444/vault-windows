"""Writes Resources/Info.plist as JSON: Info.json next to Vault.exe is the Windows build's
counterpart of Vault.app/Contents/Info.plist (bundle identifier, name, version, URL scheme).

Usage: info-json.py INFO_PLIST DESTINATION [test]
With "test" it applies exactly the changes Scripts/build-test-app.sh makes for Vault Test.
"""
import json
import pathlib
import plistlib
import sys

source, destination = sys.argv[1:3]
variant = sys.argv[3] if len(sys.argv) > 3 else ""
info = plistlib.loads(pathlib.Path(source).read_bytes())
if variant == "test":
    info.update(CFBundleExecutable="Vault Test", CFBundleIdentifier="local.vault.testing", CFBundleName="Vault Test", LSUIElement=False)
    info["CFBundleURLTypes"] = [{"CFBundleURLName": "local.vault.testing", "CFBundleURLSchemes": ["vault-test"]}]
elif variant:
    sys.exit(f"unknown variant {variant!r}")
pathlib.Path(destination).write_bytes((json.dumps(info, indent=2) + "\n").encode("utf-8"))
