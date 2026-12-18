# Vault for Windows

The Windows port of Vault: the same authenticator and account notebook, written in C# with WPF (.NET 10).
It keeps the macOS app's storage and export formats, screens and behaviour. The differences are listed below.

| Folder | What it holds |
| --- | --- |
| `src\Vault.Core` | Storage, encryption, Steam clients, proxies, Steam Guard, imports and exports (the port of `Sources/VaultCore` and `Sources/VaultTransport`). |
| `src\Vault.App` | The app: main window, system tray icon and popover, sheets, services (the port of `Sources/VaultApp`). Builds `Vault.exe`. |
| `src\Vault.BrowserBridge` | The native messaging host that connects the Chrome extensions to Vault. Builds `VaultBrowserBridge.exe`. |
| `tests\` | The ported Swift tests plus Windows tests. |
| `scripts\` | Build, test and helper scripts (see `scripts\README.md`). |
| `PORTING.md` | How the port maps macOS to Windows, and the rules it follows. |

## Build and run

You need Windows 11 x64, the .NET 10 SDK at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`, Python 3.9 or newer and Git for Windows.
`scripts\README.md` lists every requirement.

From the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\build.ps1
& "windows\dist\Vault\Vault.exe"
```

`build.ps1` builds a self-contained `windows\dist\Vault\` folder that holds the .NET runtime, the browser bridge, the Chrome extensions, and the TF2 helper with its pinned Node runtime.
You can copy the folder anywhere.
`build.ps1 -Test` builds `windows\dist\Vault Test\`, the separate passwordless test app.

Tests:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\test.ps1          # every suite
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\test.ps1 -Live    # also the Chrome smoke tests
```

## Where Vault keeps things

| macOS | Windows |
| --- | --- |
| `~/Library/Application Support/Vault/` | `%LOCALAPPDATA%\Vault\` (`Vault Test\` for the test app). Backups are in `backups\`, as on the Mac. |
| Keychain item `local.vault` / `master-key` | A generic credential with the same name in Windows Credential Manager. |
| App preferences | `%APPDATA%\Vault\preferences.json` |
| `~/Vault Accounts` | `%USERPROFILE%\Vault Accounts` |
| Touch ID or Mac password | No prompt for now (see below). With prompts switched on: Windows Hello, or the Windows account password when Hello is not set up. |
| Menu bar icon | System tray icon with the same popover. Its right-click menu has Open Vault and Quit Vault. |
| Open at login | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |

The Chrome extensions talk to Vault through `VaultBrowserBridge.exe`.
Vault registers it for Chrome and Chromium under `HKCU\Software\...\NativeMessagingHosts\local.vault.browser`.

## Differences from the Mac app

- **No sign-in prompt for now.** Vault is used as a simple tool, so it doesn't ask for Windows Hello or the Windows password. Opening the main window unlocks the vault, and the actions the Mac guards with Touch ID go ahead at once. Reset and restore still ask you to type RESET or RESTORE. The vault key stays in Windows Credential Manager, so anyone who can use your Windows account can open Vault. To bring the prompts back, set `AsksForWindowsHello` to `true` in `src\Vault.App\Services\VaultSecurity.cs` and rebuild.
- With prompts switched on, each Windows Hello approval is used for one action only. The Mac reuses a Touch ID approval for 10 seconds after unlock.
- The TF2 helper runs with a low-integrity restricted token in a single-process job. Unlike macOS `sandbox-exec`, this does not limit its outgoing network connections.
- Windows Credential Manager has no per-app access list, so any program running as your Windows user can read the master key. This is weaker than the Mac Keychain.
- The store must be on an NTFS drive. Replacing the store is not one atomic step on Windows. If Vault stops in the middle of a save, it repairs the store at the next start.
- Closing an account's Chrome asks Chrome to end its session, so cookies are kept. This takes 3 to 10 seconds.
- Each message between a Chrome extension and Vault takes about 165 ms.
- Customer pictures are not rotated by their EXIF orientation. HEIC and WebP pictures need the Windows codecs for those formats.
- Exit-country flags show as two-letter country codes, because Windows has no flag emoji.
- Cancelling the import of an SDA folder stops the import. On the Mac, the import still finishes.
- Additions on Windows: you can drop files onto the account editor, and the tray icon has a right-click menu.
- A password field shows plain text while it has focus.
- Open at login starts Vault with its window shown. It cannot start hidden yet.

## Not yet verified

- Real Google Chrome stable. The browser flows were tested with Chrome for Testing 159.
- The Cargo folder locations, against a real Windows Cargo install.
- Running as a standard (non-administrator) user, Windows 10, and arm64 PCs.
- Live Steam flows with real accounts: sign-in, confirmations, trade offers and the TF2 helper.
