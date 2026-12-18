# Vault.Core/Platform: the Win32 layer

Everything in the Swift code that calls POSIX or macOS directly (`open`, `fsync`, `link`,
`rename`, `SecItem*`, `Process`, `sandbox-exec`, `posix_spawn`, `ps`, `sysctl`, `kill`,
`NSPasteboard.changeCount`, ...) has its Windows replacement here. The ported classes
(`AtomicFileWriter`, `VaultStore`, `VaultRecovery`, `KeychainKey`, `NodeHelperProcess`,
`AccountBrowser`, `BrowserBridge`) call this layer and nothing below it.

All types are `internal` in namespace `Vault.Core`; the app and the test projects see them.
Tests: `tests/Vault.Core.Tests/Platform` (143 tests, every class name starts with `Platform`; they need the private Node runtime
`.build\tf2-runtime\node.exe` (Node 24, the one Vault ships: `scripts\prepare-tf2.ps1`) and Windows PowerShell).

## Rules that hold for every type

- **Errors.** A failed Windows call throws `PlatformException` (derived from `Win32Exception`)
  with the Windows error code. Bad arguments throw `ArgumentException`. Nothing else is thrown
  on purpose. Messages never contain a path, a target name or a command line.
- **Handles.** Every handle is a `SafeHandle`. No call leaks a handle on any path, including a
  failure half way through (tested by counting the process's handles over hundreds of calls).
- **No administrator rights** are needed for anything here.
- **Windows 10 1809 or later**, x64 and arm64. Nothing uses an API newer than that.
- **Long paths** work without any setting (`\\?\` is added internally where needed).
- **Links are never followed by accident.** Calls that change security refuse a reparse point.
- **A process is a pid plus its start time** (`ProcessIdentity`). Windows reuses pids quickly;
  every call that acts on a process checks both through one handle.

| Swift / POSIX | Here |
|---|---|
| `open(O_WRONLY\|O_CREAT\|O_EXCL\|O_CLOEXEC, 0600)` | `PlatformFiles.CreateExclusive` |
| `write` loop | `PlatformFiles.Write` |
| `fsync` + `F_FULLFSYNC` | `PlatformFiles.Flush` |
| `open(dir, O_RDONLY)` + fsync | `PlatformFiles.OpenDirectory` + `Flush`, or `FlushDirectory` |
| `Data(contentsOf:, options: .uncached)` | `PlatformFiles.ReadAllBytesUncached` |
| `link` | `PlatformFiles.CreateHardLink` |
| `rename` | `PlatformFiles.Rename` |
| `renameatx_np(RENAME_EXCL)` | `PlatformFiles.RenameNoReplace` |
| `renameatx_np(RENAME_SWAP)` | `PlatformFiles.Exchange` (not atomic, see below) |
| `unlink` | `PlatformFiles.DeleteFile` |
| `lstat`, symlink checks | `PlatformFiles.GetKind`, `FindReparsePoint` |
| `realpath`, `resolvingSymlinksInPath` | `PlatformFiles.ResolveFinalPath` |
| `st_uid == getuid()` | `PlatformFiles.IsOwnedByCurrentUser` |
| `chmod 0600/0700`, mode checks | `PlatformFiles.RestrictToCurrentUser`, `IsRestrictedToCurrentUser` |
| `SecItemAdd/CopyMatching/Delete` | `CredentialStore.Write/Read/Delete` |
| `Process` + `sandbox-exec` | `SandboxedProcess` |
| `posix_spawn` of Chrome | `DetachedProcess.Launch` |
| `ps`, `sysctl(KERN_PROCARGS2)`, `getppid` | `ProcessCatalog` |
| `kill(SIGINT/SIGTERM/SIGKILL)`, wait | `ProcessControl` |
| `NSPasteboard.changeCount` | `PlatformSystem.ClipboardSequenceNumber` |
| idle time | `PlatformSystem.MillisecondsSinceLastInput` |
| `volumeIsRemovable/Internal/...` | `PlatformSystem.GetDriveKind` |

---

## PlatformException

```csharp
try { PlatformFiles.CreateHardLink(url, previous); hasPrevious = true; }
catch (PlatformException error) when (error.IsNotFound) { hasPrevious = false; }
```

- `NativeErrorCode` (from `Win32Exception`): the Windows error. `Operation`: the Windows call
  that failed, for example `"MoveFileEx"`.
- `IsNotFound` (2, 3, 1168), `IsAlreadyExists` (80, 183), `IsAccessDenied` (5),
  `IsSharingViolation` (32, 33), `IsNotSameVolume` (17).
- `Message` is `"<system text> (<operation>, Windows error <code>)"`. The system text is in the
  language of Windows; never compare it. It names no path, so it is safe to log.

## PlatformFiles (+ PathKind, ExchangeIncompleteException)

### Writing a file the way AtomicFileWriter does

```csharp
using var descriptor = PlatformFiles.CreateExclusive(staged);          // open(O_EXCL)
using var directory = PlatformFiles.OpenDirectory(folder);
PlatformFiles.Write(descriptor, data);
PlatformFiles.Flush(descriptor);                                       // fsync + F_FULLFSYNC
if (!PlatformFiles.ReadAllBytesUncached(staged).AsSpan().SequenceEqual(data)) throw ...;
bool hasPrevious;
try { PlatformFiles.CreateHardLink(url, previous); hasPrevious = true; }
catch (PlatformException error) when (error.IsNotFound) { hasPrevious = false; }
PlatformFiles.Flush(directory);
PlatformFiles.Rename(staged, url);
PlatformFiles.Flush(directory);
// roll back:  hasPrevious ? PlatformFiles.Rename(previous, url) : PlatformFiles.DeleteFile(url);
// clean up:   try { PlatformFiles.DeleteFile(staged); } catch (PlatformException) { }
```

This exact sequence, with the staged handle open throughout as in Swift, is a test
(`HardLinkKeepsTheOldBytesWhenTheNameIsReplaced`).

| Member | Guarantees | Limits |
|---|---|---|
| `SafeFileHandle CreateExclusive(path, currentUserOnly = false)` | Creates a new file for writing; `IsAlreadyExists` when anything has the name (a link is not followed). Not inherited by children. Others may read, rename and delete the file while it is open, nobody else may write it. `currentUserOnly: true` creates it with an access list naming the user alone, atomically. | A reader of the file must allow writers while this handle is open; `ReadAllBytesUncached` does, `File.ReadAllBytes` does not. |
| `void Write(handle, data)` | Writes all bytes or throws. | Blocking. |
| `void Flush(handle)` | `FlushFileBuffers`: data and metadata written and the drive told to empty its cache. Works on file handles opened for writing and on `OpenDirectory` handles. A file system that has no such operation is not an error (Swift ignores `ENOTSUP` the same way). | Whether a drive honours the cache flush is the drive's business, as on macOS. |
| `SafeFileHandle OpenDirectory(path, followLinks = true)` | A folder handle for `Flush`. Fails (error 267) for a non-folder; with `followLinks: false` fails (error 4395) for a link. Does not block renames or deletes in or of the folder. | Needs the right to add files to the folder. |
| `void FlushDirectory(path)` | Open, flush, close. | |
| `byte[] ReadAllBytesUncached(path)` | Reads from the drive, bypassing the file cache, so a read-back proves what was stored. Works while a writer has the file open. | Falls back to a cached read where the file system cannot read uncached. |
| `void CreateHardLink(existingFile, newLink)` | `link`. `IsNotFound` when the source is missing, `IsAlreadyExists` when the link name is taken. | Same volume; NTFS/ReFS only (FAT and exFAT have no hard links: the call fails). |
| `void Rename(source, destination)` | Atomic replace of a file, written through (`MoveFileEx(REPLACE_EXISTING \| WRITE_THROUGH)`). Never copies: `IsNotSameVolume` across volumes. Never replaces a folder. A destination that is read-only, or open in a program that shares deletion, is replaced as on POSIX: holders of the old file keep reading the old bytes. | See "Rename and open files" below. |
| `void RenameNoReplace(source, destination)` | Renames a file or a folder; `IsAlreadyExists` when the name is taken. Same volume only. | A folder with an open file somewhere inside cannot be renamed (access denied). |
| `void Exchange(first, second)` | Swaps two names (files or folders). | **Not atomic**, see below. |
| `void DeleteFile(path)` | `unlink`: `IsNotFound` when missing (unlike `File.Delete`). The name disappears at once even while the file is open (if opened sharing deletion). | Fails for folders and read-only files. |
| `PathKind GetKind(path)` | `Missing`, `File`, `Directory` or `ReparsePoint`, looking at the path itself (`lstat`). | Links in the folders above are followed; use `FindReparsePoint`. Throws when Windows cannot tell (parent not accessible). |
| `string? FindReparsePoint(path, trustedRoot = null)` | First component below `trustedRoot` that is any kind of link (symlink, junction, mount point, cloud placeholder), or null. | The root itself is not examined. `ArgumentException` when the path is not inside the root. |
| `string ResolveFinalPath(path)` | `realpath`: links, junctions, `subst` drives and 8.3 names resolved; `C:\...` or `\\server\share\...` form. | The path must exist. |
| `string CurrentUserSid` | The user's SID as text. | |
| `bool IsOwnedByCurrentUser(path)` | True when the owner is the user. When Vault runs elevated Windows makes Administrators the owner of new files; that is accepted too, and only then. The path itself is checked, not a link's target. | Throws when missing. |
| `void RestrictToCurrentUser(path)` | Protected access list with one entry: the user, full control (inherited by everything inside a folder, now and later). SYSTEM and Administrators are **not** added. No-op when already exact. Refuses a link. | Members of Administrators can still take ownership; nothing without a different account can prevent that. Backup software running as SYSTEM cannot read the file. |
| `bool IsRestrictedToCurrentUser(path)` | True when every entry of the access list, inherited ones included, allows the user and nobody else. False for a link. | Throws when missing. |
| `void AllowLowIntegrityWrites(path)` | Sets the "low" mandatory label (inherited): a low-integrity child may write there if the access list lets it. | A child with the restricted token still cannot (nothing grants it write access). Refuses a link. |
| `void DenyLowIntegrityAccess(path)` | Medium label with no-read-up, no-write-up, no-execute-up, inherited by everything in a folder, now and later: low-integrity processes cannot read, list, write or run anything there, whatever the access list says. Ordinary programs are unaffected. Costs one read and changes nothing when the item already carries exactly this label. See "Protecting Vault's data folder". | **A file or folder moved in from outside the tree keeps its own (missing) label** until this is called on it. Do not put it on a folder a browser's sandboxed processes must reach (a Chrome profile). Refuses a link. |
| `void AllowLowIntegrityReads(path)` | Takes a folder (or file) out of the protection a folder above hands down: its own label, medium with no-write-up only (what an unlabelled item has anyway), inherited by everything inside. Wins over the label from above in either order of the calls, and when the label above is set anew (tested). No-op when already exact. | For the folder with the Chrome profiles only. Low-integrity processes can then read there what the access list lets them read; they still cannot write. Refuses a link. |
| `bool IsLowIntegrityAccessDenied(path)` | True when a label of medium or higher with all three "no ... up" rules applies to the item, whether its own or inherited. False for a link. | Throws when missing. |
| `void AllowRestrictedAccess(path)` | Adds one entry for the built-in Users group: read and execute, inherited by everything in a folder. This is what opens a file or folder to a child started with `RestrictedToken` (Users is the one identity such a child holds both as a group and as a restricting SID). Existing entries are kept. Opens with read access first and changes nothing when Users can already read (always under `Program Files`, and on every call after the first). Refuses a link. | **Every local account can then read the item**: use it for programs and scripts, never for user data, and never on the vault folder. Read-only: there is no way to let such a child write. The first call on a folder rewrites the access list of everything inside (1.1 s for the 4,450 files of `TF2Utility`). Fails with `IsAccessDenied` where the user may not change the access list and Users cannot read. |

### Rename and open files

Measured on NTFS, Windows 11 (test `RenameReplacesAFileThatAnotherProgramHoldsOpen` and the next one):

| The destination is ... | Result |
|---|---|
| not open, or read-only | replaced |
| open with `FILE_SHARE_DELETE` (any access, also memory-mapped) | replaced; the holder keeps the old file |
| open **without** `FILE_SHARE_DELETE` | `IsAccessDenied`, nothing changed |

And the source: if it is open at all it must be open with `FILE_SHARE_DELETE`
(`CreateExclusive` does that), otherwise `IsSharingViolation`.

So, unlike on macOS, a save can fail while another program holds the vault file open the
old-fashioned way. Consequences for the callers:

- Read vault files with `ReadAllBytesUncached`, or open them with
  `FileShare.ReadWrite | FileShare.Delete`. **Never `File.ReadAllBytes`, `File.OpenRead` or a
  default `FileStream`** on a file that `Rename` replaces: they block the replacement while open.
- Virus scanners and the search indexer normally open files sharing deletion, so they do not
  block. A program that does block makes `Rename` fail cleanly; nothing is half done, and the same
  call succeeds when the file is closed. Whether to retry is the caller's decision; the Swift
  code never needed to.
- The second attempt (POSIX semantics) exists on NTFS. On other file systems (FAT, exFAT, some
  network shares) an open destination always blocks, and `CreateHardLink` does not work at
  all: the vault folder must be on NTFS (`%LOCALAPPDATA%` is).

### Exchange is weaker than RENAME_SWAP

Windows has no atomic exchange of two names. `Exchange(a, b)` renames `a` to
`a.exchange-<32 hex digits>`, `b` to `a`, the parked item to `b`. If a step fails the earlier
steps are undone and the original `PlatformException` is thrown. If undoing fails as well,
`ExchangeIncompleteException` (an `IOException`) carries `StrandedPath`: where the item that
`a` named now is. Nothing is ever deleted.

**What the caller (VaultRecovery) must handle:** a crash or power cut in the middle leaves
`a` missing (with `a.exchange-*` next to it) or `b` missing. At start-up, look for a sibling
named `<a>.exchange-*`; if `a` is missing, rename it back to `a`; if `a` exists and `b` is
missing, rename it to `b`. On macOS neither state can occur.

### Ownership and access lists

`RestrictToCurrentUser` is the replacement for `chmod 0600/0700`, and
`IsOwnedByCurrentUser && IsRestrictedToCurrentUser` for the `st_uid`/mode check. Under
`%LOCALAPPDATA%` a new file normally inherits "user, SYSTEM, Administrators: full control",
which is what every Windows program has; use the restriction where the Swift code insists on
the mode (the bridge's files, disposable test vaults).

---

## CredentialStore, StoredCredential

```csharp
using (var stored = CredentialStore.Read(target))            // null: not found (confirmed, see below)
{
    if (stored is not null) Use(stored.Secret);              // erased when disposed
}
CredentialStore.Write(target, keyBytes, userName: "master-key", comment: "Vault");  // IsAlreadyExists if present
bool removed = CredentialStore.Delete(target);               // false: there was none
```

**The guarantee, in one paragraph.** A credential that exists is returned by the first call
to Windows (measured: under 10 ms). "Not found" is returned only after Windows said so at
eight looks spread over a quarter of a second (0.31 s by the clock). A create-only `Write`
writes only after that same confirmation, under the lock, and returns only when the secret can
be read back. `Delete` returns only when the credential has stayed away for the same time, and
deletes it again if it comes back. None of this trusts a single answer of Credential Manager,
for the reasons measured below.

- One generic credential per target name, `CRED_PERSIST_LOCAL_MACHINE` (stays on this PC, does
  not roam). Target names are compared without regard to case by Windows.
- `Read`: the secret is copied into a pinned array (never moved or copied by the garbage
  collector); the system's buffer is erased before `CredFree`. `StoredCredential.Dispose`
  erases the array. `UserName`, `Comment`, `LastWritten` are not secret.
- `Write(..., overwrite: false)` never replaces: `IsAlreadyExists` (the `errSecDuplicateItem`
  case). Windows itself has no "create only", so the confirmed check and the write run under a
  named mutex shared by all processes of the session that use this class; twelve concurrent
  creators give exactly one winner (tested). A program that calls `CredWrite` directly is not
  held back by that mutex; if one stores other bytes under the name at the same moment, the
  read-back sees it and the call fails (`IsAlreadyExists` for create-only, error 1237
  otherwise), so the caller never goes on believing that its own secret is the stored one.
  A write that cannot be read back within a second fails with error 1460.
- `Delete` fails with error 1237 when the credential has come back five times.
- `FindTargets(prefix)`: the names of the generic credentials starting with the prefix, by one
  `CredEnumerate`. For tests and clean-up only: a single look, so an empty answer proves nothing.
- Limits (measured; one less than the documented constants, which count the terminator):
  secret 1..2560 bytes (`MaximumSecretLength`), target 32766 characters, user name 512,
  comment 255. Violations are `ArgumentException` before anything is stored.
- **Weaker than the Keychain:** any program running as the user can read the credential;
  there is no per-application access list and no user-presence prompt. Low integrity does
  not hide it either (tested with `cmdkey`); only a restricted token does (tested with `cmdkey`
  under the helper's exact confinement), see `SandboxedProcess`. The data is encrypted with the user's logon secret (DPAPI), so another
  user or an offline copy of the disk cannot read it without the user's password.
- Tests must use random target names, never `local.vault`, write a handful of entries at
  most, and remove them with `PlatformTestSupport.RemoveCredential` (it deletes, checks by
  enumeration, repeats, and fails the test if the entry cannot be removed).

### What Credential Manager really guarantees (measured; do not repeat the experiment)

On the development PC (Windows 11 build 26300, User Account Control off, so every process of
the user has the same token and `klist sessions` shows a single logon session: different
elevation is **not** involved), four processes at once each looped for 20 seconds over fresh,
unique target names: read (absent), `CredWrite`, `CredRead`, create-only write (must be
refused), `CredRead`, `CredDelete`, `CredRead`. About 104,000 calls in all.

| Observed | Details |
|---|---|
| "Not found" for a credential that exists | Right after its own successful `CredWrite`, a process got `ERROR_NOT_FOUND` (1168) from `CredRead` **and** from `CredEnumerate` with the name as filter (so enumeration is no confirmation). Repeated looks found it 5 ms later early in the run, and between 20 and 100 ms later when the store had grown to some hundreds of entries. Never longer than that in this run. |
| A create-only write over an existing credential | The consequence with the old code: its check read "not found", it wrote, and the first secret was gone. |
| `CredDelete` answers "not found" for a credential that exists | The credential stayed. |
| Deletes that reported success and did not hold | The loops deleted everything they created and about ten deletes reported failure, yet about 1,800 credential files were left in `%LOCALAPPDATA%\Microsoft\Credentials`. |
| The store fills up | With about 1,000 credentials listed, every `CredWrite` of every program failed with `ERROR_NOT_ENOUGH_MEMORY` (8) until the leftovers were deleted, which took 0.6 s per credential at that size. |
| One process alone | 5,000 calls, no anomaly. Two copies of this test project started together: one `Read` returned null right after a successful `Write` (`PlatformCredentialStoreTests`), which is how the fault first showed. |
| With this class as it is now | Four processes, 240 calls on eight fixed names: no anomaly, nothing left behind. A create takes 0.32 s, a read of an existing credential 0 to 7 ms, a delete 0.31 s, a read of an absent one 0.31 s. |

Not measured: whether `CRED_PERSIST_ENTERPRISE` behaves differently (it would let the key
roam to other PCs, which Vault must not do, and a comparison needs the same thousands of calls
on the user's real store); a second logon session of the same user (none can be made on this
PC); other Windows builds. The cause inside Windows is not known; the pattern (wrong answers
for milliseconds, only with several processes, longer with more entries) fits a store that is
re-read as a whole when another process changes it.

What follows for the callers:

- **The window is a judgement, not a proof.** 250 ms is two and a half times the longest gap
  seen. Windows offers no call that creates only if absent, so no caller can do better than
  look repeatedly; a credential hidden for longer than the window would still be overwritten
  by a create-only write. `VaultStorage.Open` already refuses to create a key when vault files
  exist, which is the stronger guard for the master key.
- **A missing master key must never be acted on automatically.** `Read` returning null now
  means "absent at eight looks", but the app should still treat "vault files exist, key not
  found" as something to try again, and offer recovery or reset only on the user's request.
- **Never hammer the real store from tests.** The tests of the behaviour above run against a
  store in memory that gives the measured wrong answers (`UnreliableStore` in
  `PlatformCredentialStoreTests`).

---

## WindowsCommandLine, ChildEnvironment

```csharp
string line = WindowsCommandLine.Build(chrome, ["--user-data-dir=" + folder, url]);
IReadOnlyList<string> argv = WindowsCommandLine.Split(line);   // [chrome, "--user-data-dir=...", url]
var environment = ChildEnvironment.FromCurrent(ChildEnvironment.DesktopNames,
    new Dictionary<string, string> { ["TZ"] = "UTC" });
```

- `Build` quotes so that a program using `CommandLineToArgvW` or the Microsoft C runtime sees
  exactly the given strings: spaces, quotes, trailing backslashes, empty strings, any Unicode
  (a 10,000-case fuzz test and a real Node child confirm it). `Quote` does one argument.
  `ArgumentException` for NUL, a quote in the program path, or more than `MaximumLength`
  (32766) characters.
- `Split` is `CommandLineToArgvW`. An empty or blank line gives an empty list (the raw API
  would return the current program's path).
- **cmd.exe and batch files do not parse this way.** Never build a `cmd /c` line with it from
  values you do not control.
- `ChildEnvironment.SystemNames` (`SystemRoot`, `windir`, `SystemDrive`) is the least a
  Windows program needs: without `SystemRoot`, sockets and crypto fail, and Node 24 does not
  start at all (it aborts with `Assertion failed: ncrypto::CSPRNG(nullptr, 0)`; tested). The
  Swift helper runs with an empty environment; on Windows give it `FromCurrent(SystemNames)`.
- `ChildEnvironment.DesktopNames` is the counterpart of the Swift list
  `HOME, USER, LOGNAME, TMPDIR, PATH, LANG, LC_ALL` for Chrome.
- `FromCurrent(names, extra)` copies those of Vault's variables that are set and adds `extra`
  (which wins). Names are case-insensitive, as in Windows. Two names differing only in case,
  an empty name, `=` in a name or NUL anywhere are refused when the process is started.
- Never put a secret into an argument or a variable: both are readable by every program of
  the user (that is what `ProcessCatalog.CommandLine` does).

---

## SandboxedProcess, SandboxedProcessOptions, UserInterfaceRestriction

```csharp
PlatformFiles.AllowRestrictedAccess(nodePath);                     // see "What Node needs"
PlatformFiles.AllowRestrictedAccess(scriptFolder);
using var helper = SandboxedProcess.Start(new SandboxedProcessOptions
{
    Executable = nodePath,
    Arguments = ["--preserve-symlinks", "--preserve-symlinks-main", scriptPath],
    WorkingDirectory = scriptFolder,
    Environment = ChildEnvironment.FromCurrent(ChildEnvironment.SystemNames),
    DiscardStandardError = true,
});
if (!helper.TryWriteStandardInput(line)) helper.Kill();            // Swift: write failed -> cancel()
int read = await helper.StandardOutput.ReadAsync(buffer);          // returns what is there; 0 at the end
int exitCode = await helper.Exited;
```

**Options** (defaults are the strictest): `Executable` and `WorkingDirectory` (full paths),
`Arguments`, `Environment` (the whole environment; nothing of Vault's is inherited),
`LowIntegrity = true`, `RestrictedToken = true`, `SingleProcess = true`,
`UserInterface = WhenAvailable`, `DiscardStandardError = false`.

**Members:** `ProcessId`, `Identity`, `UserInterfaceRestricted`, `StandardInput`,
`StandardOutput`, `StandardError` (null when discarded), `Exited`, `IsRunning`,
`TryWriteStandardInput`, `CloseStandardInput`, `Kill`, `Dispose`, `QueryJobLimits` (the job's
limits as Windows reports them, for tests); constants `KilledExitCode` (-1) and
`PipeBufferSize` (65536).

Guarantees:

- The child receives exactly the argument list, exactly the environment, the working folder,
  and three pipes. **Only those three handles are inherited**
  (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`), whatever else in Vault is inheritable (tested with a
  control that shows the probe works).
- The child is created inside a new job object (`PROC_THREAD_ATTRIBUTE_JOB_LIST`): it never
  runs an instruction outside it. The job kills everything in it when its handle is closed,
  which happens on `Dispose` **and when Vault ends in any way, a crash included**.
- No window and no console window appears.
- `StandardOutput`/`StandardError` reads return as soon as bytes are available and return 0
  at the end for any reason (child closed it, exited, was killed, object disposed). They throw
  only for the caller's own cancellation. 12 MB on both at once does not deadlock (tested).
- `StandardInput.WriteAsync` waits while the pipe is full. `TryWriteStandardInput` never
  waits: false means the pipe is full (the child is not reading), or the child closed its
  input or exited, or the input was closed here. After false, part of the data may be in the
  pipe: treat the child as lost, as the Swift code does. The pipe holds 65536 bytes.
- `CloseStandardInput()`: the child reads end of file after every byte already written.
- `Exited` always completes, with the exit code; never faults. After `Kill`/`Dispose` it is
  `KilledExitCode` unless the child had already exited.
- `Kill()` ends the whole job at once. **There is no SIGTERM** for a windowless process: the
  Swift code's "terminate, then SIGKILL after a second" becomes "close its input if it should
  finish by itself, then `Kill`".
- `Start` either returns a running child or throws, having released everything; a child that
  was created but could not be handed over is killed.

### Exactly what the confinement stops, and what it does not

Every line marked "tested" is tried by the real `node.exe` 24 under the real options, and
where it matters also by a plain Win32 tool of Windows (`cmdkey.exe`, `reg.exe`) started in
Node's place, so that the refusal is shown to be Windows' and not Node's
(`PlatformSandboxedProcessTests`, and `HelperConfinementTests` for the helper's exact options).

| Setting | Stops | Does not stop |
|---|---|---|
| Job, always | Outliving Vault (kill on close). Crash dialogs (the child just ends). Leaving the job: neither breakaway flag is set (read back from Windows in a test). | |
| `SingleProcess` | Starting any other process directly: the job holds one process, the second `CreateProcess` fails (tested with Node's `spawn` of itself and of a system tool, with a control that starts both when the limit is lifted). | Asking a system service to start one (Task Scheduler, WMI, COM servers). The restricted token closes most of those doors, not provably all. |
| `LowIntegrity` | Tested: writing, appending, deleting, renaming or creating anything in the user's folders, except where a folder is labelled low (`%USERPROFILE%\AppData\LocalLow`, and folders marked with `AllowLowIntegrityWrites`); writing the user's registry; opening Vault (or any normal program) with the right to end it; reading anything in a folder protected with `DenyLowIntegrityAccess`. By the design of Windows, not tested here: injecting into normal programs, sending them window messages that change state. | **Reading**: a low-integrity process reads every file the user can read, lists the user's registry, and sees the user's Credential Manager entries (all tested). It can open another low-integrity process of the user (tested). Network access of any kind. |
| `RestrictedToken` | Tested: reading, listing or even examining (`stat`) the user's files and folders: the profile, `AppData\Local` and `Roaming`, Documents, the temporary folder; reading or writing the user's registry hive; **listing or reading the user's stored credentials**; writing anywhere at all: its own folder, `LocalLow`, `ProgramData`, `%SystemRoot%\Temp`, a folder opened with `AllowRestrictedAccess` and labelled low; opening Vault, or another sandboxed child, as a process. All privileges but the one for walking folders are removed, and the Administrators group is switched off also when Vault runs elevated (read back from the token in a test). | Network access (a loopback connection is tested to work). Reading what Windows opens to every local account: the system folders, `Program Files`, `HKEY_LOCAL_MACHINE`, and what was opened with `AllowRestrictedAccess` (tested: `win.ini` and such a folder are readable). |
| `UserInterface` | Tested: reading the clipboard, using other programs' window handles. Per the Windows documentation also: writing the clipboard, global atoms, display settings, system parameters, logging off or shutting down, other desktops (all eight limits are read back from Windows in a test). | Nothing more. **Not available when Vault itself runs inside a job** (some launchers, CI runners and debuggers do that): Windows refuses these limits on a nested job. `WhenAvailable` then starts without them and `UserInterfaceRestricted` is false; `Required` throws error 50. |

Nothing more can be had from the job: it already has the one-process limit, kill on close, "die
on unhandled exception", no breakaway and every user-interface limit there is. Process
mitigation policies (no child processes, no extension points, only signed images) were looked
at and not added: the job already stops child processes, and the others are untested with
Node. They would be a further layer, not a replacement.

### The restricted token, part by part

`CreateRestrictedToken` on a copy of Vault's own token; no administrator rights are needed.
Windows checks every access of such a child twice, once as usual and once against the
"restricting" identities, and both checks must pass.

| Part | What it is for |
|---|---|
| All privileges removed (`DISABLE_MAX_PRIVILEGE`) | Only "bypass traverse checking" is left, which every program has and which lets the child reach its script folder through folders it cannot list. |
| Administrators: deny only | The child never acts as an administrator, also when Vault was started elevated. |
| **The user's own identity: deny only** | Closes, in the ordinary check, everything that is granted to the user alone: the profile, `HKEY_CURRENT_USER`, the user's other processes. Without this the registry hive stays readable, because Windows grants the RESTRICTED identity read access there (measured: `reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Run` listed the entries under the earlier token, and is refused now). Kept enabled only for a token without a logon-session identity (none is known among a user's own programs), which would otherwise have nothing for the default access list. |
| Restricting identity: Users | The system libraries and `Program Files` are open to this group. Without it no program starts (status `0xC0000135`, a library not found). It is also the identity `AllowRestrictedAccess` grants to. |
| Restricting identity: RESTRICTED | Without it no program starts either (`0xC0000022`, access denied; with Everyone in its place `0xC0000142`). Which object needs it was not identified. |
| Restricting identity: one made up for this child (`S-1-0-<128 random bits>`) | Names the child in its default access list (next line) without naming anything else: no access list anywhere contains it. Because it is new for every child, one sandboxed child cannot open another (tested). |
| Default access list: the logon session, SYSTEM, the made-up identity | Windows stamps this list on the child's own process, threads and token and on what the child creates. The logon session passes the ordinary check, the made-up identity the restricting one. **This is what lets Node 24 start**, see below. Administrators and the user are not named. A token that is only lowered to low integrity (not restricted) gets a list too: the user, SYSTEM and the made-up identity, never Vault's own list (see below). |
| Low integrity level | The second, independent barrier against writing, and the one `DenyLowIntegrityAccess` relies on. |

Left out on purpose, though the earlier token had them in the restricting list: **Everyone**
(Node does not need it, and with it the child could read every file that names Everyone:
tested with such a folder, which is now closed) and **the logon session** (not needed; Windows
names it in the access lists of the session's own objects, such as the window station and the
desktop). Package
(AppContainer) identities cannot be used here: `CreateRestrictedToken` refuses them (error 87).

Against the alternative of low integrity alone (`RestrictedToken = false`), measured with the
same programs: low integrity alone reads the whole profile and every file of the user, lists
`HKEY_CURRENT_USER`, lists the Credential Manager entries, writes in `AppData\LocalLow` and can
open the user's other low-integrity processes. The restricted token refuses each of these, and
nothing was found that it opens and low integrity alone does not. The restricted token is
therefore the default and what the helper runs with.

### Compared with the macOS profile

The Swift helper runs under `sandbox-exec` with: `deny default`; read Node, the script folder,
`/usr/lib`, `/System/Library`; examine (not read) any file; connect only to
`localhost:<relay port>`; no inbound connections; no writes; execute only Node itself.
`NodeHelperProcess` adds Node's own permission model (`--permission --allow-fs-read=<script
folder>`) on top of the Windows confinement; the last column says what that layer adds.

| | macOS profile | Windows (operating system) | Node's permission model on top |
|---|---|---|---|
| Read the user's files (profile, documents, other programs' data, Vault's data folder) | Refused; names, sizes and dates are visible | Refused, examining included (tested) | Refused |
| Read Vault's data folder | Refused | Refused twice: by the token, and by `DenyLowIntegrityAccess` even for a child without the restricted token (tested) | Refused |
| Read what every local account may read (Windows folders, `Program Files`, parts of `ProgramData`, `HKEY_LOCAL_MACHINE`) | Only the system libraries | **Allowed** (tested: `win.ini`) | Refused for files (tested); the registry is not reachable from Node's API |
| Write a file anywhere | Refused | Refused everywhere (tested, list above) | Refused |
| The user's stored secrets (Keychain / Credential Manager) | Refused | Not visible (tested with `cmdkey.exe` and a credential made by the test) | No API |
| The user's settings (`HKEY_CURRENT_USER`) | Refused | Read and write refused (tested with `reg.exe`) | No API |
| Start a program | Only Node itself | None at all (tested) | Refused (tested) |
| Open Vault or another helper as a process | Refused | Refused (tested) | |
| Clipboard, other programs' windows | Refused | Refused (tested, when Vault is not itself in a job) | |
| **Connect to the network** | **Only the relay's loopback port** | **Not confined** (tested: another loopback port answers) | Not confined (Node 24 has no network permission) |
| Accept connections | Refused | Not confined by this layer | Not confined |
| Outlive Vault | Vault stops it | Impossible: the job ends with Vault, a crash included | |

**Weaker than macOS**, plainly:

- **The network is not confined at all.** The helper can connect to anything the user can,
  not only to the relay. What was tried or ruled out: Windows has no per-process network rule
  without administrator rights (a Windows Firewall or WFP rule needs them); an AppContainer
  would cut the network, but it cannot reach a loopback server without an administrator's
  loopback exemption, and the relay is a loopback server; AppContainer identities cannot be
  added to a restricted token (`CreateRestrictedToken` refuses them); Node 24 has no switch
  for it. What remains is what the Swift code also relies on: the helper is given no proxy
  credentials, and the relay admits only the Steam hosts.
- **Files that every local account may read stay readable to the operating system.** For the
  helper Node's permission model closes them (tested), but that is Node's promise, not
  Windows'. Nothing of the user's is in that set.
- **The helper's own files are readable by the other accounts of the PC** where they are
  installed inside the profile, because `AllowRestrictedAccess` grants the Users group. They
  are the same for every installation and hold no secret; under `Program Files` this is the
  normal state.

Stronger than macOS: a file's existence, size and dates cannot be examined either; no program
at all can be started; the helper cannot outlive Vault.

### Protecting Vault's data folder

The restricted token already keeps the helper out of `%LOCALAPPDATA%\Vault`. The label is the
second lock: it holds for any low-integrity process, also for a child started without the
restricted token and for other programs' sandboxed processes (a browser's renderer). The app
must make exactly these calls:

1. **At every start, once the data folder exists and before the first helper or browser is
   started** (`VaultStore`, right after it creates or finds its folder):
   `PlatformFiles.DenyLowIntegrityAccess(dataFolder)`. The first call labels the folder and
   everything in it; every later call reads one label and returns.
2. **Right after it, when the folder with the Chrome profiles exists** (`<data folder>\Browser`
   in the Swift layout), and again whenever that folder is created:
   `PlatformFiles.AllowLowIntegrityReads(browserFolder)`. Chrome's sandboxed processes run at
   low integrity or below and must reach the profile; without this call the profile inherits
   the protection. The order of the two calls does not matter and repeating them is free
   (tested, also with a real low-integrity process, which then reads the folder taken out,
   cannot write there, and is kept out of the rest).
3. **After moving a file or folder into the data folder from outside** (restoring a backup
   that was written elsewhere, importing by `MoveFile`): `DenyLowIntegrityAccess(movedItem)`.
   Windows keeps the labels of what it moves, so such an item arrives unprotected, and call 1
   does not repair it because the folder itself is already labelled. Better: create or copy
   inside the tree, as `AtomicFileWriter` does. A copy is a new file and inherits.

Nothing else is needed: files and folders created inside inherit the label however they are
created, also with an access list of their own (`CreateExclusive(currentUserOnly: true)`), and
it stays through `Rename` over an existing file, `CreateHardLink`, `RenameNoReplace`,
`Exchange` and `RestrictToCurrentUser` (test
`DenyLowIntegrityAccessCoversATreeThroughEveryWayVaultWritesItsFiles`; the staged file of
`AtomicFileWriter` must be created inside the tree, as it is). `IsLowIntegrityAccessDenied`
lets the app or a test verify any item. **Never call `AllowRestrictedAccess` on the data
folder or anything in it.**

### What Node needs to start with the default options

Measured with the private Node 24.20.0 (`PlatformTestSupport.StartNode`,
`RestrictedChildReachesOnlyWhatWasOpenedToIt`, `ChildRunsWithAnEmptyEnvironment`):

1. **A token the child can open itself.** Node 24's OpenSSL (3.5) gets its random seed
   through `CryptAcquireContext`, and that call opens the process's own token. Windows builds
   the access list of a new process's token from the *default access list* of the token it
   was started with. When Vault runs elevated, or on a PC with User Account Control switched
   off, that list names the user, Administrators and SYSTEM, and none of them passes the
   restricting check: the child could not open its own token, `CryptAcquireContext` failed
   with "access denied" (5), OpenSSL had no seed and Node aborted before running any script
   with `Assertion failed: ncrypto::CSPRNG(nullptr, 0)`. Observed, not guessed: under the
   earlier token every other random source worked (`ProcessPrng`, `RtlGenRandom`,
   `BCryptGenRandom`), `OpenProcessToken` on the child itself failed with 5, and granting the
   single right `TOKEN_QUERY` on the child's token to one restricting identity made Node 24
   start, while the same grant on its process or threads did not. Started from a standard
   user's token (simulated), the earlier token worked, because there the default list names
   the logon session. Node 20 never failed: its OpenSSL uses `BCryptGenRandom`, which opens
   nothing. `SandboxedProcess` now sets the default access list itself (table above), so the
   child can open its own token wherever Vault runs.
   The same holds for a child that is only at low integrity. With User Account Control off,
   Vault's own default list names Administrators (deny-only in the child), SYSTEM and the logon
   session with read and execute only. A low-integrity child that inherited it could not open
   its own process and token fully, and every program, `cmd.exe` included, ended at once with
   `STATUS_DLL_INIT_FAILED` (0xC0000142). So `SandboxedProcess` sets the list for every child
   token. Tests run from Git Bash did not show this, because MSYS puts the user into the default
   list of every process it starts.
2. `Environment = ChildEnvironment.FromCurrent(ChildEnvironment.SystemNames)`. Without
   `SystemRoot` Node 24 fails with the same assertion whatever the token is (tested; the
   reason inside Windows was not traced further). A loopback TCP connection works (tested).
   `os.tmpdir()` is `C:\WINDOWS\temp`, where the child cannot write; it has no writable place.
3. `PlatformFiles.AllowRestrictedAccess(scriptFolder)` (the folder with the script and its
   `node_modules`) and `AllowRestrictedAccess(nodePath)`. Without the first: "Cannot find
   module". Under `Program Files` both calls change nothing and cost one read each. Inside the
   profile the first call on the script folder rewrites the access list of every file in it:
   1.1 s for `TF2Utility` (4,450 files) on the development PC. `NodeHelperProcess` makes both
   calls before every start, so that first start pays for it on the calling thread; an
   installer or the app's start-up can make the same calls earlier, off the user-interface
   thread.
4. The switches `--preserve-symlinks --preserve-symlinks-main` before the script. Without
   them Node examines every folder above the script to resolve links and fails with
   `EPERM ... lstat 'C:\Users\<name>'`, because those folders are closed to it.
5. Node cannot start another program when its own environment has no `PATH` (it reports
   `ENOENT` before even asking Windows). This is irrelevant for the helper (which must not
   start anything) but explains the error if someone tries; the test that shows Windows
   refusing a second process adds a `PATH` for this reason.
6. The child has no console. A program that insists on one (PowerShell, cmd) does not start
   with `RestrictedToken`: use `RestrictedToken = false` for such tools. `reg.exe` and
   `cmdkey.exe` do start (the tests use them).

### Start times of the helper

Measured on the development PC (Ryzen 5 PRO 4650G, NVMe disk, Microsoft Defender real-time
protection on) with `NodeHelperProcess` exactly as Vault uses it, from the start call until the
script's first answer to a request it refuses at once:

| | `login.cjs` | `worker.cjs` |
|---|---|---|
| First start after `TF2Utility` and `node.exe` were copied to a new folder (3 runs each) | 4.7 to 6.4 s | 5.6 to 6.8 s |
| ... of which the start call itself (opening the folder to the helper, see point 3) | 1.1 s | 1.1 s |
| The other script right afterwards (Node already examined by the antivirus, its modules not yet) | 0.8 s | 1.8 to 2.2 s |
| Later starts (10 runs): median, slowest | 0.76 s, 1.12 s | 0.91 s, 1.34 s |
| Later starts while the rest of `Vault.Core.Tests` (1,271 tests) ran in parallel (23 and 22 runs): median, slowest | 0.76 s, 1.74 s | 0.91 s, 1.55 s |
| Later starts while two copies of that run went on at once (31 runs each): median, slowest | 0.82 s, 1.86 s | 0.99 s, 2.56 s |

So a first start costs five to seven seconds here and would cost more on a slower disk or
with a slower antivirus; later starts cost under a second, and load from other work does not
bring them near five seconds. The helper tests with 5-second limits are protected by the
warm-up in `HelperCollection` for this reason, and the collection was left to run beside the
others. The numbers for a start from a cold disk cache
(after a restart of the PC) were not measured.

Other things a caller must know:

- All of Vault's child processes should be started through this folder's API. Another
  `CreateProcess(bInheritHandles: TRUE)` in the same process (`System.Diagnostics.Process.Start`
  does that) could, in the short moment a `SandboxedProcess` is being started, inherit the
  child's ends of the pipes; the streams would then not end when the child does. `Exited` is
  not affected and is the authority on whether the child is gone.
- Do not call `TryWriteStandardInput` while a `StandardInput.WriteAsync` is in flight.
- `Dispose` is the only clean-up needed. It kills the child and waits until it is gone (at
  most five seconds), so the child's working folder can be deleted as soon as it returns;
  `Exited` still completes afterwards. `Kill` does not wait: await `Exited` after it.

---

## DetachedProcess

```csharp
ProcessIdentity chrome = DetachedProcess.Launch(chromePath, arguments,
    ChildEnvironment.FromCurrent(ChildEnvironment.DesktopNames), workingDirectory: null);
```

- Explicit arguments and environment, as above. `workingDirectory: null` starts in Vault's
  current folder (what `posix_spawn` does).
- **Not tied to Vault's lifetime:** no job of Vault's, no handle kept. The identity returned
  is that of the program itself (pid and start time).
- **Inherits no handle** (tested the same way as for the sandbox), has no standard streams of
  Vault's, and shows no console window. A new process group, like `POSIX_SPAWN_SETPGROUP`.
- If Vault runs inside a job that allows leaving it, the child starts outside
  (`CREATE_BREAKAWAY_FROM_JOB`); if the job forbids it, Windows answers "access denied" and
  the launch is repeated without the flag. The child then lives in that job and shares its
  fate; nothing can be done about that from inside.
- The child's parent id is Vault's pid; that is only a number and gives Vault no power over it.
- Errors: `IsNotFound` for a missing program, `IsAccessDenied` for something that is not a
  program, `ArgumentException` for relative paths.

---

## ProcessIdentity, ProcessEntry, ProcessDetails, ProcessCatalog

```csharp
foreach (var entry in ProcessCatalog.List(ProcessDetails.All))
    if (string.Equals(entry.ExecutablePath, chromePath, StringComparison.OrdinalIgnoreCase)
        && entry.Arguments() is { } argv && argv.Contains("--user-data-dir=" + folder)) ...

// BrowserBridge: who started me? Chrome starts a native messaging host through cmd.exe
// (accept Chrome one or two steps up).
var self = ProcessCatalog.Current();
var shell = ProcessCatalog.Parent(self, ProcessDetails.ExecutablePath);          // cmd.exe
var browser = shell is null ? null : ProcessCatalog.Parent(shell, ProcessDetails.All);
```

- `List(details)`: the current user's running processes from one snapshot: id, verified
  parent id, executable name, start time, and on request full path and command line.
  Processes of other users, protected ones and exited ones are simply absent.
- `ProcessEntry.ParentProcessId` is 0 unless the parent is in the same list and did not start
  after the child (a child cannot be older than its real parent: if it is, the pid was
  reused). `ClaimedParentProcessId` is what Windows recorded, unverified.
- `Find(pid)`, `Find(identity)`, `Parent(entry)`, `Current()`, `Identify(pid)`,
  `IsRunning(identity)`, `CommandLine(pid)`, `Arguments(pid)`, `ExecutablePath(pid)`.
  **Null (or false) for: no such process, exited, another user's, access denied. Never an
  exception.** `Parent` applies the same start-time rule; call it repeatedly to walk up.
- A pid that is not exactly a process's id names nobody (Windows itself would round `1001`
  down to process `1000`; here it does not).
- Command lines come from `NtQueryInformationProcess(ProcessCommandLineInformation)`
  (Windows 8.1 and later, so always present on supported systems). There is no PEB-reading
  fallback: when the query fails the answer is null.

Limits:

- **A command line is what the process holds in its own memory.** A program can rewrite it.
  It identifies a well-behaved program (Chrome) and proves nothing about a hostile one.
  `ExecutablePath` and the start time come from the kernel and can be trusted.
- `argv[0]` on Windows is whatever the starter wrote, not necessarily a full path. The Swift
  test `arguments.first == executable.path` becomes a case-insensitive comparison of
  `ExecutablePath`.
- Start times are wall-clock times. If the system clock is set back while Vault runs, the
  "parent is older" rule can reject a real parent (never accept a false one).
- Between `List` and acting on an entry the process may exit: always act through the entry's
  `Identity`, which the acting call re-checks.

---

## ProcessControl (+ TopLevelWindow, EndSessionReason, EndSessionResult, TerminateOutcome)

The building blocks for closing a browser; the caller decides the sequence. What replaces the
Swift `SIGINT`, wait, `SIGTERM`, wait, `SIGKILL`:

```csharp
var result = await Task.Run(() => ProcessControl.RequestEndSession(chrome, TimeSpan.FromSeconds(5)));
var left = await ProcessControl.WaitForExitAsync([chrome], TimeSpan.FromSeconds(10));
if (left.Count > 0) { _ = ProcessControl.PostClose(chrome); left = await ProcessControl.WaitForExitAsync(left, TimeSpan.FromSeconds(5)); }
foreach (var stubborn in left) _ = ProcessControl.Terminate(stubborn);
```

| Member | What it does | Limits |
|---|---|---|
| `TopLevelWindows(identity)` | Handle, visibility and class name of every top-level window of that process, hidden ones included. Empty when gone. | Only windows on Vault's own desktop. |
| `ForegroundProcessId()` | Pid owning the window the user works in, or null. | |
| `RequestEndSession(identity, timeout, reason = Logoff)` | What Windows does at sign-out: `WM_QUERYENDSESSION` to every top-level window, then `WM_ENDSESSION`. If any window answers no, all are told the session is **not** ending (`EndSent` false), as Windows does. A browser saves its session and exits by itself afterwards. Returns counts: `Windows`, `Agreed`, `Refused`, `Unanswered`, `EndSent`. | **Blocks the calling thread up to `timeout`** (the budget for the whole call): run it with `Task.Run`, never on the UI thread. A hung window uses up the budget and counts as unanswered; windows not reached in time are still told, without waiting. A process without windows gives all zeros and `EndSent` false. Does not wait for the exit. |
| `PostClose(identity, includeHidden = false)` | Posts `WM_CLOSE` (the close button) to the visible windows; returns how many. Never waits. | The program may ask the user or ignore it. |
| `WaitForExitAsync(identities, timeout, token)` | Completes when all have exited or the time is up; returns those still running (empty: all gone). A reused pid counts as exited. Cancellation throws `OperationCanceledException`. | A process Vault may not even open for waiting is watched by polling every 50 ms. |
| `Terminate(identity, exitCode = 1)` | Ends exactly that process at once (`SIGKILL`). `Terminated`, `NotRunning` (gone, or the pid now belongs to another process, which is left alone) or `Refused`. | The process gets no chance to save. Children of it are not ended. |

- Every call that takes a `ProcessIdentity` verifies pid and start time through a handle it
  holds while acting, so a reused pid is never messaged or killed.
- Messages are sent only to windows that still belong to the process at that moment.
- There is no `SIGINT` on Windows for a windowed program. `RequestEndSession` is the closest
  thing to it for Chrome (it is what makes Chrome write its session and exit cleanly).

---

## PlatformSystem, DriveKind

```csharp
uint changeCount = PlatformSystem.ClipboardSequenceNumber();      // NSPasteboard.changeCount
long? idle = PlatformSystem.MillisecondsSinceLastInput();
if (PlatformSystem.GetDriveKind(path) is DriveKind.Removable or DriveKind.Network) ...
```

- `ClipboardSequenceNumber`: changes whenever any program changes the clipboard. 0 when the
  process has no clipboard (a service session). 32 bits; compare for equality only.
- `MillisecondsSinceLastInput`: time since the last key or mouse input in this session; null
  when Windows cannot tell. Wraps after 49.7 days without input.
- `GetDriveKind(path)` (the path need not exist): `Fixed`, `Removable`, `Network`, `Optical`,
  `RamDisk`, `Unknown`. `\\server\share` and `\\?\UNC\` paths are `Network` by their form,
  without contacting anything. A disk that Windows calls fixed is `Removable` when it sits on
  a USB, FireWire, SD or MMC bus. Never throws for a missing drive (`Unknown`).
  Limits: Thunderbolt and eSATA disks look built in (`Fixed`); a volume mounted in a folder
  is judged by `GetDriveType` only.

---

## PlatformNative and the handle types

`PlatformNative` holds the `[LibraryImport]` declarations, constants and structures, plus
`ExtendedPath` and `FromFileTime`. `SafeKernelHandle` (CloseHandle), `SafeLocalMemoryHandle`
(LocalFree) and `SafeProcThreadAttributeList` own what their names say. They are plumbing:
use the types above, and add a declaration here rather than a `DllImport` elsewhere.
Structure sizes are asserted in `NativeStructuresHaveTheSizesWindowsExpects`.

---

## Notes for each ported class

- **AtomicFileWriter**: the sequence at the top of the `PlatformFiles` section. Close the
  staged handle before the final clean-up; read back with `ReadAllBytesUncached`.
- **VaultStore**: read vault files through `ReadAllBytesUncached` (or share deletion), see
  "Rename and open files". Make the calls listed under "Protecting Vault's data folder":
  `DenyLowIntegrityAccess(dataFolder)` at every start, `AllowLowIntegrityReads` on the folder
  with the Chrome profiles, `DenyLowIntegrityAccess` on anything moved in from outside.
- **VaultRecovery**: `RenameNoReplace` for `RENAME_EXCL`; `Exchange` for `RENAME_SWAP` plus
  the start-up repair described under "Exchange is weaker". Directory durability:
  `FlushDirectory`.
- **KeychainKey**: `CredentialStore` as shown; erase or dispose every `StoredCredential`.
- **NodeHelperProcess**: `SandboxedProcess` with the defaults (`NodeHelperProcess.SandboxOptions`
  is the one place that says so, and the tests start their probes from it) and the points
  under "What Node needs", plus Node's permission model. The 4096-byte read loop maps to `StandardOutput.ReadAsync`; the non-blocking
  write to `TryWriteStandardInput`; `cancel()` to `Kill()`/`Dispose()`. The Swift sandbox
  profile file has no counterpart (nothing to write or delete).
- **AccountBrowser**: `DetachedProcess.Launch` with `DesktopNames` plus whatever the Swift
  code adds; `ProcessCatalog.List(ProcessDetails.All)` instead of `ps`; the close sequence
  under `ProcessControl`. Chrome starts several processes: collect every entry whose path is
  Chrome's and whose arguments name the profile folder, and wait for all of them.
- **BrowserBridge / native messaging host**: walk two parents up (cmd.exe is in between) and
  compare `ExecutablePath`; check the bridge's files with `GetKind`, `FindReparsePoint`,
  `IsOwnedByCurrentUser`, `IsRestrictedToCurrentUser`.

## What the tests could not exercise on the development PC

- **A second volume.** The PC has one drive, so `IsNotSameVolume` for `Rename`,
  `RenameNoReplace` and `CreateHardLink` was never observed; the test runs its checks only
  where a second writable volume exists. The behaviour rests on `MoveFileEx` being called
  without `MOVEFILE_COPY_ALLOWED`.
- **Vault inside a job.** The test runner was not in a job, so the branch
  "`UserInterface` not available" and `DetachedProcess`'s second attempt (no breakaway) were
  not run. Both are a few lines. The test for the first is written and runs where it applies;
  for the second, the Windows behaviour it relies on (error 5 with the breakaway flag inside a
  job that forbids it, success without) is tested from inside a sandboxed child.
- **`TerminateOutcome.Refused`**: needs a process of the user that Vault may not end (an
  elevated one), which cannot be made without administrator rights.
- **Vault started by a standard user, or not elevated.** This PC has User Account Control
  switched off: every program of the user runs elevated at high integrity, and there is no
  other kind of session to start a test from. All confinement tests therefore ran with an
  elevated parent, the case in which Node 24 used to fail. The not-elevated case was only
  simulated by hand (a parent token made with `LUA_TOKEN` at medium integrity, whose default
  access list names the user, SYSTEM and the logon session): Node 24 started under the final
  token and `HKEY_CURRENT_USER` was refused there too. It is not covered by an automated test.
- **Chrome with its profile inside a protected data folder.** That `AllowLowIntegrityReads`
  restores exactly the state of an unlabelled folder is tested, with a real low-integrity
  process as well; Chrome itself was not run against it.
- **Windows 10 1809, arm64, FAT/exFAT/network drives**: nothing here was run on them.
- **Removable and network drives** for `GetDriveKind`: none attached; the bus-type rule for
  USB disks is untested.
