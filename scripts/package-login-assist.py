#!/usr/bin/env python3
"""Package an extension's worker with a content-derived URL to invalidate Chrome's cache.

Usage: SOURCE DESTINATION [FILE ...]. The files default to the login extension's.
"""
import hashlib
import json
import pathlib
import shutil
import sys

source, destination = map(pathlib.Path, sys.argv[1:3])
destination.mkdir(parents=True, exist_ok=True)
worker = (source / "background.js").read_bytes()
worker_name = f"background-{hashlib.sha256(worker).hexdigest()[:20]}.js"
# Explicit UTF-8 and LF: Windows would otherwise read the locale code page and write CRLF,
# and the packaged bytes must be the same on every system.
manifest = json.loads((source / "manifest.json").read_text(encoding="utf-8"))
manifest["background"]["service_worker"] = worker_name
assets = tuple(sys.argv[3:]) or ("identity.js", "capture.js", "backpack.js", "signup.js", "launch.js", "fill.js", "popup.html", "popup.js", "popup.css")
# Unpacked extensions also need a different manifest version to activate a
# changed worker in an existing profile. Fingerprint every packaged resource so
# UI-only Vault rebuilds keep the version, while any extension edit changes it.
fingerprint = hashlib.sha256(json.dumps(manifest, sort_keys=True).encode() + worker)
for name in assets:
    fingerprint.update((source / name).read_bytes())
digest = fingerprint.digest()
manifest["version"] = ".".join(str(int.from_bytes(digest[i:i + 2], "big")) for i in range(0, 8, 2))
(destination / worker_name).write_bytes(worker)
for name in assets:
    shutil.copyfile(source / name, destination / name)
# Publish the manifest after its referenced files are in place.
(destination / "manifest.json").write_bytes((json.dumps(manifest, indent=2) + "\n").encode("utf-8"))
(destination / "launcher.js").unlink(missing_ok=True)
