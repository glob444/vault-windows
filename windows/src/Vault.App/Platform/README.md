# Platform: the Windows services of the app

Everything the Swift app asks macOS for that is not drawing a screen: Windows Hello, the tray icon, one
running copy, start with Windows, sleep and lock events, the clipboard, other programs' windows, the
web view, File Explorer and the browser. Namespace `Vault.App.Platform`. Nothing here needs
administrator rights. Tests are in `windows\tests\Vault.App.Tests\Platform\`.

Contents: 1 the survey (Swift call -> Windows API) · 2 what was not built · 3 how the app wires it up ·
4 the types · 5 what is weaker or different on Windows · 6 manual check list · 7 switches for tests.

## 1. Survey: every macOS call in `Sources\VaultApp` and its counterpart

"Platform" in the right column means a type of this folder. Calls that draw a screen or belong to
another work package are listed too, with where they go, so that nothing is left without an answer.

### App, bundle, process

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `Bundle.main.bundleIdentifier` | AppLaunch, CargoGrantService, DisposableTestVault, TestVaultStorage, VaultApp, VaultModel | `AppInfo.Current.BundleIdentifier`, `.IsTestApp` |
| `Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString")` | SettingsView | `AppInfo.Current.ShortVersion` (`.BuildVersion`, `.InfoString(key)`, `.InfoValue(key)`) |
| `Bundle.main.object(forInfoDictionaryKey: "CFBundleURLTypes")` | AppLaunch | `AppInfo.Current.UrlScheme`, `.MainWindowUrl` |
| `Bundle.main.resourceURL` | AccountBrowserService, BackpackUtilityService, CargoGrantService | `AppInfo.Current.ResourcesFolder`, `.Resource("a", "b")` |
| `Bundle.main.executableURL` (sibling `VaultBrowserBridge`) | AccountBrowserService | `AppInfo.Current.Helper("VaultBrowserBridge")`, `.ExecutableFolder` |
| `Bundle.main.bundleURL` | AppLaunch | Not needed: a second start reaches the first through `SingleInstance` |
| `Bundle(url:)?.executableURL` of a chosen browser | AccountBrowserService | The chosen `.exe` itself (services package) |
| `ProcessInfo.processInfo.systemUptime` | BrowserAutofillOverlay, BrowserReceiptOverlay | `MonotonicClock.UptimeSeconds` |
| `ContinuousClock` (idle time, age of a copied secret) | VaultSecurity | `MonotonicClock.ContinuousSeconds` |
| `ProcessInfo.processInfo.environment`, `.arguments` | BrowserReceiptOverlay, VaultModel, DisposableTestVault | `Environment.GetEnvironmentVariable`, `Environment.GetCommandLineArgs` (.NET) |
| `UserDefaults.standard` | AccountBrowserService, SettingsView, VaultModel | Kernel class `UserDefaults` (PORTING.md) |
| `SecItemAdd`, `SecItemCopyMatching`, `SecItemDelete`, `kSec…` | TestVaultStorage | Kernel: Windows Credential Manager (PORTING.md) |
| `FileManager.default.*` (create, remove, attributes, home, temporary) | several | `System.IO` (.NET) |
| `FileManager.default.mountedVolumeURLs` (external drives) | VaultModel | Model package (`Model\VaultModel.Export.cs`) |
| `Timer.scheduledTimer` | BrowserReceiptOverlay, VaultModel | `DispatcherTimer` (WPF); the overlay's half-second timer is replaced by `WindowTracker` |
| `NotificationCenter.default.addObserver` / `.publisher` | SettingsView, VaultModel, ZoomableImageViewer | .NET events, see the rows of the notifications themselves |

### Starting, one copy, coming to the front, quitting

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `SingleInstance.handOffIfAlreadyRunning()`: `NSRunningApplication.current`, `.runningApplications(withBundleIdentifier:)`, `launchDate`, `exit(0)` | AppLaunch | `SingleInstance.HandOffIfAlreadyRunning(app, out instance)` |
| `NSWorkspace.shared.openApplication(at:configuration:)` (reopen the running copy) | AppLaunch | `SingleInstance.NotifyPrimary(timeout)` in the later copy |
| `applicationShouldHandleReopen` | AppLaunch | `SingleInstance.Listen(dispatcher)` + `ActivationRequested` |
| `NSWorkspace.shared.open([vault://main], withApplicationAt:)`, `handlesExternalEvents(matching: ["main"])` | AppLaunch, VaultApp | Inside one process: call the window code directly. From outside: `UrlSchemeRegistration`, `UrlSchemeRegistration.IsMainWindowRequest(args, scheme)` |
| `applicationDidFinishLaunching` | AppLaunch | `Application.Startup` (WPF) |
| `NSApp.isHidden`, `NSApp.unhide`, `deminiaturize`, `makeKeyAndOrderFront`, `NSApp.activate(ignoringOtherApps: true)` | AppLaunch, ConfirmationsView, CustomerLedgerModel, VaultModel, Views | `WindowActivation.BringToFront(window)`; without a window `WindowActivation.ActivateApp()` |
| `NSApp.terminate(nil)` | Views | `Application.Current.Shutdown()` (WPF) |
| `NSApplication.willTerminateNotification` | VaultModel | `Application.Exit` (WPF) and `SessionEvents.SessionEnding` (sign-out, shutdown) |
| `NSApplication.didBecomeActiveNotification` | SettingsView | `Application.Activated` (WPF) |
| `NSWindow.willCloseNotification` | VaultModel | `Window.Closed` (WPF) |
| `NSApplication.shared.setActivationPolicy(.regular / .accessory)` (Dock) | VaultModel | Model package (`Model\VaultModel.MainWindow.cs`): a window's taskbar button |
| `NSApplication.shared.appearance`, `NSAppearance(named:)` | VaultModel | Design kit (`AppTheme`) |
| `NSApplicationDelegateAdaptor`, `WindowGroup`, `Settings { }`, `openWindow` | VaultApp, Views, DesignKit, … | WPF windows (screens) |
| `SMAppService.mainApp.status` / `.register()` / `.unregister()` | SettingsView | `LaunchAtLogin.Status` / `.Register()` / `.Unregister()` |
| `SMAppService.openSystemSettingsLoginItems()` | SettingsView | `Shell.OpenStartupAppsSettingsAsync()` |
| `DistributedNotificationCenter.default().addObserver(forName: "local.vault.debug.…")` | VaultModel | `LocalNotificationCenter.AddObserver`; a script posts with `LocalNotificationCenter.PostAsync` or writes to the pipe |

### Menu bar

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `MenuBarExtra("Vault", systemImage: "lock.shield") { PopoverView() }.menuBarExtraStyle(.window)` | VaultApp | `TrayIcon` with `PopupContent` (+ `ContextMenu`, a Windows addition) |

### Touch ID

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `LAContext().evaluatePolicy(.deviceOwnerAuthentication, localizedReason:)` async | VaultSecurity | `await presence.AuthenticateAsync(reason, owner)` (true, or throws `UserPresenceError`) |
| the same with a reply block | VaultModel | `await presence.VerifyAsync(reason, owner)` -> `UserPresenceResult` |
| `LAError.userCancel` / `.appCancel` / `.systemCancel` | VaultModel | `UserPresenceStatus.Cancelled` (`result.IsCancellation`) |
| other `LAError` values, `error.localizedDescription` | VaultModel | `NotAvailable`, `Failed`, `Lockout`; `result.Message` |

### Sleep, display, session, user activity

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `NSWorkspace.shared.notificationCenter.addObserver` for `willSleepNotification` | VaultSecurity | `SessionEvents.Suspending` |
| … `screensDidSleepNotification` | VaultSecurity | `SessionEvents.DisplayOff` |
| … `sessionDidResignActiveNotification` | VaultSecurity | `SessionEvents.SessionSwitchedAway` |
| all three together ("lock on sleep") | VaultSecurity | `SessionEvents.LockRequested` (also raised for `SessionLocked`, Win+L) |
| `NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .leftMouseDown, …, .mouseMoved, .leftMouseDragged])` | VaultSecurity | `AppActivityMonitor.Activity` |

### Clipboard and paste

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `NSPasteboard.general` | VaultModel, VaultSecurity, BrowserReceiptOverlay, PasteAttachments, CustomerLedgerModel | `SystemPasteboard` (one for the app), as `IPasteboard` |
| `clearContents()` + `setString(_:forType: .string)` | VaultModel, BrowserReceiptOverlay | `IPasteboard.SetString(text)` (returns the change count) |
| `changeCount` | VaultModel, VaultSecurity | `IPasteboard.ChangeCount` |
| `changeCount == owned` then `clearContents()` | VaultSecurity | `IPasteboard.ClearIfUnchanged(count)` |
| `clearContents()` alone | VaultSecurity | `IPasteboard.ClearContents()` |
| `readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true])` | PasteAttachments | `IPasteboard.ReadFilePaths()` |
| `string(forType: .string)` | PasteAttachments | `IPasteboard.ReadString()` |
| `data(forType: .png)`, `.tiff`, `NSImage(pasteboard:)`, `NSBitmapImageRep(data:)`, `representation(using: .png)` | PasteAttachments | `IPasteboard.ReadImageAsPng()` |
| `PastedAttachment.read(from:now:)` | PasteAttachments | `PastedAttachment.Read(pasteboard, now)` |
| `NSEvent.addLocalMonitorForEvents(matching: .keyDown)`, `CatcherView.isPaste` | PasteAttachments | `PreviewKeyDown` of the window (WPF) + `PasteShortcut.IsPaste(e)` |
| `NSPasteboard(name:)` (tests) | Tests | `MemoryPasteboard` |

### Other programs' windows, overlays, screens

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `NSWorkspace.shared.frontmostApplication` | AccountBrowserService, BrowserReceiptOverlay | `ExternalWindows.ForegroundProcessId()`, `.Foreground()`, `.IsThisAppInForeground()`; as an event `ForegroundWatcher.Changed` |
| `CGWindowListCopyWindowInfo`, `kCGWindowOwnerPID`, `kCGWindowLayer`, `kCGWindowBounds` | BrowserReceiptOverlay | `ExternalWindows.TopLevel(pid)`, `ExternalWindow` |
| `hostWindow(windows:filePanels:)`, `browserFrame(pid:)` | BrowserReceiptOverlay | `ExternalWindows.HostWindow(...)` |
| `NSRunningApplication(processIdentifier:)?.bundleIdentifier == "com.apple.appkit.xpc.openAndSavePanelService"` | BrowserReceiptOverlay | Not needed: a Windows dialog disables its owner window (`ExternalWindow.IsEnabled`, `.IsDialog`) |
| `placement(browser:visible:size:)` | BrowserReceiptOverlay | `OverlayPlacement.BottomRight(host, workArea, size, scale)` |
| half-second `Timer` re-reading the browser frame | BrowserReceiptOverlay | `WindowTracker` (`Changed`, `Destroyed`, `State`) |
| `NSPanel(styleMask: [.borderless, .nonactivatingPanel])`, `level = .floating`, `collectionBehavior`, `isFloatingPanel`, `hidesOnDeactivate = false`, `backgroundColor = .clear`, `isOpaque`, `hasShadow`, `isReleasedWhenClosed`, `canBecomeKey == false` | BrowserReceiptOverlay (also used by BrowserAutofillOverlay) | `OverlayPanel` |
| `setFrame(_:display:)`, `setContentSize`, `orderFrontRegardless()`, `orderOut(nil)` | BrowserReceiptOverlay | `OverlayPanel.ShowAt(rect)`, `.HidePanel()` |
| `NSHostingController`, `NSViewController` | BrowserReceiptOverlay | `Window.Content` (WPF) |
| `NSScreen.screens`, `NSScreen.main?.visibleFrame` | BrowserReceiptOverlay, ZoomableImageViewer | `Displays.All()`, `.ForWindow(window)`, `.ForRect(rect)`, `.Primary()`; `DisplayInfo.WorkArea` |
| `window.setFrame`, `window.animator().setFrame`, `NSAnimationContext.runAnimationGroup` | VaultModel | `Window.Left/Top/Width/Height` and animation (WPF); in pixels `ScreenUnits.BoundsOf(window)`, `ScreenUnits.Move(window, point)` |
| `WindowAccessor` (`NSViewRepresentable` handing over the `NSWindow`) | Views | `Window.GetWindow(element)` (WPF) |
| `NSApp.mainWindow`, `NSApp.orderedWindows` | ZoomableImageViewer | `Application.Current.MainWindow`, `.Windows` (WPF) |
| `NSPanel`, `NSScrollView`, `NSClipView`, `NSImageView`, magnify notifications | ZoomableImageViewer | Screens (WPF) |

### Web view

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `WKWebView`, `WKWebViewConfiguration`, `websiteDataStore = .nonPersistent()`, `allowsContentJavaScript = false`, `javaScriptCanOpenWindowsAutomatically = false`, `drawsBackground = false` | ConfirmationDetailView | `WebContentView` |
| `WKContentRuleListStore…compileContentRuleList` (block every address with a scheme) | ConfirmationDetailView | built into `WebContentView` |
| `loadHTMLString(html, baseURL: nil)`, `loadHTMLString("", …)` on dismantle | ConfirmationDetailView | `WebContentView.Html` (null or empty takes the engine down) |
| `WKNavigationDelegate`: `didFinish`, `didFail`, `didFailProvisionalNavigation`, `webViewWebContentProcessDidTerminate`, `decidePolicyFor` | ConfirmationDetailView | `WebContentView.Ready`, `.Failed`, `.State`; navigation is refused inside the view |

### File Explorer, browser, files

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `NSWorkspace.shared.open(url)` with an https Steam profile | CustomerLedgerViews | `Shell.OpenInDefaultBrowserAsync(uri)` |
| `NSWorkspace.shared.open(folderURL)` | AccountFolders, AccountBrowserService | `Shell.OpenFolderAsync(path)` |
| `NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath:)` | VaultRecoverySheet | `Shell.OpenFolderAsync(path)` |
| `NSWorkspace.shared.activateFileViewerSelecting([url])` | Sheets | `Shell.RevealInFileExplorerAsync(path)` |
| `NSWorkspace.shared.urlForApplication(withBundleIdentifier:)` | AccountBrowserService | `Shell.FindApplication("chrome.exe")` |
| `FSEventStreamCreate` … (`FolderWatcher`) | AccountFolders | `FolderWatcher.Create(path, onChange)` |
| `NSOpenPanel`, `NSSavePanel` | AccountBrowserService, CustomerLedgerModel, Sheets, SidebarDrag, SteamGuardSetupView, VaultModel, VaultRecoverySheet | `Microsoft.Win32.OpenFileDialog`, `OpenFolderDialog`, `SaveFileDialog` (screens) |
| `NSAlert` | BrowserMenu | Design kit dialog (screens) |
| `NSItemProvider`, `.onDrop`, `.onDrag`, `UTType` | SidebarDrag, VaultModel, Sheets, MainWindow, Views | WPF drag and drop (`DataFormats.FileDrop`) (screens) |

### Drawing and input that stay in the screens

| Swift call | File | Windows counterpart |
| --- | --- | --- |
| `NSImage(data:)`, `NSImage(systemSymbolName:)`, `NSColor` | AccountEditor, CustomerLedgerViews, SidebarDrag, BrowserLinkButton, Sheets | `BitmapImage`, design kit icons, `Color` (WPF) |
| `NSButton`, `otherMouseDown/Up`, `NSMenu`, `NSMenuItem` | BrowserLinkButton | Button with `MouseDown` (middle button) and `ContextMenu` (WPF) |
| `NSApp.currentEvent?.modifierFlags.contains(.command / .option)` | Views | `Keyboard.Modifiers` (Ctrl / Alt) (WPF) |
| `NSCursor.closedHand.push()`, `NSCursor.pop()` | ZoomableImageViewer | `FrameworkElement.Cursor` (WPF) |
| `.keyboardShortcut`, `.help` | many | `KeyBinding`, `ToolTip` (WPF) |

## 2. Not built, because the Swift app does not use it

- **Screen-capture protection** (`NSWindow.sharingType`): never set in `Sources\VaultApp`. No `SetWindowDisplayAffinity`.
- **Click-through windows** (`ignoresMouseEvents`): never set. `OverlayPanel` does not pass clicks through.
- **Web view content height**: the Swift view is sized by its container, never by its content.
- **Proxy for the web view**: the Swift view loads no network resource at all, so there is nothing to route.
- **Sounds, haptics, user notifications, accessibility permission, IOKit**: not used.

## 3. How the app wires it up

```csharp
// First lines of Main / Application.OnStartup, on the thread that runs the app:
var app = AppInfo.Current;
if (SingleInstance.HandOffIfAlreadyRunning(app, out var instance) is { } exitCode) { Shutdown(exitCode); return; }
WebContentView.RemoveLeftoverFiles();                    // folders of a copy that crashed

var pasteboard = new SystemPasteboard();
var sessions = new SessionEvents();
var activity = new AppActivityMonitor();
var tray = new TrayIcon(app.Name) { PopupContent = new PopoverView(model) };
IUserPresence presence = new WindowsUserPresence();

instance?.Listen(Dispatcher);
if (instance is not null) instance.ActivationRequested += (_, _) => ShowMainWindow();   // applicationShouldHandleReopen
sessions.LockRequested += (_, _) => { if (model.Preferences.LockOnSleep) model.Lock(); };
sessions.SessionEnding += (_, _) => model.FlushAllHistory();
activity.Activity += (_, _) => security.Activity();

// Application.OnExit, in this order:
tray.Dispose(); activity.Dispose(); sessions.Dispose(); pasteboard.Dispose(); instance?.Dispose();
```

Every object above is created and disposed on the user-interface thread and raises its events there.

## 4. The types

### AppInfo (`Bundle.main`)

```csharp
var version = AppInfo.Current.ShortVersion ?? "0.1.0";
var kit = AppInfo.Current.Resource("Utilities", "backpack");
```

- Reads `Info.json` next to `Vault.exe` once. A missing or broken file gives null values, as `Bundle.main`
  does outside an app bundle; nothing throws.
- `AppInfo.Load(folder)` reads another folder (tests). `Name` falls back to "Vault".
- `TestBundleIdentifier` = "local.vault.testing"; `IsTestApp` compares with it.

### Shell (`NSWorkspace`)

```csharp
if (!await Shell.OpenInDefaultBrowserAsync(profileUrl)) Status("No browser could open the link.");
_ = await Shell.RevealInFileExplorerAsync(exportedFile);
```

- No call throws, shows a message box or blocks: the work runs on a background thread and the task
  says whether Windows accepted it.
- `OpenInDefaultBrowserAsync` accepts only an absolute `https` address with a host
  (`Shell.IsWebAddress`). `http`, `file`, `javascript` and custom schemes are refused, so a stored value
  can never start a program. The Swift app opens only https Steam profiles.
- `OpenFolderAsync` opens only an existing folder, never a file. `RevealInFileExplorerAsync` selects
  an existing file or folder in its parent.
- `FindApplication("chrome.exe")` reads `App Paths` (current user, then all users); null when not
  registered or the file is gone.
- Limit: "accepted" means Windows started the handler, not that a window appeared.

### LaunchAtLogin (`SMAppService.mainApp`)

```csharp
var login = new LaunchAtLogin(AppInfo.Current);
if (wanted) login.Register(); else login.Unregister();      // throws LaunchAtLoginException
label.Text = LaunchAtLogin.Describe(login.Status);
```

- `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value "Vault" (or "Vault Test"), the quoted
  path of the running executable. `Status` is a `LaunchAtLoginStatus`: `Enabled`, `NotRegistered`, `RequiresApproval` (the user
  switched it off in Settings > Apps > Startup or Task Manager; only the user can switch it on again;
  the button "Login Items…" becomes `Shell.OpenStartupAppsSettingsAsync()`), `NotFound` (path unknown).
- An entry for another path (Vault was moved) counts as not registered; registering rewrites it.
- `new LaunchAtLogin(root, valueName, executablePath)` runs the same logic under any key (tests).
- Different from the Mac: Windows starts the app at sign-in with a delay of its own choosing, and
  shows no "added a login item" notification.

### UrlSchemeRegistration (`CFBundleURLTypes`)

```csharp
var scheme = new UrlSchemeRegistration(AppInfo.Current);
if (!scheme.IsRegistered) _ = scheme.Register();
if (UrlSchemeRegistration.IsMainWindowRequest(args, AppInfo.Current.UrlScheme)) ShowMainWindow();
```

- Writes `HKCU\Software\Classes\<scheme>` so that `vault://main` starts `Vault.exe "vault://main"`,
  which hands over to the running copy like any second start. macOS registers the scheme of an
  installed app by itself; on Windows registering is the app's choice. The app does not depend on it.
- `Register`/`Unregister` return false instead of throwing; `Unregister` removes only an entry that
  points at this executable.

### SingleInstance and WindowActivation

```csharp
if (SingleInstance.HandOffIfAlreadyRunning(AppInfo.Current, out var instance) is { } code) return code;
instance?.Listen(Dispatcher.CurrentDispatcher);
instance!.ActivationRequested += (_, _) => WindowActivation.BringToFront(mainWindow);
```

- One copy per Windows user and per bundle identifier (Vault and Vault Test are separate), across all
  sessions of that user. The marker is a named mutex the first copy holds; Windows gives it to exactly
  one taker and takes it back when the process ends in any way, so two copies started together never
  both stay, and never both quit.
- A later copy sets an event, lets the first copy take the foreground, waits up to 5 s
  (`DefaultHandOffTimeout`) for its acknowledgement and returns exit code 0 either way.
- `ActivationRequested` is raised on the dispatcher given to `Listen`; a request that came before
  `Listen` is delivered right after it. An exception a handler throws goes to the dispatcher's
  unhandled-exception event like any other; the later copy is still answered and later requests still arrive.
- Without a bundle identifier (no `Info.json`) there is no rule, as in Swift.
- Limits: call `Acquire`/`HandOffIfAlreadyRunning` and `Dispose` on the thread that runs `Main` (a
  mutex belongs to a thread). If the first copy runs elevated, a normal second copy cannot reach it
  and quits quietly. Two later copies started in the same instant may share one acknowledgement; the
  second then waits its 5 s before quitting.
- `WindowActivation.BringToFront(window)` shows, restores and activates. It returns false when Windows
  refused to change the foreground (the user is typing elsewhere); the taskbar button then flashes.
  macOS has `activate(ignoringOtherApps: true)`; Windows has no such override, by design.

### TrayIcon (`MenuBarExtra`)

```csharp
var tray = new TrayIcon("Vault") { PopupContent = popover, ContextMenu = menu };
tray.PopupOpened += (_, _) => popoverModel.Refresh();
await presence.VerifyAsync("unlock Vault", tray.PopupWindow);   // the panel stays open under the prompt
```

- Left click or Enter/Space on the icon opens the panel next to the icon; a second click, Escape,
  or using any other window closes it. Right click or the menu key opens `ContextMenu` (a Windows
  convention the Mac app does not have).
- The icon is added again when File Explorer restarts (`TaskbarCreated`), follows the light or dark
  taskbar (`Tray.ico`, `TrayDark.ico`, `TrayLight.ico`), and is removed on `Dispose`, on normal process
  exit and on an unhandled exception.
- The panel is placed by `TrayPlacement.Place` (pure arithmetic): beside the icon, away from the
  taskbar, inside the work area, for a taskbar on any edge, auto-hide, the overflow panel, any scaling
  and any monitor. `TrayPlacement.Margin` is 8 units; `TrayPlacement.EdgeOf` tells the `TaskbarEdge`
  (`Bottom`, `Top`, `Left`, `Right`) and `TrayPlacement.IconFileFor` the icon file for the theme.
- Limits: when the process is killed, the icon stays until the pointer passes over it (Windows
  behaviour). Windows decides whether a new icon is shown on the taskbar or in the overflow panel;
  an app cannot pin itself. `PopupContent` may not hold a `WebContentView` (the panel is a transparent
  window). `ToolTip` is cut at 127 characters.

### SessionEvents and MonotonicClock

```csharp
sessions.LockRequested += (_, trigger) => { if (preferences.LockOnSleep) model.Lock(); };
var idle = MonotonicClock.ContinuousSeconds - lastActivity;
```

- `Suspending`/`Resumed` (sleep, hibernate), `DisplayOff`/`DisplayOn`, `SessionSwitchedAway`/`Back`
  (fast user switching, remote session disconnected), `SessionLocked`/`Unlocked`, `SessionEnding`
  (`SessionEndingInfo`: sign-out, critical, restart of the app) and `SessionEndCancelled`.
- `LockRequested(LockTrigger)` is raised with `Suspending`, `DisplayOff`, `SessionSwitchedAway` and
  `SessionLocked`. The first three are the three notifications of VaultSecurity.swift; `SessionLocked`
  (Win+L) is added because on Windows locking does not switch the display off at once.
- Handlers run inside the Windows message, so a lock has finished before the PC sleeps (about 2 s are
  allowed; about 5 s for `SessionEnding`). Repeated notifications are folded: one event per real change.
- `MonotonicClock.ContinuousSeconds` counts time asleep (Swift `ContinuousClock`); `UptimeSeconds`
  does not (`systemUptime`). Neither follows changes of the wall clock.
- Limit: with Modern Standby a PC may go dark without a classic suspend; `DisplayOff` still comes.

### User presence (`LAContext`)

```csharp
var result = await presence.VerifyAsync("unlock Vault", owner);
if (result.IsSuccess) Open(); else if (!result.IsCancellation) Status(result.Message);

try { _ = await presence.AuthenticateAsync("reveal the Steam Guard secret"); }   // Swift shape
catch (UserPresenceError error) when (error.IsCancellation) { }
```

- `IUserPresence`: `VerifyAsync(reason, owner, cancellationToken)` and `GetMethodAsync()`, which
  returns a `UserPresenceMethod` (`WindowsHello` or `WindowsAccount`: which prompt would show now). `WindowsUserPresence` is the real
  one; `FixedUserPresence.Allow()` / `.Deny(status)` / `new FixedUserPresence(reason => …)` are for
  tests and previews and record `Reasons`.
- `reason` is the Swift `localizedReason` unchanged. The prompt reads "Vault is trying to unlock Vault."
  (`UserPresenceExtensions.PromptMessage`).
- The result is exactly one of `Success`, `Cancelled`, `NotAvailable`, `Failed`, `Lockout`, with the
  sentence to show in `Message`. Nothing throws for an outcome. Nothing blocks the user-interface
  thread; a call from another thread is moved to it. One prompt at a time: a second request waits.
- Cancelling the token returns `Cancelled` at once; Windows offers no way to close its prompt, so it
  stays until the user closes it and its answer is dropped.
- The buffer the account dialog returns holds the password. It lives in `SafeCoTaskMemSecret`, is
  given only to Windows for checking, and is overwritten with zeros before it is freed, on every path.
  Vault never unpacks it, logs it or copies it.

**What Windows shows, by account configuration.** First choice is Windows Hello
(`UserConsentVerifier` for the owner window). When Hello cannot run, the Windows Security dialog for
the signed-in account is shown (`CredUIPromptForWindowsCredentials`, current user only) and Windows
itself checks what was entered (`LsaLogonUser`); Vault also checks that the verified account is the
one it runs in.

| Configuration | What the user sees | Result |
| --- | --- | --- |
| Windows Hello set up (PIN, fingerprint or face), local or Microsoft or work account | Windows Hello prompt "Making sure it's you" with Vault's sentence | `Success`; `Cancelled` on Esc/Cancel; `Lockout` after too many tries |
| Hello sensor busy | The same prompt; the PIN is offered | as above |
| No Hello, local account with a password | Windows Security dialog asking for the password | `Success`. A wrong password shows the dialog again with Windows' own error, three times in all, then `Failed` "The password or PIN is incorrect." |
| No Hello, Microsoft account with a password | The same dialog | `Success`; offline, Windows checks against the sign-in it has cached |
| No Hello, domain or Entra account | The same dialog | `Success` when the domain can be reached or the sign-in is cached |
| Hello disabled by policy, or no sensor and no PIN | The same dialog | as the three rows above |
| Local account without a password and without Hello | The dialog; any answer fails | `NotAvailable`, with the advice to set up a PIN or password. This PC cannot unlock Vault with user presence until then (the Mac says "passcode not set" in the same situation) |
| Account locked out by policy | Dialog, then the message | `Lockout` |
| Sign-in hours, disabled account, expired password | Dialog, then Windows' own sentence for it | `Failed` |
| Account that may not sign in at the console (remote-only) | Dialog | Checked as a network sign-in: `Success` or as above |
| Credentials of another account verified | Dialog | `Failed` "That is not the Windows account Vault is running in." |
| Hello or the dialog cannot be shown at all | Nothing, or Windows' error | `Failed` with Windows' sentence |

Limits and things to know: every wrong password in the account dialog is a failed sign-in for
Windows (it counts towards the account lockout policy and is written to the Security log). In a
Remote Desktop session Hello is usually not offered and the account dialog is used. The prompts
themselves cannot be driven by a test; everything up to and after the two system calls is tested, and
`LsaLogonUser` is tested for real with an account that does not exist. Microsoft, domain and Entra
accounts without Hello were not run on a real PC: see the manual check list.

### Clipboard: IPasteboard, SystemPasteboard, MemoryPasteboard, PastedAttachment, PasteShortcut

```csharp
if (pasteboard.SetString(code) is { } count) security.Copied(count);        // null: clipboard busy, nothing copied
if (pasteboard.ClearIfUnchanged(owned) == PasteboardClearResult.Busy) { /* try again on the next tick */ }
var items = PastedAttachment.Read(pasteboard);                               // files, or one PNG, or nothing
```

- No member throws for a state of the clipboard. When another program holds the clipboard open, a
  call tries 10 times 5 ms apart (under 50 ms) and then reports failure: `SetString` null,
  `ClearContents` false, `ClearIfUnchanged` `Busy`, reads empty.
- `SetString` marks the text with `ExcludeClipboardContentFromMonitorProcessing`,
  `CanIncludeInClipboardHistory = 0` and `CanUploadToCloudClipboard = 0`: it stays out of the Win+V
  history and off the user's other devices. If a marker cannot be set, the text is not put on the
  clipboard at all.
- `ChangeCount` is `GetClipboardSequenceNumber`; only equality means anything. `ClearIfUnchanged`
  compares again while it holds the clipboard, so a copy made by the user in between is never erased.
- `ReadImageAsPng` follows `pngData(_:)`: PNG data that decodes is returned byte for byte (formats
  "PNG" and "image/png"); otherwise the first of the offered formats that decodes (`CF_DIBV5`,
  `CF_DIB`, `CF_TIFF`) is written as PNG. Transparency of 32-bit bitmaps is kept when it is declared
  or premultiplied; a screenshot from Print Screen (fourth byte unused) stays opaque.
- Size limits: the Swift code sets none, and neither does this. A bitmap wider or higher than 65 535
  pixels, an uncompressed bitmap whose pixels are not all there, and a run-length bitmap of more than
  64 million pixels are refused, so that a few bytes cannot make Windows reserve gigabytes.
- `PastedAttachment.Read`: files win over text (File Explorer offers the name as text too); folders,
  links and unreadable files are skipped; text is never taken; a picture is named
  "Pasted image yyyy-MM-dd at HH.mm.ss.png" in local time.
- `PasteShortcut.IsPaste`: Ctrl+V with no other modifier, and Shift+Insert (Windows addition).
- `SystemPasteboard`: create one on the user-interface thread, dispose on exit; calls from other
  threads are carried out on that thread. What was copied stays after Vault quits, as on the Mac.
- `MemoryPasteboard`: for tests and previews; `SetData(bytes, format)` with a `PasteboardImageFormat`
  (`Png`, `Tiff`, `DibV5`, `Dib`), `WriteFiles(paths)`, `IsBusy`.

### Other programs' windows: ExternalWindows, WindowTracker, ForegroundWatcher, OverlayPanel, OverlayPlacement

```csharp
var host = ExternalWindows.HostWindow(browserProcessId);            // null: hide the overlay
using var tracker = new WindowTracker(host.Handle);
tracker.Changed += (_, _) => Place(tracker.State);
var display = Displays.ForRect(host.Bounds);
if (OverlayPlacement.BottomRight(host.Bounds, display.WorkArea, size, display.Scale) is { } rect) panel.ShowAt(rect);
else panel.HidePanel();
```

- Only geometry and state of a window are read (frame without the invisible resize border, shown,
  minimised, cloaked, enabled, topmost, class, owner). Never its title or content; nothing runs inside
  the other program.
- `HostWindow` is `hostWindow(windows:filePanels:)`: the frontmost window of the process that is on the
  screen, at the normal level and at least 360 by 240 units; none while that window is a dialog or is
  disabled by a dialog of its own.
- `WindowTracker` gets every change from Windows as it happens (`SetWinEventHook`, out of context): move,
  resize, show, hide, minimise, cloak, enable, foreground, destroy. Nothing is polled. `State` is a
  `TrackedWindowState` (`Bounds`, `IsVisible`, `IsMinimized`, `IsCloaked`, `IsEnabled`, `IsForeground`,
  `IsDestroyed`, `IsOnScreen`). `Changed` and
  `Destroyed` come on the user-interface thread, and `Changed` only when `State` really differs from
  the last one. Dispose it on that thread.
- `ForegroundWatcher.Changed`: another window became the one in use.
- `OverlayPanel`: borderless, transparent, above normal windows, never activated, no taskbar button,
  not in Alt+Tab. `ShowAt(PixelRect)` takes the visible panel in screen pixels and is correct on a
  monitor with another scaling; `ShadowRoom` reserves transparent room for a drawn shadow.
- Limits: the panel is above all normal windows while shown; hiding it when another program comes to
  the front is the caller's job (`ForegroundWatcher`). A program that shows its own modal dialog
  without disabling its main window (rare) is not recognised as "dialog open". Following a window of a
  program that runs elevated was not tried.

### Displays and units: PixelPoint, PixelSize, PixelRect, DisplayInfo, Displays, ScreenUnits

```csharp
var display = Displays.ForWindow(window);
var pixels = ScreenUnits.ToPixels(new Size(280, 120), display.Scale);
```

- Windows of other programs, the tray icon and monitors are measured in screen pixels; WPF in units
  of 1/96 inch. `ScreenUnits` converts with the scale of the monitor concerned (`ScaleOf(visual)`,
  `ScaleOf(handle)`), `BoundsOf(window)` and `Move(window, point)` work in pixels.
- `Displays.All()`, `Primary()`, `ForPoint`, `ForRect`, `ForWindow`; `DisplayInfo` has `Bounds`,
  `WorkArea` (`visibleFrame`), `Scale`, `IsPrimary`. y grows downwards, unlike AppKit.

### WebContentView (`WKWebView`)

```xml
<platform:WebContentView Html="{Binding DetailsHtml}" CornerRadius="10" Ready="OnReady" Failed="OnFailed" />
```

```csharp
if (view.State is WebContentState.Failed or WebContentState.RuntimeMissing) message.Text = view.FailureMessage;
```

- Shows one HTML document given as a string, up to any size (4.5 MB is tested). `State`: `Empty`,
  `Loading`, `Ready`, `Failed`, `RuntimeMissing`; events `Ready`, `Failed` (also for a missing
  runtime), `StateChanged`. `Reload()` starts again after a failure.
- The Swift restrictions, all enforced: scripts off; no windows opened; a private profile that is
  deleted afterwards; every request for an address with a scheme refused; every navigation other than
  the document itself refused. In addition downloads, permissions, external programs, sign-in and
  certificate prompts, developer tools, zoom, autofill and drag-and-drop of files are off, and the
  context menu holds only Copy and Select all.
- **Nothing leaves the view. Two barriers, each tested alone against a local server that counts
  connections.** (1) The view answers every request itself and cancels every navigation. (2) The engine
  is started so that it cannot connect anywhere: all traffic is sent to a local port that only resets
  connections, name lookup is switched off, background services are off. The second barrier exists
  because WebView2 opens a bare connection for a frame or a clicked link before the first barrier is
  asked; measured, and covered by a test.
- The profile is in `%TEMP%\<app name>\WebView\<process>-…`, opened in-private, and deleted when the
  last view closes. `WebContentView.RemoveLeftoverFiles()` at start removes folders of copies that
  crashed (never those of a running copy).
- Fallback: without the Microsoft Edge WebView2 Runtime the view stays empty, `State` is
  `RuntimeMissing` and `FailureMessage` is `RuntimeMissingMessage`; when the engine fails or its
  process dies, `Failed` and `FailedMessage`. The view draws no message itself; the screen shows
  `FailureMessage` (`FailureDetail` has the technical reason for a diagnostic). `IsRuntimeAvailable`,
  `RuntimeVersion` and `RuntimeInstallerAddress` are there for a "get the runtime" link.
- Limits: the engine draws in a window of its own, so WPF content cannot be drawn over the view, and
  the view cannot be faded or clipped by WPF; `CornerRadius` cuts the corners of that window (not
  anti-aliased). It cannot live in the tray panel. One group of engine processes serves all views of
  the app; it runs while a view is open and ends when the last one closes. A person who sets the
  `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` environment variable or a WebView2 policy on their own PC
  can alter the second barrier; the first does not depend on it.

### FolderWatcher (FSEvents)

```csharp
watcher = FolderWatcher.Create(accountsFolder, ScheduleFolderScan);   // null: the folder does not exist
```

- One callback for any change in the folder or below it, on the creating (user-interface) thread. The
  first change is reported at once; while changes continue at most one callback per second
  (`Latency`), and always one after the last change. The callback does not say what changed.
- The watch belongs to the path, as FSEvents does: when the folder or one above it is deleted, moved
  or renamed there is one callback, and watching resumes with one more as soon as the path exists again.
- If Windows loses track of a burst of changes there is one callback, so the caller rescans.
- Limit: Windows removes a watched folder only when the watch lets go, which it does as soon as it is
  told; a program that deletes the folder above it in the same instant may have to try twice (File
  Explorer does). Network folders report changes only as well as the server does.

### AppActivityMonitor (`NSEvent.addLocalMonitorForEvents`)

```csharp
activity.Activity += (_, _) => security.Activity();
```

- Raised on the user-interface thread for a key press, a mouse button, the wheel and real pointer
  movement in a WPF window of the app; and once a second when Windows saw any input while a window of
  the app (the web view, a system dialog) was in front. Input to other programs never counts.
- A "mouse move" that WPF sends because content changed under a resting pointer does not count.

### LocalNotificationCenter (`DistributedNotificationCenter`)

```csharp
using var center = new LocalNotificationCenter(AppInfo.Current.BundleIdentifier!);
using var hook = center.AddObserver("local.vault.debug.resize", size => Resize(size));
// from a script:  await LocalNotificationCenter.PostAsync("local.vault", "local.vault.debug.resize", "900x640");
```

- Only for the scripted debug hooks (`VAULT_DEBUG_HOOKS=1`). A named pipe
  `\\.\pipe\Vault.Notifications.<channel>` open to the same Windows user only. A notification is a name
  and an optional text, at most 4096 bytes together; a script may also write `name`, a line feed and the
  text straight to the pipe.
- Observers run on the creating thread, in the order the notifications were sent. A notification
  nobody listens for is lost (`PostAsync` returns false), as on the Mac. Malformed or oversized
  messages are dropped without effect.

## 5. What is weaker or different on Windows

- **Coming to the front.** Windows may refuse to give a program the foreground; then the taskbar
  button flashes. A second start of Vault does bring the first copy forward, because the starting
  copy hands its right over.
- **Tray icon.** Windows may put a new icon in the overflow panel; after a kill the icon lingers until
  the pointer passes. There is a right-click menu, which the Mac app does not have.
- **User presence.** Without Hello the fallback is the account password dialog, and wrong answers
  count as failed Windows sign-ins. An account with neither Hello nor a password cannot be verified.
  A prompt cannot be withdrawn by the app once it is on the screen.
- **Lock triggers.** Locking Windows (Win+L) is an extra trigger; macOS has no such notification in
  the Swift app, where locking the screen switches the display off.
- **Clipboard.** Vault's text is excluded from the clipboard history and cloud clipboard (macOS has no
  such history). Another program can hold the clipboard open; then a copy or a clear fails for that
  moment and is reported, never thrown.
- **Overlay over the browser.** Follows the browser through events instead of a half-second timer; a
  file dialog is recognised by the disabled owner window instead of the Mac's helper process.
- **Web view.** Rectangular child window (see limits above); needs the WebView2 runtime, which is part
  of Windows 11 and comes to most Windows 10 PCs with Microsoft Edge, but can be missing.
- **Launch at login.** A registry entry the user can switch off in Windows Settings; no approval
  notification.
- **URL scheme.** Has to be registered by the app; never needed for the app's own work.
- **Folder watching.** See the limit about deleting a folder above a watched one.

## 6. Manual check list (about three minutes)

Run the built app as a normal user.

1. **Hello.** With a PIN or fingerprint set up, lock Vault and click Unlock. The Windows Hello prompt
   appears over Vault's window and reads "Vault is trying to unlock Vault." Verify: Vault opens. Again,
   press Esc: nothing happens and no error is shown.
2. **Account dialog.** In Settings > Accounts > Sign-in options remove the PIN (or use an account
   without Hello). Unlock: the Windows Security dialog shows your account only. Type a wrong password:
   the dialog comes back with Windows' error. Type the right one: Vault opens. Cancel: no error.
3. **Tray.** Left click the icon: the panel opens beside it, inside the screen, and has the keyboard.
   Click the icon again: it closes. Open it, press Esc: closes. Open it, click the desktop: closes.
   Right click: the menu opens and closes on a click elsewhere. Open the panel, start an unlock from
   it: the panel stays open under the prompt.
4. **Taskbar edge and scaling** (Windows 10: drag the taskbar to the left; any Windows: set scaling to
   150 % on one monitor). The panel still sits next to the icon and inside the work area.
5. **Explorer restart.** In Task Manager restart "Windows Explorer": the icon comes back by itself.
   Switch Windows between light and dark mode: the glyph changes colour.
6. **Second start.** With Vault's window minimised or closed to the tray, start Vault again from the
   Start menu: the first copy's window comes to the front and no second icon appears.
7. **Sleep and lock.** With "lock on sleep" on and Vault unlocked: press Win+L and sign in again:
   Vault is locked. Unlock, put the PC to sleep and wake it: locked again.
8. **Clipboard.** Copy a password in Vault, press Win+V: it is not in the history. Wait for the
   clear time: the clipboard is empty. Copy again, then copy something in Notepad: after the clear
   time Notepad's text is still there.
9. **Web view.** Open the details of a confirmation: the page shows with rounded corners; a right
   click offers only Copy and Select all; clicking a link does nothing.
10. **Shell.** "Show in File Explorer" selects the file; "Open folder" opens it; "Open" on a Steam
    profile opens the default browser.
11. **Start with Windows.** Switch it on in Vault's settings: Vault is listed in Settings > Apps >
    Startup. Switch it off there: Vault's settings show that Windows has it switched off.
12. **Exit.** Quit Vault: the tray icon disappears at once and `%TEMP%\Vault\WebView` holds no folder.

## 7. Switches that exist for tests

These are internal, change nothing unless a test sets them, and are listed so that nobody is surprised:

- `WebContentView.UnsafeAllowRequestsForTests`, `.SessionSource`: switch the first barrier off, or
  give a view an engine of its own, to prove each barrier separately.
- `SafeCoTaskMemSecret.ErasedForTests`: observes that a secret buffer is zero before it is freed.
- `TrayIcon.ActivatesWindows`, `.ReopenGuardMilliseconds`: keep the tests from taking the keyboard
  and from depending on click timing.
- `Shell.Launcher`: the tests never start a real browser or File Explorer window.
- `LaunchAtLogin` and `UrlSchemeRegistration` take a registry root; `FolderWatcher.Create` an internal
  latency.
