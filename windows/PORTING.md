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
| `UserDefaults` | The kernel class `UserDefaults` (`Data`, `String`, `Double`, `Bool`, `Set`, `RemoveObject`). `UserDefaults.Standard` lives in memory until the app attaches `preferences.json` in its data folder, so tests never touch real settings; `new UserDefaults()` replaces `UserDefaults(suiteName:)`. |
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
