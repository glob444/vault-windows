# Porting Vault to Windows

Vault is a macOS app written in Swift (`Sources/`, `Tests/`, `Resources/` at the repository root).
This folder holds its Windows port in C#. **The Swift code is the specification.** The port must
behave the same, read and write the same files, and pass the same tests.

Read this whole file before you write any code. Then read `src/Vault.Core/Model/ProxySettings.cs`
and `src/Vault.Core/Model/SteamWebSession.cs` next to their Swift originals: they are the reference
examples for everything below.

## Layout

| Path | Contents |
| --- | --- |
| `src/Vault.Core` | Port of `Sources/VaultCore` and `Sources/VaultTransport`. Namespace `Vault.Core`. No UI. |
| `src/Vault.App` | Port of `Sources/VaultApp`: WPF app `Vault.exe`. Namespace `Vault.App`. |
| `src/Vault.BrowserBridge` | Port of `Sources/VaultBrowserBridge`: `VaultBrowserBridge.exe`. |
| `tests/Vault.Core.Tests` | Port of `Tests/VaultCoreTests` (xUnit). |
| `tests/Vault.App.Tests` | Port of `Tests/VaultAppTests` (xUnit). |
| `../Resources`, `../Tests/BrowserExtensionTests`, `../Tests/TF2UtilityTests`, `../Tests/ProxyFixtures` | Shared with macOS. Change them only so that they work on both systems. |

Inside each project, code lives in one folder per work package (`Kernel`, `Model`, `Storage`, ...).
The kernel (`src/Vault.Core/Kernel`) holds the Swift-compatibility helpers described below. It is
finished: use it, do not copy it, and do not change it. If it lacks something or is wrong, say so in
your report.

One C# file per Swift file, with the same base name (`SteamAuth.swift` becomes `SteamAuth.cs`), and
the same type names, unless a rule below says otherwise. Keep the Swift comments that explain why;
they are part of the design.

## Building and testing

.NET 10 is installed for this user only, so call it by path. Several people work in this checkout
at once. **Never run `dotnet build` or `dotnet test` in the working tree**, and never run a git
command that changes anything (no commit, add, stash, checkout, reset, clean). Build through the
snapshot script, which compiles the last commit plus only the files you own:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\agent-build.ps1 -Name <your-package> `
    -Own <folders-and-files-you-own> -Test windows/tests/Vault.Core.Tests -Filter "FullyQualifiedName~SomeTests"
```

- `-Own` takes repo-relative paths, comma-separated, for example
  `windows/src/Vault.Core/Storage,windows/tests/Vault.Core.Tests/Storage`.
- Without `-Test` it builds the whole solution and runs nothing.
- Error paths are printed relative to the repository root. The full log path is printed on failure.
- The snapshot is in `%TEMP%\vault-snap\<your-package>`. Run other tools (Node tests, a built exe) there.
- Code that other people are writing at the same time is **not** in your snapshot. If you need a
  type that does not exist yet, your task description says what to do. Never write a stand-in for
  somebody else's type.
- `-WorkingTree` (app phase) takes all of `windows/src` and `windows/tests` from the working tree instead,
  so you build against what everybody has written so far. Use it when your task says your code and other
  people's are written at the same time and call each other. A build error in a file you do not own then
  usually means its owner is in the middle of an edit: build again a few minutes later, and message the
  owner (by the thread title in your task) only if it stays broken. Keep your own files compiling at every
  save where you can: write whole members, not half of one.

Edit only the files your task gives you. Everything else is read-only for you, including the csproj
files. If you need a NuGet package or a change in a shared file, say so in your report instead.

The root `.gitignore` ignores some names everywhere. Never name a folder `Browser`, `Store`,
`Profiles`, `data`, `backups`, `exports`, `screenshots`, `tmp`, `logs`, `build` or
`NativeMessagingHosts`, and never name a file `*.key`, `*.pem`, `*.log`, `*.db`, `*.bak`,
`*seed*.json` or `*credentials*.json`. The script stops if you do.

## Rules of the port

1. **Port, do not redesign.** Keep the control flow, the order of checks, the limits, the timeouts,
   the error for each failure, and every user-visible string. Where Windows forces a different
   mechanism, keep the same guarantees and say what you chose in a comment.
2. **Port every test.** Each Swift test file becomes an xUnit class with the same name, and each
   `func testFoo()` becomes `[Fact] public void TestFoo()` (or `async Task`) with the same
   assertions. Never delete a test or weaken an assertion to make it pass. When a test fails, the
   port is wrong until proven otherwise: fix the code. A test of a macOS-only mechanism is rewritten
   to test the Windows mechanism that replaces it. List in your report every test you could not
   port one-to-one, with the reason.
3. **No guessing about Swift or Foundation behaviour.** When the nearest .NET call differs
   (see the tables below), write the difference out. When unsure, write a small test of the .NET
   side and reason from the Swift documentation.
4. **Finish the job.** No `TODO`, no `NotImplementedException`, no empty catch that hides an error
   the Swift code reports. If something truly cannot be done on Windows, stop and say so in your
   report instead of leaving a stub.

## Type mapping

| Swift | C# |
| --- | --- |
| `struct` that is data (`Codable`, `Equatable`) | `public sealed record` with `init` properties. Immutable. |
| Array, dictionary, set, `Data` stored in such a struct | `ValueList<T>`, `ValueDictionary<string, T>`, `ValueSet<T>`, `ValueBytes` (structural equality, immutable). |
| `mutating func` on such a struct | Method that returns the updated copy. The original is unchanged. |
| `struct` that is a service (`VaultStore`, `Exporter`) | `public sealed class`. |
| `enum` with cases only | `enum`. Member name is the Swift case with its first letter upper-cased: `guardCode` becomes `GuardCode`. |
| `enum` used as a namespace (static funcs only) | `public static class`. |
| `enum` with payloads that is not an error | `abstract record` with one nested `sealed record` per case. |
| `enum ...: Error` | One exception class with the same name. See Errors. |
| Computed properties and methods of a Swift enum | Extension methods in `static class <Enum>Extensions`, same file. |
| Nested type | Nested type. If its name equals a member of the outer type (`ProxyEndpoint.Kind` and `kind`), hoist it to the top level as `<Outer><Nested>` (`ProxyEndpointKind`). |
| `UUID` | `Guid`. Text form through `id.UuidString()` (upper-case) and `SwiftUuid.Parse` only. |
| `Date` | `DateTimeOffset` in UTC. `Date()` is `DateTimeOffset.UtcNow`. |
| `TimeInterval` | `double`, in seconds. Do not convert to `TimeSpan` in signatures. |
| `Data` as a local or parameter | `byte[]` or `ReadOnlySpan<byte>`. Treat a `byte[]` you were given as read-only. |
| `URL` of a file or folder | `string` holding a full path. |
| `URL` of a web address | `Uri`. Put `uri.OriginalString` on the wire, never `AbsoluteUri`. |
| `URLRequest`, `HTTPURLResponse` | The classes of the same names in `Vault.Core`. |
| `[String: Any]` from JSON | `JsonObject` (`System.Text.Json.Nodes`) through `VaultJson.Parse`. |
| `SymmetricKey`, `ChaChaPoly` | The kernel classes of the same names. |
| `T?` | Nullable. Nullable reference types are on and their warnings are errors. |
| `NSLock`, `actor` | `System.Threading.Lock` with `lock`, or `ActorContext.CreateSerial()`. |
| `@MainActor` class in Core | Capture `ActorContext.Capture()` in the constructor; run handlers and callbacks through it. |

Public and internal Swift members keep their names in PascalCase (`validatedURL()` becomes
`ValidatedURL()`, `steamID` becomes `SteamID`). Keep the parameter order and the parameter names.
`internal` stays `internal`; the test projects can see internals.

## JSON: Swift `Codable` semantics

Vaults, exports and archives must open on both systems. All JSON goes through `VaultJson`
(`Kernel/VaultJson.cs`), never through `JsonSerializer` or `JsonNode.Parse` directly.

- Every serialized property carries `[JsonPropertyName("swiftKey")]` with the exact Swift key
  (the `CodingKeys` raw value when the Swift type declares one). Every computed property carries
  `[JsonIgnore]`. A missing attribute throws `VaultJsonContractException`.
- Do not use positional records for JSON types. Use `init` properties, `required` where Swift's
  initializer has no default.
- A non-nullable property is required when decoding, even if it has an initializer: this is what
  Swift's synthesized `init(from:)` does. Only when a hand-written Swift `init(from:)` uses
  `decodeIfPresent(...) ?? default`, mark the property `[SwiftDefault]` and give it that default.
- A hand-written Swift `init(from:)` or `encode(to:)` that does more than default a missing key
  (it validates, falls back with `try?`, reads an old key name, skips a field) becomes a
  `JsonConverter<T>` attached to the type with `[JsonConverter(typeof(...))]`, reproducing the
  Swift logic step by step. Inside a converter read with `JsonElement.ParseValue(ref reader)` and
  decode nested values with `JsonSerializer.Deserialize<T>(element, options)`, passing on the
  `options` you were given. This is the only place that calls `JsonSerializer` directly. Note that
  `try? container.decode(...)` swallows a wrong type as well as a missing key, while
  `try container.decodeIfPresent(...)` still throws on a wrong type.
- A null element in a `ValueList`, `ValueSet` or `ValueDictionary` always fails to decode, as for a
  Swift array of non-optionals. A whole number written as `1.0` or `1e3` decodes into an integer,
  as in Swift. On a `[SwiftDefault]` property an explicit `null` keeps the default, as
  `decodeIfPresent` does.
- Look at how each Swift `JSONEncoder`/`JSONDecoder` is configured and pass the same options:
  `VaultJson.Encode(value, JsonDateStrategy.Iso8601, sortedKeys: true)`. Swift's default date
  strategy is a number (`DeferredToDate`), and that is the default here too.
- Enums encode as their Swift raw value. Use `[RawValue("x")]` for an explicit raw value and
  `[IntRawValue]` on the enum for `enum X: Int`. `value.RawValue()`, `SwiftEnum.FromRawValue<T>(text)`
  and `SwiftEnum.AllCases<T>()` replace `rawValue`, `init?(rawValue:)` and `allCases`.
- `JSONSerialization.jsonObject` is `VaultJson.Parse` / `VaultJson.ParseObject`;
  `JSONSerialization.data(withJSONObject:)` is `VaultJson.Serialize`.
- Where bytes are signed, hashed or compared (not just stored), the output must match Swift byte
  for byte. `VaultJson` writes Swift's format (`\/` for slashes, `"key" : value` when pretty). Key
  order under `sortedKeys` has two historical variants (`JsonKeyOrder`); prove the right one with
  the test vectors in `Tests/`.

## Value semantics

Swift structs and arrays are copied on assignment. C# classes are not. So model data here is
immutable, and a Swift mutation becomes a new value:

```swift
document.accounts[i].password = "x"          // Swift
```
```csharp
document = document with { Accounts = document.Accounts.SetItem(i, document.Accounts[i] with { Password = "x" }) };
```

`ValueList<T>` has `Add`, `AddRange`, `Insert`, `SetItem`, `RemoveAt`, `RemoveAll`, `Replace`, `Map`,
`Filter`, `FirstIndex`, `First`, `Last`; build one with `[a, b]` or `.ToValueList()`.
`ValueDictionary<K, V>` has `Get` (Swift's optional subscript), `SetItem`, `Remove`, `Filter`,
`MapValues`; build one with `.ToValueDictionary()`. `ValueSet<T>` has `Contains`, `Insert`,
`Remove`, `Union`, `Subtracting`, `Intersection`, `Filter`; build one with `[a, b]` or
`.ToValueSet()`. A set that is only a local variable or a private field of a class is a plain
`HashSet<T>`.

An ignored return value is a build error in `src/` (rule IDE0058), because `list.Add(x);` without
using the result does nothing. Write `_ = call();` when you really do not need a result.

When a Swift `mutating func` throws after changing `self`, the caller still sees the change. Keep
that: see `ProxyPortsExhausted.Partial` in `ProxySettings.cs`.

## Errors

A Swift `enum FooError: Error` becomes `public sealed class FooError : Exception, IEquatable<FooError>`
with a nested `enum Case`, a `Kind` property, a static property for each case without a payload
(`ProxyError.Busy` creates a new instance) and a static method for each case with one
(`ProxyError.Connection(code)`), value equality over the kind and payload, and `Message` returning
Swift's `errorDescription`. `ProxySettings.cs` and `SteamWebSession.cs` show the pattern.

- `throw ProxyError.Busy;` and `catch (ProxyError error) when (error.Kind == ProxyError.Case.Busy)`.
- In tests, `XCTAssertEqual(error as? ProxyError, .busy)` becomes
  `Assert.Equal(ProxyError.Busy, Assert.Throws<ProxyError>(() => ...))`.
- Swift `CancellationError` is `OperationCanceledException`. A JSON `DecodingError` is `JsonException`.
- `try?` becomes a `try`/`catch` that catches the same errors and yields null. Catch the specific
  exception types the call can throw, never a bare `catch` that would also swallow a bug.
- `error.localizedDescription` is `error.Message`.

## Async, cancellation and threads

- `func foo() async throws -> T` becomes `Task<T> FooAsync(..., CancellationToken cancellationToken = default)`.
  Every ported async method has the `Async` suffix and that last parameter, and passes the token on.
- `Task.sleep` is `Task.Delay(..., cancellationToken)`; `Task.checkCancellation()` is
  `cancellationToken.ThrowIfCancellationRequested()`; a stored `Task` that Swift cancels is a
  `CancellationTokenSource` plus its task.
- An injected Swift closure keeps its shape: `@Sendable (URLRequest) async throws -> (Data, HTTPURLResponse)`
  is `Func<URLRequest, CancellationToken, Task<(byte[] Data, HTTPURLResponse Response)>>`.
- Never block on a task (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`) on a thread that may be
  the UI thread.
- Core code must not assume a UI thread exists. `@MainActor` in Core means "serialized": use
  `ActorContext`.

## Strings, numbers, dates

Every thread runs with the invariant culture (the kernel sets this when it loads), and the build
rejects culture-dependent calls. Still:

| Swift | C# |
| --- | --- |
| `a == b`, `hasPrefix`, `hasSuffix`, `contains`, `range(of:)` | `StringComparison.Ordinal` overloads. |
| `lowercased()`, `uppercased()` | `ToLowerInvariant()`, `ToUpperInvariant()`. |
| `localizedCaseInsensitiveContains`, `localizedStandardCompare` | Ordinal-ignore-case search; for Finder-style ordering, natural sort (digits by value). Say which in a comment. |
| `Int("12")` | `SwiftNumber.ParseInt` (rejects spaces and separators, as Swift does). |
| `String(n)`, `"\(n)"` for a number | `n.ToString(CultureInfo.InvariantCulture)` or `string.Create(CultureInfo.InvariantCulture, $"...")`. |
| `Data(base64Encoded:)` | `SwiftBase64.Decode` (rejects whitespace, as Swift does). |
| `UUID(uuidString:)` | `SwiftUuid.Parse`. |
| `ISO8601DateFormatter` | `SwiftDate.Iso8601`, `Iso8601Fractional`, `ParseIso8601`, `ParseIso8601Fractional`. |
| `Date.distantPast`, `.distantFuture` | `SwiftDate.DistantPast`, `SwiftDate.DistantFuture`. |
| `addingTimeInterval(s)`, `timeIntervalSince(d)` | `AddSeconds(s)`, `(a - b).TotalSeconds`. |
| `addingPercentEncoding(withAllowedCharacters:)` | `SwiftString.AddingPercentEncoding`. |
| `string.count`, `string.utf8.count` | `CharacterCount()` (when the text may hold non-ASCII), `Utf8Count()`. |
| `split(separator:)` | Omits empty pieces by default in Swift: `Split(c, StringSplitOptions.RemoveEmptyEntries)`. With `omittingEmptySubsequences: false`: plain `Split(c)`. |
| `components(separatedBy:)` | Plain `Split` (keeps empty pieces). |
| `trimmingCharacters(in: .whitespacesAndNewlines)` | `text.TrimmingWhitespaceAndNewlines()` (kernel). Not `Trim()`, which also strips U+001C to U+001F. `.whitespaces` alone (no newlines) is `ModelText.TrimmingWhitespaces`. |
| `String(format: "%02x", b)` | `b.ToString("x2", CultureInfo.InvariantCulture)`. |
| NSRegularExpression / `.regularExpression` | `Regex` with `RegexOptions.CultureInvariant`. `\d`, `\w` and `\s` match Unicode in both; Write Swift's `$` as `\z`: the Swift tests require a value with a trailing newline to be rejected (`validAccountName("a\n")` is false), and .NET's `$` would accept it. Use `[GeneratedRegex]`. |
| `localizedStandardCompare` | `NaturalOrder.Compare` (`Model/NaturalOrder.cs`). |
| `URLComponents(string:)`, `URL(string:)` strictness | `SwiftURLComponents` (`Model/SwiftURLComponents.cs`). |
| Sorting strings with `<` | `StringComparer.Ordinal`. Swift compares Unicode scalars; ordinal UTF-16 agrees for text without surrogate pairs. |

Text shown to the user that formats a date or number for reading uses `UserCulture.Current`
explicitly. Everything written to a file, a URL, a header or another program uses the invariant culture.

## Secrets

- Never put a password, token, shared secret or key in a log, an exception message, a command line,
  an environment variable, a URL, or a file outside the encrypted store. The Swift code is careful
  about this; keep each precaution, and keep the redacted `description` overrides as `ToString()`.
- Where Swift erases bytes (`resetBytes`, `zeroize`), erase the same buffers with
  `CryptographicOperations.ZeroMemory`. Allocate secret buffers with
  `GC.AllocateUninitializedArray<byte>(n, pinned: true)` so the collector cannot leave copies.
- Compare secrets and tags with `CryptographicOperations.FixedTimeEquals`.
- Random bytes come from `RandomNumberGenerator`, never `Random`.

## Windows in place of macOS

These decisions are made. Follow them; do not pick another mechanism.

| macOS | Windows |
| --- | --- |
| `~/Library/Application Support/Vault` | `%LOCALAPPDATA%\Vault` (`Vault Test` for the test app). |
| `~/Vault Accounts` | `%USERPROFILE%\Vault Accounts`. |
| POSIX permissions 0700/0600 | Folders under `%LOCALAPPDATA%` already belong to the user alone. Where Swift *checks* an owner or mode, check that the file's owner is the current user and that it is a plain file, not a link (no reparse point). |
| Keychain item `local.vault` / `master-key` | A generic credential in Windows Credential Manager (`CredWrite`/`CredRead`/`CredDelete`, `CRED_PERSIST_LOCAL_MACHINE`), named from the same service and account. The key never touches the Vault folder. |
| Touch ID / Mac password (`LAContext`) | Windows Hello (`UserConsentVerifier`), and the Windows account password prompt when Hello is not set up. Lives in the app, behind an interface. |
| libcurl (`VaultTransport`) | Managed code behind `IVaultTransfer` / `IVaultBrowserProxy` (`Transport/`). No native library. |
| Unix socket in a private `/tmp` folder | Named pipe `\\.\pipe\vault-native-<random>` created with `PipeOptions.CurrentUserOnly`. |
| `NativeMessagingHosts` folder inside each Chrome profile | Chrome on Windows finds hosts only through the registry: `HKCU\Software\Google\Chrome\NativeMessagingHosts\local.vault.browser` (also the `Chromium` and `Google\Chrome for Testing` keys). One host is registered for all profiles; it finds its profile from the `--user-data-dir` of the Chrome process that started it. |
| `sandbox-exec` around the Node helper | A job object (kill on close, no child processes), a low-integrity token, an environment holding only what Node needs, and Node's `--permission` flags. |
| `posix_spawn` of Chrome, `SIGINT` to close | `CreateProcess` detached from Vault with a filtered environment; closing asks the browser to end its session before anything is terminated. |
| `ps` and `sysctl(KERN_PROCARGS2)` | Toolhelp snapshot for parents, `NtQueryInformationProcess` for command lines, `CommandLineToArgvW` to split. Current user's processes only. |
| `fsync` + `F_FULLFSYNC`, `link`, `rename` | `FileStream.Flush(flushToDisk: true)`, `CreateHardLink`, `MoveFileEx(MOVEFILE_REPLACE_EXISTING \| MOVEFILE_WRITE_THROUGH)`. |
| `UserDefaults` | The kernel class `UserDefaults` (`Data`, `String`, `Double`, `Bool`, `Set`, `RemoveObject`). `UserDefaults.Standard` lives in memory until the app attaches `%APPDATA%\Vault\preferences.json` (beside the store folder, never inside it: see "App architecture"), so tests never touch real settings; `new UserDefaults()` replaces `UserDefaults(suiteName:)`. |
| `SMAppService` login item | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. |
| Menu bar extra | System tray icon with the same popover content. |
| `WKWebView` (confirmation details) | WebView2 with scripts off, navigation blocked and requests filtered. |
| `NSPasteboard.changeCount` | `GetClipboardSequenceNumber`. |
| `ProcessInfo.systemUptime`, `ContinuousClock` | `Environment.TickCount64` / `Stopwatch.GetTimestamp()`. |
| `SecRandomCopyBytes` | `RandomNumberGenerator`. |

Wording: user-visible strings change only where they name a Mac thing. "Mac" becomes "PC",
"Touch ID" becomes "Windows Hello", "Keychain" becomes "Windows Credential Manager", "Finder"
becomes "File Explorer", "menu bar" becomes "system tray", "⌘" becomes "Ctrl". Tests that assert
such a string assert the new wording.

## App architecture

This section is the design of `src/Vault.App` outside `Design\` and `Platform\`. Those two folders are
finished libraries with their own READMEs (`Design\README.md`: every control, style and SwiftUI mapping;
`Platform\`: tray icon, clipboard, single instance and the other Windows services). Where this section
and `Design\README.md` disagree about view models, this section wins.

A compiling skeleton of the whole app exists. Every type, member and signature is there; a body that is
not ported yet is exactly `throw new NotImplementedException()`. **Porting a file means filling in the
bodies of its stubs from the Swift file named at its top**, and writing the XAML for a view. Do not change
a name, a signature or the place of a member: seven other people compile against them. If one is wrong,
message the owner of the file (thread titles in "App work packages") and say so in your report.

### Files and names

| Folder | Namespace | Contents |
| --- | --- | --- |
| `Model\` | `Vault.App` | `VaultModel` (one `sealed partial class` in many files), its value types, and the base classes `ModelObject`, `KeyedList`, `VaultTask`, `ValueBinding`, `IAppWindows`. |
| `Services\` | `Vault.App` | One class per Swift service (`AccountBrowserService`, `CargoGrantService`, ...), `SteamGuardClock`, `VaultSecurity`. |
| `Views\` | `Vault.App.Views` | One `X.xaml` + `X.xaml.cs` per SwiftUI view that another file uses, and the base classes `AppView`, `VaultView`, `VaultScope`, `VaultWindow`, `AppWindows`. |
| `App.xaml`, `App.xaml.cs` | `Vault.App` | Start-up and shutdown only. |

Tests mirror this: `tests\Vault.App.Tests\Model`, `Services`, `Views`, namespaces `Vault.App.Tests.Model`
and so on.

- **`VaultModel`** is split by the `// MARK:` sections of `VaultModel.swift`: `VaultModel.cs` (all stored
  state and the constructors), `VaultModel.LockState.cs`, `.SteamSessions.cs`, `.Accounts.cs`,
  `.Attachments.cs`, `.Groups.cs`, `.SidebarOrder.cs`, `.Export.cs`, `.Import.cs` (with "Import from
  SDA"), `.MainWindow.cs`, `.History.cs`. A Swift `extension VaultModel` in another file keeps that file's
  name (`AccountFolders.cs`, `ProxyModel.cs`, `CustomerLedgerModel.cs`, `PasteAttachments.cs`,
  `SteamDetailsCapture.cs`, `SteamRegistrationCapture.cs`, `DisposableTestVault.cs`) and is the same
  partial class. `VaultModel.DataFolder.cs` is a Windows addition and is finished.
- All stored state of the model is declared in `VaultModel.cs`, with the Swift access level
  (`private(set)` is `{ get; private set; }`). If your part needs a private helper field that Swift does
  not have, declare it in your own file. Never add a public member without asking.
- A type nested in `VaultModel` in Swift is nested in C# (`VaultModel.AccountSection`,
  `VaultModel.ListFilter`, `VaultModel.HistoryAction`, `VaultModel.AccountDropTarget`).
- `foo(for: x)` is `Foo(x)`. Where that name is already a type or a property, the skeleton chose another;
  use the skeleton's name. The ones that are not obvious:

  | Swift | C# |
  | --- | --- |
  | `model.listFilter` | `CurrentListFilter` (the type is `ListFilter`) |
  | `group(for:)`, `history(for:)`, `customer(for:)`, `browserProxy(for:)` | `GroupFor`, `HistoryFor`, `CustomerFor`, `BrowserProxyFor` |
  | `ProxyLocationService.state(for:)` | `StateFor` (the type is `State`) |
  | `SteamGuardSetupService.step`, `BrowserAutofillState.page` | `CurrentStep`, `CurrentPage` |
  | `SidebarDrag.Item`, `.Indicator` (types) | `SidebarDrag.DragItem`, `.DropIndicator` (the properties are `Item`, `Indicator`) |
  | `objectWillChange.send()` | `NotifyChanged()` |
  | `openWindow(id: "confirmations", value: id)` | `Windows.OpenWindow(WindowID.Confirmations, id)` |
  | `NSApp.activate(ignoringOtherApps: true)`, `NSApp.terminate(nil)` | `Windows.Activate()`, `Windows.Quit()` |
  | `NSPasteboard.general` | `Model.Pasteboard` (never `SystemPasteboard` directly) |
  | `URL` of a file or folder | `string` (a full path) |

- `VaultModel.cs` and `VaultModel.MainWindow.cs` start with `#pragma warning disable ...` and the comment
  "Skeleton only". Remove that line when you have ported the file; it hides "never used" warnings for members whose users are still stubs.
- **Already ported, do not rewrite:** `ModelObject`, `KeyedList`, `VaultTask`, `ValueBinding`,
  `AppWindows.cs` (both), `AppLaunch.cs`, `VaultModel.DataFolder.cs`, `SteamGuardClock`, `AppView`,
  `VaultView`, `VaultScope`, `VaultWindow`, `App.xaml.cs`; in `VaultModel.cs` everything except
  `ThrowIfBrowserUsesProfiles`, `StartClock` and `StartTestSession`; the read-only computed properties at
  the top of `VaultModel.Accounts.cs`, `.SteamSessions.cs`, `.SidebarOrder.cs` and `CustomerLedgerModel.cs`;
  in `VaultModel.History.cs` `RefreshHistorySize`, `PersistHistory`, `ChangeEntry`, `FlushHistory`,
  `FlushAllHistory`. Check each against the Swift when you port its file; a member without
  `NotImplementedException` is meant to be final.

### Threading

- Everything in `Model\`, `Services\` and `Views\` is `@MainActor`: it runs on the UI thread. A setter of
  a `ModelObject` called from another thread throws.
- In these three folders `await` without `ConfigureAwait(false)`, so the code after it is on the UI thread
  again, as after a Swift `await` in `@MainActor` code. Work that Swift does off the main actor
  (`Task.detached`, a nonisolated function, an actor) is `await Task.Run(() => ...)`; work that Swift does
  synchronously on the main actor stays synchronous.
- **Work that nobody awaits** (`Task { ... }` in Swift) is `VaultTask.Run(async cancellation => { ... })`,
  and in a view `StartTask(...)`, which also cancels it when the view disappears. A stored Swift `Task`
  that is cancelled later is a stored `VaultTask` (`task?.Cancel()`). Never write `_ = FooAsync()`,
  `async void` (except an event handler whose whole body is one `await` inside `try`/`catch`), an
  un-awaited `Dispatcher.InvokeAsync`, or `Task.Run` without `await`: each of them loses exceptions. An
  exception that escapes a `VaultTask` reaches the user (see "Unexpected failures") and fails the test
  that started it.
- An event of a `Platform\` or Core class that is documented to arrive on another thread is brought over
  with `Dispatcher.BeginInvoke(new Action(() => ...))` (`ModelObject.Dispatcher`).
- A Swift `Timer` on the main run loop is a `DispatcherTimer`; `Task.sleep` is
  `await Task.Delay(time, cancellation)`; typing that saves after a pause uses the kit's `Debouncer`.

### Change notification

SwiftUI re-evaluates a view after any `@Published` change of an object it observes, so a view can show
any computed property and is never stale. WPF updates a binding only when it is told the name of the
property that changed, and a list only when its collection reports each change. Keeping a list of "this
property depends on those" by hand is the classic source of stale screens. The app therefore does not
do it. **There is one rule, and nothing to remember:**

> A class that views observe derives from `ModelObject`, and every stored property that Swift marks
> `@Published` is set with `SetProperty(ref field, value)`. Nothing else: no property names, no
> `OnPropertyChanged`, no `ObservableCollection` in the model.

What happens:

1. `SetProperty` stores the value if it differs and asks for one refresh. However many properties change
   in one dispatcher turn, there is one refresh, and it runs before the screen is drawn and before the
   next input (`DispatcherPriority.DataBind`), so the screen never shows half of a change.
2. The refresh raises `PropertyChanged` with an **empty name**, which makes WPF read again every binding
   whose path goes through that object, computed properties included. Then it raises `Changed`.
3. Every view that observes the object (`VaultView` observes the model by itself) reacts to `Changed`:
   it brings its lists up to date, raises `PropertyChanged("")` for itself, so that the view's own
   computed properties are read again, and runs its `OnChange` actions.

The details that follow from it:

- `didSet { ... }` is `SetProperty(ref field, value, oldValue => { ... })`. Like Swift's it runs inside
  the setter, at once; unlike Swift's it does not run when the new value equals the old one. Where a
  Swift `didSet` must also run for an equal value, the skeleton's setter already says so.
- `objectWillChange.send()`, and changing a plain field that a computed property reads, is
  `NotifyChanged()`.
- The model's lists stay immutable values (`ValueList<Account>`) that are replaced as a whole. A view
  never binds an `ItemsControl` to one of them (every row, the scroll position and the selection would
  be thrown away at each refresh). It declares a `SyncedList` (see "Views"), which keeps the row objects
  and changes only what differs.
- A notification arrives later in the same dispatcher turn, not inside the setter. Code that sets a
  property and reads it back sees the new value at once; a **test** that asserts on what a view shows,
  or counts `Changed`, calls `AppTest.Drain()` first.
- `SteamGuardClock` is its own `ModelObject` because it changes every second. Only a view that says
  `Observe(() => Model.GuardClock)` is refreshed by a tick. (A binding whose path goes through the clock,
  `{Binding Model.GuardClock.SecondsRemaining}`, follows it without that.) The same holds for a service
  a view shows: `Observe(() => Service)`.
- A two-way `TextBox` binding must be `UpdateSourceTrigger=PropertyChanged` and bind to a `string`
  property; otherwise a refresh would put the old text back while the user types. The view harness
  fails the test of a view that breaks this.

Four tests in `tests\Vault.App.Tests\Views\ChangeNotificationTests.cs` prove what this promises; read them
as examples of a view and its test:

| Promise | Test |
| --- | --- |
| A binding to a computed property is never stale. | `AComputedBindingIsNeverStale`, `AComputedBindingOnTheRealModelIsNeverStale` |
| A list keeps its scroll position, its selection and its row elements when one element changes. | `AListKeepsScrollSelectionAndRowsWhenOneElementChanges` |
| A focused two-way text box keeps its caret and its text while something else changes. | `AFocusedTwoWayTextBoxKeepsItsCaretAndText`, `ATextBoxOnTheRealModelKeepsItsCaretAndText` |
| A clock tick refreshes only the views that observe the clock. | `AClockTickRefreshesOnlyTheViewsThatObserveTheClock` |

### Views

A SwiftUI `struct X: View` that another file uses is a class `X` in `Views\X.xaml` and `Views\X.xaml.cs`.
The skeleton holds `X.xaml.cs` with the constructor and the parameters; you add `X.xaml`, call
`InitializeComponent()` as the first line of the constructor, and port the body. A `private struct` of a
Swift file becomes XAML inside the view that uses it (a `DataTemplate` or plain elements); if it needs
code, make it `internal sealed partial class` with the Swift name in its own file pair in `Views\`.

`X` derives from `VaultView` (it has `@EnvironmentObject var model`) or from `AppView` (it has not).
**The view is the binding source of its own XAML**: the DataContext of its content is the view object.
XAML reads the view's parameters, state and computed properties by name, as a Swift `body` does, and the
model as `Model`. Never set `DataContext` yourself, on anything.

```xml
<v:VaultView x:Class="Vault.App.Views.FooterBar"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:v="clr-namespace:Vault.App.Views"
             xmlns:ui="clr-namespace:Vault.App.Design">
  <StackPanel Orientation="Horizontal">
    <TextBlock Text="{Binding Model.StatusMessage}" />
    <TextBlock Text="{Binding Summary}" />                              <!-- a computed property of the view -->
    <TextBox x:Name="SearchField" Text="{Binding Model.SearchText, UpdateSourceTrigger=PropertyChanged}" />
    <ListBox ItemsSource="{Binding Rows}">
      <ListBox.ItemTemplate>
        <DataTemplate>
          <v:AccountRowGuard Account="{Binding Value}" />               <!-- Value is the Account of the row -->
        </DataTemplate>
      </ListBox.ItemTemplate>
    </ListBox>
    <Button x:Name="LockButton" Content="Lock" Click="LockClicked" />
  </StackPanel>
</v:VaultView>
```

```csharp
// An illustration of the pattern, not the real FooterBar.
public partial class FooterBar : VaultView
{
    public static readonly DependencyProperty ShowOpenProperty = Parameter<FooterBar, bool>(nameof(ShowOpen));
    private bool confirming;

    public FooterBar()
    {
        InitializeComponent();
        Rows = SyncedList(() => Model.FilteredAccounts, account => account.Id);
        OnChange(() => Model.Unlocked, () => Confirming = false);
    }

    public bool ShowOpen { get => (bool)GetValue(ShowOpenProperty); set => SetValue(ShowOpenProperty, value); }
    public bool Confirming { get => confirming; set => SetState(ref confirming, value); }      // @State
    public KeyedList<Guid, Account> Rows { get; }
    public string Summary => $"{Model.FilteredAccounts.Count} accounts";                        // computed

    private void LockClicked(object sender, RoutedEventArgs e) => Model.Lock();
}
```

| SwiftUI | Here |
| --- | --- |
| `@EnvironmentObject var model` | `Model` (property of `VaultView`); in XAML `{Binding Model.X}` |
| `let account: Account`, `var size = 36` (a parameter) | `Parameter<TOwner, TValue>(name, default)` and a CLR property over it; set in XAML or code |
| `@Binding var text: String` | `Parameter<..., string>(name, twoWay: true)`; the parent binds it; for a binding built from closures, a parameter of type `ValueBinding<T>` and `{Binding X.Value}` |
| `@State private var x` | a field and a property whose setter is `SetState(ref field, value)` |
| a computed property of the view | a plain C# property; it is read again at every refresh |
| `@ObservedObject var service`, `@StateObject` | `Observe(() => Service)` in the constructor |
| `ForEach(items, id: \.id)`, `List` | `Rows = SyncedList(() => items, item => item.Id)`, `ItemsSource="{Binding Rows}"`, and `{Binding Value.X}` in the item template |
| `if condition { A } else { B }` | both in XAML with `Visibility="{Binding Condition, Converter={x:Static ui:Converters.Visible}}"`; a large branch that is rarely shown can be a `ContentControl` whose content `OnRefresh` sets when the condition changes |
| `.onChange(of: x) { old, new in }` | `OnChange(() => x, (old, current) => ...)` in the constructor; `initial: true` as in Swift |
| `.onAppear`, `.onDisappear` | `override OnAppear()`, `OnDisappear()` |
| `.task { }`, `Task { }` in a view | `StartTask(async cancellation => ...)` from `OnAppear` or a handler |
| `Button("Lock") { model.lock() }` | `Click` handler in the code-behind, or `Command="{Binding LockCommand}"` with a `RelayCommand` / `AsyncRelayCommand` property of the view (`AsyncRelayCommand` when the action awaits: it disables the button meanwhile) |
| a button inside a row | `Click` handler; the row is `((FrameworkElement)sender).DataContext as KeyedRow<Guid, Account>` |
| `.sheet(isPresented: $flag) { S() }` | `SheetWhen(() => Flag, () => Flag = false, () => new S())` in the constructor |
| `.sheet(item: $item) { S($0) }` | `SheetWhen(() => Item, () => Item = null, item => new S(item))` |
| a sheet opened from code and awaited | `var result = await PresentSheet(new S()).Result;` |
| `.popover` | `ShowPopover(anchor, new P())` |
| `@Environment(\.dismiss)` | `Dismiss()` or `Dismiss(result)` |
| `.alert`, `.confirmationDialog`, `NSAlert` | `Alerts.Show` / `Confirm` / `ShowMessage` with `OwnerWindow` |
| `NSOpenPanel`, `NSSavePanel` | `FileDialogs.Open` / `Save` with `OwnerWindow` |
| `@Environment(\.openWindow)`, `\.dismissWindow`, `SettingsLink` | `Windows.OpenWindow(WindowID.Main)`, `Windows.DismissWindow(...)`, `Windows.OpenSettings()` |
| `WindowAccessor { window in }` | `OwnerWindow` in `OnAppear` |
| `.environmentObject(model)` on a child | nothing: the scope is inherited |

Rules:

- Use `PresentSheet`, `SheetWhen` and `ShowPopover`, not `SheetHost.Present` or `Popover.Show` directly:
  a sheet and a popover are windows of their own, and these copy the model into them. Anything else that
  is its own window (the tray popup, an overlay panel) gets `VaultScope.Set(root, model)` from whoever
  creates it.
- Top-level windows are opened only through `Windows` (`IAppWindows`). The model has the same object as
  `Model.Windows`. Never write `new Window`.
- Keep `OnRefresh` for the rare thing XAML cannot bind, keep it cheap, and never change state in it.
- A bound property must not make a new object at every read when the object is shown as content or as a
  list (a new `ImageSource`, a new list): the element would be rebuilt at every refresh. Cache it in a
  field, or use `SyncedList`. The view harness catches this ("a refresh with nothing changed altered the
  view").
- Give `x:Name` to what a test clicks, types into or reads (`LockButton`, `SearchField`).
- Look and behaviour follow `Design\README.md`: styles, symbols, fonts, colors, accessibility names.

### Services

- A service is created by the model on first use (`model.Browser`, `.Cargo`, `.GuardSetup`,
  `.BackpackUtility`, `.ProxyLocations`, `.Security`; `lazy var` in Swift) and lives as long as the model.
  Each of these properties has a setter so that a test can put in a service built with fakes.
- A service holds its `VaultModel` as an ordinary reference (Swift: `weak var model`, which is never nil
  while the app runs). Where the Swift code does `guard let model else { return }`, drop the guard.
- A service that views observe derives from `ModelObject`. One that owns anything outside the process's
  memory (a server, a relay, a helper process, a hook, a timer, a file watcher) implements `IDisposable`;
  `Dispose` stops and releases all of it and may be called twice. `VaultModel.Dispose()` disposes every
  service that was created, then erases the key. It is called once, at quit. Do not add finalizers.
- `Lock()` of a service is the Swift `lock()`: called by `VaultModel.Lock()`, it drops secrets and stops
  work but leaves the service usable. `Dispose` is for quitting only.
- Account browsers (Chrome) that are open when Vault quits keep running, as on the Mac.
- Everything a Swift service takes as an injected closure for its tests keeps that shape in the C#
  constructor (the skeleton has them). Windows facts that Swift did not need to inject (a process
  launcher, a window list) are `internal` settable properties with the real implementation as default.

### Start-up and shutdown

`App.xaml.cs` is finished and owns the order. `App.OnStartup` does, in this order:

1. Installs the handlers for unexpected failures (below).
2. `SingleInstance.HandOffIfAlreadyRunning(AppInfo.Current, out instance)`. A second copy has by then
   asked the first to show its main window; it calls `Shutdown(code)` and does nothing else. It never
   reads a preference or touches the vault.
3. `UserDefaults.Standard.Attach(App.PreferencesFile(AppInfo.Current))`: `%APPDATA%\Vault\preferences.json`
   (`%APPDATA%\Vault Test\preferences.json` for the test app). **Not inside the store folder**, although
   the `UserDefaults` row under "Windows in place of macOS" says "data folder": a recovery exchanges the store folder as a whole, so preferences
   would be lost there (the Mac keeps them), and writing a preference would create the folder while an
   interrupted recovery has it parked under another name.
4. `AppTheme.Initialize(this, App.AppearanceOf(VaultPreferences.Load()))`. It merges `Design\DesignKit.xaml`
   and the palette itself; `App.xaml` merges nothing, so that the app and the tests load resources
   through one path.
5. `VaultModel.ForApplication()`: `new VaultModel()` for Vault, the test vault for the test app.
6. `model.RepairInterruptedExchange()`. A `VaultRecoveryError` becomes `model.ErrorMessage`; start-up
   goes on.
7. `model.ProtectDataFolder()`. A failure is ignored here because the same call is repeated where it
   matters (below).
8. `new AppWindows(model, () => Shutdown())`, `model.Windows = windows`, `MainWindowRequest.Show = ` open
   or raise the main window.
9. `new TrayIcon(AppInfo.Current.Name)` with `PopupContent = new PopoverView()` (scope set with
   `VaultScope.Set`) and a context menu "Open Vault", "Quit Vault".
10. `new UrlSchemeRegistration(AppInfo.Current).Register()`: `vault://main` (test app: `vault-test://main`).
11. `instance.ActivationRequested += MainWindowRequest.Show`, `instance.Listen(Dispatcher)`: a later
    start of Vault, and so also `start vault://main`, shows the main window.
12. Opens the main window.

`ShutdownMode` is `OnExplicitShutdown`: closing every window leaves Vault in the tray. Quit
(`Windows.Quit()`, the tray menu, the end of the Windows session) goes through `Application.Shutdown`,
which closes the windows (`VaultWindow.OnClosed` saves pending history) and then runs, in this order and
each even if the one before failed: `model.Dispose()` (saves pending history, disposes the services,
erases the key), `trayIcon.Dispose()`, `instance.Dispose()`. When Windows signs the user out,
`OnSessionEnding` saves pending history at once and never refuses.

Locking on sleep, on screen lock and on a session switch is not start-up code: `VaultSecurity` owns a
`SessionEvents` and an `AppActivityMonitor` (package 4).

**What the model must do because Windows differs** (rules for the packages that open the store and start
programs; the methods are finished, in `VaultModel.DataFolder.cs`):

- Immediately before every `VaultStorage.Open` and `TestVaultStorage.Open`:
  `VaultModel.RepairInterruptedExchange(store, accountsDirectory)` (or the instance method). It throws
  `VaultRecoveryError.RecoveryFailed`: show its message, do not open.
- `model.ProtectDataFolder()`: at the end of `ApplyOpenedStore` (the store folder now exists); right
  after creating `model.BrowserDirectory`; and immediately before starting a helper process or a browser.
  If it throws (`PlatformException`), do not start the helper or browser; show the error.
- `VaultModel.ProtectMovedItem(path)` after moving a file or folder into the store folder from outside
  it. Not needed for what is created or copied inside.

**Unexpected failures.** An exception that no code handles never passes silently and never damages data:
the store writes every file atomically and the model replaces its document only after a successful
save, so the vault on disk is the state before the action or after it. Pending history is saved first
in every case.

| Where | What happens | What the user sees |
| --- | --- | --- |
| During start-up | Vault quits (exit code 1). | A message box: "Vault could not start." and the reason. |
| On the UI thread, in a `VaultTask`, or in a task nobody awaited | Vault keeps running. | One message box at a time: "Vault ran into a problem.", the reason, "Your saved accounts are not affected. Keep Vault open?" No quits. |
| On another thread, or out of memory | Windows ends the process. | A message box: "Vault has to close because of an unexpected problem." |

The reason is the exception's `Message` (which never holds a secret, see "Secrets"); for a stub it is
"This part of Vault is not finished yet (Type.Member)". This is for bugs only: every failure the Swift
code handles (`catch`, `errorMessage = ...`) is handled the same way in the port.

### The test app

`AppInfo.Current.IsTestApp` is the Swift `Bundle.main.bundleIdentifier == "local.vault.testing"`. It is
true for `Vault Test.exe`, which `windows\scripts\build.ps1 -Test` builds in the Debug configuration with
its own `Info.json`. It has its own name ("Vault Test"), scheme (`vault-test`), single-instance identity,
preferences file, Credential Manager entry (`local.vault.testing`) and data folder
(`%LOCALAPPDATA%\Vault Test`, `TestVaultStorage.DefaultRoot`). Code under `#if DEBUG` in Swift is under
`#if DEBUG` in C#, the same members. `VaultModel.ForApplication()` reads the test app's arguments
(`--disposable`, `--test-seed <file>`, `--demo-sections`) from `Environment.GetCommandLineArgs()`.
A program started from the build output has no `Info.json`: it is then Vault without an identity (no
single-instance rule, no URL scheme), exactly as a Swift binary outside an app bundle.

### Resources at run time

`Bundle.main.resourceURL` is `AppInfo.Current.ResourcesFolder` (`<folder of Vault.exe>\Resources`, filled
by `build.ps1` with the same names as `Vault.app/Contents/Resources`); a file in it is
`AppInfo.Current.Resource("TF2Utility", "index.js")`; a program next to `Vault.exe` is
`AppInfo.Current.Helper("VaultBrowserBridge")`. Images, fonts and icons that XAML shows are WPF resources
of the app (`Fonts\`, `Assets\`, the kit's symbols) and need no path. A test finds the same files in the
repository with `RepoPaths` and passes the path in; a service therefore takes such a path as a
constructor parameter or `internal` property with the `AppInfo` value as default, and never reads
`AppInfo.Current` deep inside its logic.

To run the app, build it in your snapshot, not in the checkout: in `%TEMP%\vault-snap\<your-package>`
run `windows\scripts\build.ps1 -Test` and start `windows\dist\Vault Test\Vault Test.exe --disposable`.

### Testing the app layer

Build and test with `-WorkingTree` (see "Building and testing"), for example
`-Test windows/tests/Vault.App.Tests -Filter "FullyQualifiedName~Vault.App.Tests.Model"`.

Every test class that creates a model, a service or a view has `[Collection(WpfCollection.Name)]` and runs
its body through `AppTest` (`tests\Vault.App.Tests\Support\AppTest.cs`), never through `StaTest` directly:

```csharp
[Fact]
public void SearchFiltersTheList() => AppTest.Run(() =>
{
    using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main"), TestVault.Account("Second")] });
    vault.Model.SearchText = "ma";
    Assert.Equal(["Main"], vault.Model.FilteredAccounts.Select(account => account.DisplayName));
});
```

- `AppTest.Run(() => ...)` and `AppTest.RunAsync(async () => ...)` (Swift `func test...() async`) run the
  body on the UI thread, then run everything that is queued, then fail the test if a `VaultTask` let an
  exception escape. `AppTest.Drain()` runs what is queued in the middle of a body: call it after
  changing the model and before asserting on a view or on a `Changed` count. Await
  `VaultTask.Completion` for work that awaits. No sleeps.
- `TestVault` is the isolated model of the Swift tests (`VaultModel(store:key:document:accountsDirectory:...)`):
  a temporary folder as the store, a new key, `<folder>\inbox` as the accounts folder, a
  `MemoryPasteboard`, no Credential Manager, no Windows Hello (`authenticate` is yours to pass), no
  network. `TestVault.Account(...)` and `TestVault.GuardSecrets()` make fixtures. `TempDirectory` is in the
  same file. A test that needs a service gives the model one built with fakes (`vault.Model.Cargo = ...`),
  as the Swift tests do.
- **Views** are tested with `ViewHarness` (`Support\ViewHarness.cs`):

  ```csharp
  AppTest.Run(() =>
  {
      using var vault = new TestVault(document);
      ViewHarness.Run(() => new FooterBar(), vault.Model, host =>
      {
          host.Type("SearchField", "ma");                 // as the user types
          host.Click("LockButton");                       // through the automation peer; fails if hidden or disabled
          Assert.False(vault.Model.Unlocked);
          Assert.Equal("Locked", host.Find<TextBlock>("StatusText").Text);
      });
  });
  ```

  The harness shows the view in a real window that is off the screen and never activated, with the model
  in scope as in the app. After the body it fails the test if WPF reported a binding error or warning, if
  a two-way `TextBox` breaks the rule above, or if a refresh with nothing changed altered the view; it
  also draws the view once. `ViewHarness.RunInLightAndDark(...)` does all of it with both palettes: **every
  view gets at least one such test**, with a model that shows its main states. `host.Drain()` after a model
  change; `host.All<T>()` to look at elements; `host.AssertQuietRefresh(service)` when the view observes
  more than the model.
- The Swift test files are ported one-to-one by the package named in "App work packages". They test the
  model and the services, not the screens, and none of them needs the harness.
- Tests of one package may fail with `NotImplementedException` until another package has landed. List
  those in your report by name, with the member that is missing; do not write a stand-in for it.

## App work packages

Eight packages, written at the same time. The title is the thread title to message. A package owns the
C# files in its row (for a view: `X.xaml` and `X.xaml.cs`) and the tests it writes for them, in the test
folder that mirrors the source folder. Swift lines are what there is to port; where a Swift file is split,
the views are named.

| # | Thread title | Swift (lines) | Swift tests to port (lines) |
| --- | --- | --- | --- |
| 1 | Vault app: model core | `VaultModel.swift` without history, import and export (1,099) | 821 |
| 2 | Vault app: model extensions | history, import, export, folders, customers, paste, test vault (1,420) | 808 |
| 3 | Vault app: browser service | browser service, overlays, browser capture (1,390) | 899 |
| 4 | Vault app: services | backpack, Cargo, proxy locations, Guard setup, security, proxy model (1,072) | 945 |
| 5 | Vault app: shell and sidebar | main window, sidebar, account list, footer, tray popover, Guard views (1,300) | none |
| 6 | Vault app: account screens | account editor, header, history, groups, add account, Steam cards, Guard setup (1,218) | none |
| 7 | Vault app: confirmations, utilities, customers | confirmations, utilities, customer ledger (1,284) | none |
| 8 | Vault app: settings | settings, proxy and Cargo panes, recovery, export, SDA passkey (1,024) | none |

**1. Vault app: model core**

| C# | Swift |
| --- | --- |
| `Model\VaultModel.cs` (3 stubs left) | `VaultModel.swift` 1-215 |
| `Model\VaultModel.LockState.cs` | "Lock state" |
| `Model\VaultModel.SteamSessions.cs` | "Steam sessions" |
| `Model\VaultModel.Accounts.cs` | "Accounts" |
| `Model\VaultModel.Attachments.cs` | "Attachments" |
| `Model\VaultModel.Groups.cs` | "Groups" |
| `Model\VaultModel.SidebarOrder.cs` | "Sidebar order" |
| `Model\VaultModel.MainWindow.cs` | "Main window" |
| Finished, yours to fix: `Model\ModelObject.cs`, `KeyedList.cs`, `VaultTask.cs`, `ValueBinding.cs`, `AppWindows.cs`, `VaultModel.DataFolder.cs`; `tests\...\Support\AppTest.cs`, `TestVault.cs`; `tests\...\Model\*` | |

Tests: `VaultModelTests.swift`, `VaultRecoveryModelTests.swift` into `tests\...\Model\`.

**2. Vault app: model extensions**

| C# | Swift |
| --- | --- |
| `Model\VaultModel.History.cs` | `VaultModel.swift` "Account history" |
| `Model\VaultModel.Import.cs` | "Import", "Import from SDA" |
| `Model\VaultModel.Export.cs` | "Export" |
| `Model\AccountFolders.cs` | `AccountFolders.swift` |
| `Model\CustomerLedgerModel.cs` | `CustomerLedgerModel.swift` |
| `Model\PasteAttachments.cs`, `Views\PasteAttachmentCatcher` | `PasteAttachments.swift` |
| `Model\TestVaultStorage.cs` | `TestVaultStorage.swift` |
| `Model\DisposableTestVault.cs` | `DisposableTestVault.swift` |

Tests: `HistoryTests.swift`, `CustomerLedgerModelTests.swift`, `PasteAttachmentsTests.swift`,
`TestVaultStorageTests.swift` into `tests\...\Model\`.

**3. Vault app: browser service**

| C# | Swift |
| --- | --- |
| `Services\AccountBrowserService.cs` | `AccountBrowserService.swift` |
| `Services\BrowserReceiptOverlay.cs`, `Views\ReceiptStackView`, `Views\ReceiptOverlayView` | `BrowserReceiptOverlay.swift` |
| `Services\BrowserAutofillOverlay.cs`, `Views\BrowserAutofillOverlayView` | `BrowserAutofillOverlay.swift` |
| `Views\BrowserMenu`, `Views\BrowserLoginButton` | `BrowserMenu.swift` |
| `Views\BrowserLinkButton` | `BrowserLinkButton.swift` |
| `Model\BrowserCaptureNotice.cs` | `BrowserCaptureNotice.swift` |
| `Model\SteamDetailsCapture.cs` | `SteamDetailsCapture.swift` |
| `Model\SteamRegistrationCapture.cs` | `SteamRegistrationCapture.swift` |

Tests: `BrowserPasswordManagerTests.swift`, `BrowserReceiptOverlayTests.swift`,
`BrowserAutofillOverlayTests.swift`, `BrowserLinkButtonTests.swift` into `tests\...\Services\` (the last
into `Views\`); `SteamDetailsCaptureTests.swift`, `SteamRegistrationTests.swift` into `tests\...\Model\`.

**4. Vault app: services**

| C# | Swift |
| --- | --- |
| `Services\BackpackUtilityService.cs` | `BackpackUtilityService.swift` |
| `Services\CargoGrantService.cs` | `CargoGrantService.swift` |
| `Services\ProxyLocationService.cs` | `ProxyLocationService.swift` |
| `Services\SteamGuardSetupService.cs` | `SteamGuardSetupService.swift` |
| `Services\VaultSecurity.cs` | `VaultSecurity.swift` |
| `Model\ProxyModel.cs` | `ProxyModel.swift` |
| Finished, yours to fix: `Services\SteamGuardClock.cs`, `tests\...\Services\SteamGuardClockTests.cs` | `SteamGuardClock.swift` (the class), `SteamGuardClockTests.swift` |

Tests: `BackpackBatchTests.swift`, `CargoGrantServiceTests.swift`, `ProxyLocationServiceTests.swift`,
`SteamGuardSetupTests.swift` into `tests\...\Services\`; `ProxyModelTests.swift` into `tests\...\Model\`.

**5. Vault app: shell and sidebar**

| C# | Swift |
| --- | --- |
| `Views\MainWindowView` | `MainWindow.swift` |
| `Views\SidebarView` | `SidebarView.swift` |
| `Views\SidebarDrag.cs`, `Views\GroupLogoView`, `Views\GroupLogoMenuItems.cs` | `SidebarDrag.swift` |
| `Views\AccountList`, `Avatar`, `LockedView`, `FooterBar`, `PopoverView` | `Views.swift` without `AddAccountSheet` |
| `Views\AccountRowGuard`, `AccountGuardPanel`, `TradeHoldBadge` | `SteamGuardClock.swift` (the views) |
| Finished, yours to fix: `App.xaml`, `App.xaml.cs`, `Model\AppLaunch.cs`, `Views\AppView.cs`, `VaultView.cs`, `VaultScope.cs`, `VaultWindow.cs`, `AppWindows.cs`; `tests\...\Support\ViewHarness.cs`; `tests\...\Views\*` | `VaultApp.swift`, `AppLaunch.swift` |

Also yours: the size, resizing and position of the three windows (`AppWindows.Open`, with
`VaultModel.Attach` of package 1), which the skeleton leaves at "size to content, centered".

**6. Vault app: account screens**

| C# | Swift |
| --- | --- |
| `Views\DetailsPane`, `AccountEditor` | `AccountEditor.swift` |
| `Views\DetailsHeader` | `DetailsHeader.swift` |
| `Views\GroupChips` | `GroupChips.swift` |
| `Views\AccountHistoryView`, `DeletedAccountRow`, `DeletedAccountDetails` | `HistoryView.swift` |
| `Views\GroupsSheet`, `GroupRowsEditor` | `Sheets.swift` 203-283 |
| `Views\AddAccountSheet` | `Views.swift` 592-651 |
| `Views\SteamDetailsCard` | `SteamDetailsCard.swift` |
| `Views\SteamRegistrationCard`, `CreateSteamAccountButton` | `SteamRegistrationCard.swift` |
| `Views\SteamGuardSetupView`, `SteamGuardSetupButton` | `SteamGuardSetupView.swift` |

**7. Vault app: confirmations, utilities, customers**

| C# | Swift |
| --- | --- |
| `Views\AccountConfirmationsWindow`, `ConfirmationsView` | `ConfirmationsView.swift` |
| `Views\ConfirmationDetailView`, `ConfirmationActionBar` | `ConfirmationDetailView.swift` |
| `Views\AccountDetailsView` and the private views of the file | `UtilitiesView.swift` |
| `Views\CustomerList`, `CustomerDetailsPane` | `CustomerLedgerViews.swift` |

**8. Vault app: settings**

| C# | Swift |
| --- | --- |
| `Views\VaultSettingsView` | `SettingsView.swift` |
| `Views\ProxySettingsPane` | `ProxySettingsView.swift` |
| `Views\CargoSettingsPane`, `CargoAccountActions`, `CargoAccountStatus` | `CargoSettingsPane.swift` |
| `Views\VaultRecoverySheet` | `VaultRecoverySheet.swift` |
| `Views\ExportSheet` | `Sheets.swift` 6-202 |
| `Views\SDAPasskeySheet` | `Sheets.swift` 305-352 |

Not in any package because they are done: `DesignKit.swift` and `ZoomableImageViewer.swift` (`Design\`),
`ImageViewerEventTests.swift` and `ImageZoomTests.swift` (`tests\...\Design\`), the `Color` and `Font`
extensions of `Sheets.swift` (`Design\ColorHex.cs`, `UiFonts`), `WindowAccessor` (`OwnerWindow`).

Moved against the titles, to keep the packages even and each interface in one hand:

- History, import and export are sections of `VaultModel.swift` but belong to package 2; package 1 would
  otherwise have 1,800 lines and 1,160 lines of tests.
- The three files with the model's side of browser capture (`BrowserCaptureNotice`, `SteamDetailsCapture`,
  `SteamRegistrationCapture`) and their tests belong to package 3, which calls them; `ProxyModel` and its
  tests belong to package 4 with the proxy location service.
- `Sheets.swift` and `Views.swift` are split by view: the sheets go to the package whose screen opens them.
- `UtilitiesView.swift` holds `AccountDetailsView` (the details column) and stays whole in package 7.

## Tests

- xUnit 2. One class per Swift `XCTestCase`, in the folder of the code it tests, namespace
  `Vault.Core.Tests` or `Vault.App.Tests`.
- `XCTAssertEqual(a, b)` is `Assert.Equal(b, a)` (expected first). `XCTAssertThrowsError` is
  `Assert.Throws` / `Assert.ThrowsAsync` with the exact error.
- Test doubles and helpers that a Swift test file declares stay in the ported test file. Helpers
  shared by several test files go to the `Support` folder of the test project **only if your task
  says you own them**; otherwise keep them `private`/`internal` to your folder to avoid name clashes,
  and prefix shared-sounding names with your package name.
- `RepoPaths` finds `Resources/` and `Tests/` from a test. `TempDirectory` gives a folder that
  cleans itself up. Never write outside it. Never touch the real `%LOCALAPPDATA%\Vault`, the real
  Credential Manager entry `local.vault`, or the real registry keys from a test: the Swift tests
  inject fakes for exactly this reason, and so must you.
- Tests never contact the internet. They use local fixtures, as the Swift tests do.
- Tests must pass when run alone, together, and repeatedly. No sleeps to "wait for" something:
  wait on the event, with a timeout that fails the test.

## Your report

End with a short report: what you ported (files), test results (the script's final lines),
every deviation from the Swift behaviour and why, every test not ported one-to-one, anything you
need from a shared file or the kernel, and anything you are unsure about. Say plainly if something
is unfinished or failing. A wrong "all done" costs more than an honest "this part fails".
