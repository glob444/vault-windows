# Windows build scripts

Windows PowerShell 5.1 scripts. They are the Windows counterparts of the macOS `Scripts/*.sh`. Run each script from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\<script>.ps1 [options]
```

Every script stops at the first error, and every script can safely be run again. A second run downloads nothing and redoes nothing that is still current.

| Script | macOS counterpart | What it does |
| --- | --- | --- |
| `build.ps1` | `Scripts/build-app.sh` | Builds `windows\dist\Vault\`. It runs `prepare-tf2.ps1` and `package-extensions.ps1` itself. |
| `build.ps1 -Test` | `Scripts/build-test-app.sh` | Builds `windows\dist\Vault Test\`, the separate passwordless test app (Debug configuration, id `local.vault.testing`, URL scheme `vault-test`). |
| `prepare-tf2.ps1` | `Scripts/prepare-tf2.sh` | Installs the pinned Node 24.20.0 (SHA-256 checked) into `.build\tf2-runtime\` (`node.exe`, `NODE-LICENSE`), then runs `npm ci` for `Resources\TF2Utility` with that Node only. |
| `package-extensions.ps1 -Destination <folder>` | the packaging step of `build-app.sh` | Writes `<folder>\LoginAssist\` and `<folder>\BrowserBrand\` through `Scripts\package-login-assist.py`. The output is byte for byte what macOS produces. |
| `make-icon.ps1` | `Scripts/make-icon.swift` | Writes `windows\src\Vault.App\Assets\Vault.ico`, `Tray.ico`, `TrayLight.ico` and `TrayDark.ico` from `Resources\AppIcon.icns`. Run it only when the icon changes; the `.ico` files are committed. |
| `get-chrome-for-testing.ps1` | (manual on macOS) | Installs the pinned Chrome for Testing 159.0.8154.112 into `.build\chrome-for-testing\`, checks it, and prints the path of `chrome.exe`. |
| `test.ps1 [-Live] [-NoDotnet]` | `swift test` and `node --test` | Runs every test suite and prints one line per suite. It exits with 1 if any suite failed. |
| `agent-build.ps1` | | The team lead's snapshot and build tool (see `PORTING.md`). |
| `common.ps1`, `info-json.py` | | Helpers that the scripts above use. |

Requirements:
- The .NET SDK at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`.
- Python 3.9 or newer, found in this order:
  1. the `VAULT_PYTHON` variable;
  2. the `py` launcher;
  3. `python.exe` on `PATH`.

  The Microsoft Store `python3` stub is never used.
- Git for Windows. It is optional: outside a git checkout, files are classified as text or binary by git's own rule.
- The `curl.exe` and `tar.exe` that ship in `System32`.

`build.ps1` builds inside the working tree (`bin\`, `obj\`, `.build\`, `windows\dist\`). Only the team lead runs it there. Everyone else first makes a snapshot and runs it inside that copy:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\agent-build.ps1 -Name <name> -Own "<paths>" -PrepareOnly
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:TEMP\vault-snap\<name>\windows\scripts\build.ps1"
```

## Layout of `windows\dist\Vault\`

The macOS bundle `Vault.app/Contents/` maps onto one folder:

```
windows\dist\Vault\                       Vault.app/Contents/
  Vault.exe                               MacOS/Vault                (Vault Test.exe with -Test)
  VaultBrowserBridge.exe                  MacOS/VaultBrowserBridge
  *.dll, *.json, createdump.exe, ...      (the self-contained .NET 10 runtime shared by both programs)
  Info.json                               Info.plist, as JSON (with build-test-app.sh's changes for -Test)
  Resources\                              Resources/
    AppIcon.icns                            AppIcon.icns
    Fonts\                                  Fonts/
    LoginAssist\                            LoginAssist/       (packaged extension)
    BrowserBrand\                           BrowserBrand/      (packaged extension)
    TF2Utility\                             TF2Utility/        (helper sources and node_modules\)
    TF2Runtime\node.exe                     TF2Runtime/node
    TF2Runtime\NODE-LICENSE                 TF2Runtime/NODE-LICENSE
```

- The app finds everything relative to its own folder, `Path.GetDirectoryName(Environment.ProcessPath)`. That folder plays the part of `Bundle.main.bundleURL/Contents`, so `Bundle.main.resourceURL` becomes `<that folder>\Resources`.
- `Info.json` is `Resources/Info.plist` converted key for key by `info-json.py`. Read `CFBundleShortVersionString`, the bundle id and the URL scheme from it instead of hard-coding them.
- The icons are not in `Resources\`. `Vault.ico` and the tray icons are built into the executables: the csproj needs `ApplicationIcon` and `Resource` entries for `Assets\*.ico`.
- To choose the tray icon, read `HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\SystemUsesLightTheme`:
  - `1` (light taskbar): use `TrayLight.ico` (dark glyph).
  - `0`: use `TrayDark.ico` (white glyph).
  - Missing value: use `Tray.ico`, which is the same as `TrayDark.ico`.
  - Watch for theme changes with `WM_SETTINGCHANGE` "ImmersiveColorSet". This matches the macOS template image.
- Not done on Windows yet:
  - Code signing: `build-app.sh` signs with an Apple identity, and there is no Windows certificate.
  - Replacing an installed copy: `build-app.sh` replaces `/Applications/Vault.app`.
- `build.ps1` assembles the new folder next to the old one and swaps it in only when it is complete. If the old folder is in use (Vault is running), the build stops and leaves the old folder as it was. Quit Vault first.
- Both programs are published self-contained, which gives them the same runtime, so the files they share must be identical. There is one exception: `WindowsBase.dll`, `System.Drawing.dll` and `Microsoft.VisualBasic.dll` exist both as small facades in the base runtime pack and as full assemblies in the WindowsDesktop pack. For these, the full WindowsDesktop assembly is kept, as the .NET host does. Any other difference stops the build.

## Line endings: how the build guarantees LF

This repository has no `.gitattributes`, and Git for Windows defaults to `core.autocrlf=true`. A Windows checkout therefore holds every text file with CRLF line endings. Copying such files as they are would change the bytes of the extensions, and so their fingerprints (worker file name and manifest version), and the bytes of the `TF2Utility` sources.

The build never ships working-tree text as it is. `Copy-VaultSourceTree` in `common.ps1` restores the bytes git stores:
- Files that git stores as LF text (`git ls-files --eol`, `i/lf`) get CRLF turned back into LF.
- Binary files are copied unchanged.
- Files git does not know are classified by git's own rule: a NUL byte in the first 8000 bytes, or a CR outside CRLF, means binary.

`package-login-assist.py` itself writes `manifest.json` as UTF-8 with LF on every system. The packaged extensions were checked byte for byte against a git archive of the same commit, which has LF endings like a macOS checkout.

A `.gitattributes` with `* text=auto eol=lf` at the repository root would make every Windows checkout LF and remove the problem at its source. It is recommended, but it belongs to the team lead.

## Tests

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\test.ps1           # .NET and JavaScript
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\test.ps1 -Live     # plus the Chrome tests
```

- **.NET:** `dotnet test` runs each `windows\tests\*\*.csproj`. TRX files go to `.build\test-results\`.
- **JavaScript:** every `Tests\BrowserExtensionTests\*.test.cjs` and `Tests\TF2UtilityTests\*.test.cjs` runs with the private `.build\tf2-runtime\node.exe`, each file as its own suite.
- **`-Live`:** runs `chrome-smoke.cjs` and `brand-chrome-smoke.cjs` against Chrome for Testing. Each browser gets a temporary profile, and the tests close every browser they start. `test.ps1` also ends any Chrome for Testing process from `.build\chrome-for-testing` that is still running.
  - `signup-chrome-smoke.cjs` and `password-chrome-smoke.cjs` are reported as SKIP. They need the compiled `VaultBrowserBridge` native messaging host and a Unix socket.
  - `brand-chrome-smoke.cjs` fails on Windows at "reopen 1: the session cookie from launch 1 is still sent". On macOS, a normal quit (SIGINT) keeps session cookies for `--restore-last-session`. On Windows, Chrome keeps the tabs after a normal close (WM_CLOSE) but drops session cookies. This is a real product difference for the account browser, not a test problem.
- The tests that run `Scripts\package-login-assist.py` (`package.test.cjs` and the Chrome tests) take the Python from `VAULT_PYTHON`, which `test.ps1` sets. On macOS they run `python3`.

To run one suite by hand:

```powershell
$env:VAULT_PYTHON = 'C:\path\to\python.exe'
.build\tf2-runtime\node.exe --test Tests\TF2UtilityTests\worker.test.cjs
$env:VAULT_TEST_CHROME = (powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\get-chrome-for-testing.ps1 | Select-Object -Last 1)
.build\tf2-runtime\node.exe Tests\BrowserExtensionTests\chrome-smoke.cjs
```
