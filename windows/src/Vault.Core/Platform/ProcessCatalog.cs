using System.Runtime.InteropServices;

namespace Vault.Core;

/// <summary>
/// A process id together with the moment that process started. Windows reuses process ids, so an
/// id alone can come to name an unrelated program; the pair never does. Compare identities, not ids.
/// </summary>
internal readonly record struct ProcessIdentity(int ProcessId, DateTimeOffset StartTime);

/// <summary>What to read about each process besides the basics. Each costs one more system call per process.</summary>
[Flags]
internal enum ProcessDetails
{
    None = 0,
    /// <summary>Fill <see cref="ProcessEntry.ExecutablePath"/>.</summary>
    ExecutablePath = 1,
    /// <summary>Fill <see cref="ProcessEntry.CommandLine"/>.</summary>
    CommandLine = 2,
    All = ExecutablePath | CommandLine,
}

/// <summary>One running process of the current user.</summary>
internal sealed record ProcessEntry
{
    public required int ProcessId { get; init; }

    /// <summary>
    /// The parent's id, or 0 when the parent cannot be trusted: it has exited, it belongs to
    /// another user, or the process that now has that id started after this one (the id was reused).
    /// </summary>
    public required int ParentProcessId { get; init; }

    /// <summary>The parent id exactly as Windows recorded it when this process started. May name an unrelated process by now.</summary>
    public required int ClaimedParentProcessId { get; init; }

    /// <summary>File name of the program, for example <c>chrome.exe</c>.</summary>
    public required string ExecutableName { get; init; }

    public required DateTimeOffset StartTime { get; init; }

    /// <summary>Full path of the program; null when not requested or not readable.</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>The command line as the process holds it now; null when not requested or not readable.</summary>
    public string? CommandLine { get; init; }

    public ProcessIdentity Identity => new(ProcessId, StartTime);

    /// <summary>The command line split as the process itself sees it; null when <see cref="CommandLine"/> is null.</summary>
    public IReadOnlyList<string>? Arguments() => CommandLine is null ? null : WindowsCommandLine.Split(CommandLine);
}

/// <summary>
/// The current user's processes: the replacement for <c>ps</c> and <c>sysctl(KERN_PROCARGS2)</c>
/// in AccountBrowser.swift. A process that has exited, belongs to someone else, or may not be
/// inspected is simply absent or null; none of these is an exception. See README.md.
/// </summary>
internal static unsafe class ProcessCatalog
{
    /// <summary>
    /// Every running process of the current user that Vault may inspect. All entries come from one
    /// snapshot, so the parent links are consistent with each other.
    /// </summary>
    public static IReadOnlyList<ProcessEntry> List(ProcessDetails details = ProcessDetails.None)
    {
        var raw = new List<(uint ProcessId, uint ParentProcessId, string Name)>();
        long taken;
        using (var snapshot = PlatformNative.CreateToolhelp32Snapshot(PlatformNative.Th32csSnapProcess, 0))
        {
            if (snapshot.IsInvalid) throw PlatformException.FromLastError("CreateToolhelp32Snapshot");
            PlatformNative.GetSystemTimePreciseAsFileTime(out taken);
            PlatformNative.ProcessEntry32 entry = default;
            entry.Size = (uint)sizeof(PlatformNative.ProcessEntry32);
            if (!PlatformNative.Process32FirstW(snapshot, &entry)) throw PlatformException.FromLastError("Process32First");
            do
            {
                raw.Add((entry.ProcessId, entry.ParentProcessId, new string((char*)entry.ExeFile)));
                entry.Size = (uint)sizeof(PlatformNative.ProcessEntry32);
            }
            while (PlatformNative.Process32NextW(snapshot, &entry));
        }

        var user = PlatformFiles.CurrentUserSidBytes();
        var found = new List<ProcessEntry>(raw.Count);
        foreach (var (processId, parentProcessId, name) in raw)
        {
            using var process = Open((int)processId, PlatformNative.ProcessQueryLimitedInformation, out _);
            if (process is null) continue;
            // A process created after the snapshot has taken over an id the snapshot listed for
            // another one: the name and parent we hold are not its own.
            if (RunningSince(process) is not { } started || started > taken) continue;
            if (!BelongsTo(process, user)) continue;
            found.Add(new ProcessEntry
            {
                ProcessId = (int)processId,
                ParentProcessId = 0,
                ClaimedParentProcessId = (int)parentProcessId,
                ExecutableName = name,
                StartTime = PlatformNative.FromFileTime(started),
                ExecutablePath = (details & ProcessDetails.ExecutablePath) != 0 ? ExecutablePath(process) : null,
                CommandLine = (details & ProcessDetails.CommandLine) != 0 ? CommandLine(process) : null,
            });
        }
        return TrustParents(found);
    }

    /// <summary>
    /// Fills <see cref="ProcessEntry.ParentProcessId"/>: a claimed parent is trusted only when it is
    /// in the same list and did not start after the child. (A child cannot be older than its real
    /// parent; if it is, the parent's id has been given to a newer, unrelated process.)
    /// </summary>
    internal static IReadOnlyList<ProcessEntry> TrustParents(IReadOnlyList<ProcessEntry> entries)
    {
        var byId = new Dictionary<int, ProcessEntry>(entries.Count);
        foreach (var entry in entries) byId[entry.ProcessId] = entry;
        var result = new ProcessEntry[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var trusted = entry.ClaimedParentProcessId != 0 && entry.ClaimedParentProcessId != entry.ProcessId
                && byId.TryGetValue(entry.ClaimedParentProcessId, out var parent) && parent.StartTime <= entry.StartTime;
            result[i] = entry with { ParentProcessId = trusted ? entry.ClaimedParentProcessId : 0 };
        }
        return result;
    }

    /// <summary>
    /// One process of the current user by id, or null when there is no such process, it has exited,
    /// it belongs to another user or it may not be inspected.
    /// </summary>
    public static ProcessEntry? Find(int processId, ProcessDetails details = ProcessDetails.None) => Read(processId, null, details);

    /// <summary>Like <see cref="Find(int, ProcessDetails)"/>, and null as well when the id now belongs to a different process.</summary>
    public static ProcessEntry? Find(ProcessIdentity identity, ProcessDetails details = ProcessDetails.None) =>
        Read(identity.ProcessId, identity.StartTime, details);

    /// <summary>
    /// The parent of <paramref name="child"/>, or null when it is gone or its id has been reused
    /// (see <see cref="ProcessEntry.ParentProcessId"/>). Call it again on the result to walk further up.
    /// </summary>
    public static ProcessEntry? Parent(ProcessEntry child, ProcessDetails details = ProcessDetails.None)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.ClaimedParentProcessId == 0 || child.ClaimedParentProcessId == child.ProcessId) return null;
        var parent = Read(child.ClaimedParentProcessId, null, details);
        return parent is not null && parent.StartTime <= child.StartTime ? parent : null;
    }

    /// <summary>The Vault process itself.</summary>
    public static ProcessEntry Current(ProcessDetails details = ProcessDetails.None) =>
        Read(Environment.ProcessId, null, details) ?? throw new PlatformException("OpenProcess", PlatformNative.ErrorAccessDenied);

    /// <summary>The process's start time, or null when there is no such running process or it may not be inspected.</summary>
    public static ProcessIdentity? Identify(int processId)
    {
        using var process = Open(processId, PlatformNative.ProcessQueryLimitedInformation, out _);
        if (process is null) return null;
        return RunningSince(process) is { } started ? new ProcessIdentity(processId, PlatformNative.FromFileTime(started)) : null;
    }

    /// <summary>True while that exact process (same id, same start time) is running. False when it cannot be inspected.</summary>
    public static bool IsRunning(ProcessIdentity identity) => Identify(identity.ProcessId) == identity;

    /// <summary>
    /// The full command line of any process Vault may inspect (it need not be the user's own), or
    /// null. This is what the process holds in its own memory now: a program can change it, so it
    /// identifies a well-behaved program and proves nothing about a hostile one.
    /// </summary>
    public static string? CommandLine(int processId)
    {
        using var process = Open(processId, PlatformNative.ProcessQueryLimitedInformation, out _);
        return process is null || RunningSince(process) is null ? null : CommandLine(process);
    }

    /// <summary>The command line split as the process itself sees it (<c>CommandLineToArgvW</c>), or null.</summary>
    public static IReadOnlyList<string>? Arguments(int processId) => CommandLine(processId) is { } line ? WindowsCommandLine.Split(line) : null;

    /// <summary>The full path of the program a process runs, or null.</summary>
    public static string? ExecutablePath(int processId)
    {
        using var process = Open(processId, PlatformNative.ProcessQueryLimitedInformation, out _);
        return process is null || RunningSince(process) is null ? null : ExecutablePath(process);
    }

    /// <summary>
    /// Opens exactly the process with this id, or returns null with the reason in
    /// <paramref name="error"/> ("invalid parameter" when there is no such process). Windows
    /// ignores the two lowest bits of a process id, so asking for 1001 would open process 1000:
    /// the handle is therefore asked which process it is, and anything else counts as no process.
    /// <paramref name="access"/> must include the right to query limited information.
    /// </summary>
    internal static SafeKernelHandle? Open(int processId, uint access, out int error)
    {
        error = PlatformNative.ErrorInvalidParameter;
        if (processId <= 0) return null;
        var handle = PlatformNative.OpenProcess(access, false, (uint)processId);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return null;
        }
        if (PlatformNative.GetProcessId(handle) == (uint)processId)
        {
            error = 0;
            return handle;
        }
        handle.Dispose();
        return null;
    }

    // ---- by handle: everything read through one handle describes one and the same process ----

    private static ProcessEntry? Read(int processId, DateTimeOffset? expectedStart, ProcessDetails details)
    {
        using var process = Open(processId, PlatformNative.ProcessQueryLimitedInformation, out _);
        if (process is null) return null;
        if (RunningSince(process) is not { } started) return null;
        var startTime = PlatformNative.FromFileTime(started);
        if (expectedStart is { } expected && expected != startTime) return null;
        if (!BelongsTo(process, PlatformFiles.CurrentUserSidBytes())) return null;

        PlatformNative.ProcessBasicInformation basic = default;
        if (PlatformNative.NtQueryInformationProcess(process, PlatformNative.ProcessBasicInformationClass, &basic,
                (uint)sizeof(PlatformNative.ProcessBasicInformation), out _) < 0) return null;
        var path = ExecutablePath(process);
        if (path is null) return null;
        var claimedParent = (int)basic.InheritedFromUniqueProcessId;
        var trusted = claimedParent != 0 && claimedParent != processId && OwnProcessStart(claimedParent) is { } parentStart && parentStart <= startTime;
        return new ProcessEntry
        {
            ProcessId = processId,
            ParentProcessId = trusted ? claimedParent : 0,
            ClaimedParentProcessId = claimedParent,
            ExecutableName = Path.GetFileName(path),
            StartTime = startTime,
            ExecutablePath = (details & ProcessDetails.ExecutablePath) != 0 ? path : null,
            CommandLine = (details & ProcessDetails.CommandLine) != 0 ? CommandLine(process) : null,
        };
    }

    /// <summary>The start time of a running process of the current user; null for anything else.</summary>
    private static DateTimeOffset? OwnProcessStart(int processId)
    {
        using var process = Open(processId, PlatformNative.ProcessQueryLimitedInformation, out _);
        if (process is null || RunningSince(process) is not { } started) return null;
        return BelongsTo(process, PlatformFiles.CurrentUserSidBytes()) ? PlatformNative.FromFileTime(started) : null;
    }

    /// <summary>The start time read through an open handle, or null when the times cannot be read.</summary>
    internal static DateTimeOffset? StartTime(SafeHandle process) =>
        PlatformNative.GetProcessTimes(process, out var creation, out _, out _, out _) ? PlatformNative.FromFileTime(creation) : null;

    /// <summary>The start time as a FILETIME when the process is still running; null when it has exited.</summary>
    private static long? RunningSince(SafeKernelHandle process)
    {
        if (!PlatformNative.GetProcessTimes(process, out var creation, out var exit, out _, out _)) return null;
        // A process that has ended keeps its id while anyone holds a handle to it. Its exit time is set.
        return exit != 0 ? null : creation;
    }

    private static bool BelongsTo(SafeKernelHandle process, byte[] userSid)
    {
        if (!PlatformNative.OpenProcessToken(process, PlatformNative.TokenQuery, out var token))
        {
            token.Dispose();
            return false;
        }
        using (token)
        {
            // TOKEN_USER is a SID_AND_ATTRIBUTES followed by the SID itself; 128 bytes hold any SID.
            var buffer = stackalloc byte[128];
            if (!PlatformNative.GetTokenInformation(token, PlatformNative.TokenUser, buffer, 128, out _)) return false;
            var sid = ((PlatformNative.SidAndAttributes*)buffer)->Sid;
            var length = (int)PlatformNative.GetLengthSid(sid);
            return new ReadOnlySpan<byte>((void*)sid, length).SequenceEqual(userSid);
        }
    }

    private static string? ExecutablePath(SafeKernelHandle process)
    {
        var buffer = new char[1024];
        while (true)
        {
            var size = (uint)buffer.Length;
            bool ok;
            fixed (char* chars = buffer) ok = PlatformNative.QueryFullProcessImageNameW(process, 0, chars, ref size);
            if (ok) return new string(buffer, 0, (int)size);
            if (Marshal.GetLastPInvokeError() != PlatformNative.ErrorInsufficientBuffer || buffer.Length >= 65536) return null;
            buffer = new char[buffer.Length * 4];
        }
    }

    private static string? CommandLine(SafeKernelHandle process)
    {
        // The answer is a UNICODE_STRING header followed by the characters it points to.
        var size = 2048u;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = NativeMemory.Alloc(size);
            try
            {
                var status = PlatformNative.NtQueryInformationProcess(process, PlatformNative.ProcessCommandLineInformationClass, buffer, size, out var needed);
                if (status >= 0)
                {
                    var text = (PlatformNative.UnicodeString*)buffer;
                    return text->Buffer == 0 ? "" : new string((char*)text->Buffer, 0, text->Length / 2);
                }
                var tooSmall = status is PlatformNative.StatusInfoLengthMismatch or PlatformNative.StatusBufferOverflow or PlatformNative.StatusBufferTooSmall;
                // A command line is at most 32767 characters; refuse anything absurd.
                if (!tooSmall || needed <= size || needed > 1 << 20) return null;
                size = needed;
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }
        return null;
    }
}
