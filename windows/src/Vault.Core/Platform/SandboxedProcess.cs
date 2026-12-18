using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Vault.Core;

/// <summary>Whether the child is cut off from the clipboard and from other programs' windows.</summary>
internal enum UserInterfaceRestriction
{
    /// <summary>No restriction.</summary>
    None,
    /// <summary>
    /// Restrict when Windows allows it. It does not when Vault itself runs inside a job (some
    /// launchers and debuggers do that); <see cref="SandboxedProcess.UserInterfaceRestricted"/>
    /// tells which happened.
    /// </summary>
    WhenAvailable,
    /// <summary>Restrict, or fail to start with <see cref="PlatformException"/> (ERROR_NOT_SUPPORTED).</summary>
    Required,
}

/// <summary>How to start a <see cref="SandboxedProcess"/>. The defaults are the strictest confinement.</summary>
internal sealed record SandboxedProcessOptions
{
    /// <summary>Full path of the program. It is not searched for on the PATH.</summary>
    public required string Executable { get; init; }

    /// <summary>The arguments after the program name, passed exactly as given.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Full path of the folder the child starts in.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>
    /// The child's whole environment. Nothing of Vault's own environment is passed on. An empty
    /// dictionary is allowed but most programs need <see cref="ChildEnvironment.SystemNames"/>.
    /// </summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    /// <summary>Run the child at low integrity: it cannot write to the user's files, registry or other programs.</summary>
    public bool LowIntegrity { get; init; } = true;

    /// <summary>
    /// Run the child with a restricted token: it can open only what Windows opens to the Users
    /// group (the system folders, <c>Program Files</c>) and what was opened to it with
    /// <see cref="PlatformFiles.AllowRestrictedAccess"/>. The user's own files, the user's
    /// registry hive and the user's Credential Manager entries are closed to it, and it can write
    /// nowhere. Such a child cannot have a console; its three standard streams are the pipes.
    /// README.md says what a Node child needs to start this way.
    /// </summary>
    public bool RestrictedToken { get; init; } = true;

    /// <summary>Allow no second process: the child cannot start anything.</summary>
    public bool SingleProcess { get; init; } = true;

    /// <summary>Cut the child off from the clipboard, global atoms, other windows and display settings.</summary>
    public UserInterfaceRestriction UserInterface { get; init; } = UserInterfaceRestriction.WhenAvailable;

    /// <summary>True sends the child's standard error to the null device, as the Swift helper does.</summary>
    public bool DiscardStandardError { get; init; }
}

/// <summary>What Windows reports about the job a <see cref="SandboxedProcess"/> runs in.</summary>
/// <param name="LimitFlags">The <c>JOB_OBJECT_LIMIT_*</c> flags in force.</param>
/// <param name="ActiveProcessLimit">How many processes the job may hold; meaningful with <c>JOB_OBJECT_LIMIT_ACTIVE_PROCESS</c>.</param>
/// <param name="UserInterfaceRestrictions">The <c>JOB_OBJECT_UILIMIT_*</c> flags in force.</param>
internal sealed record SandboxedJobLimits(uint LimitFlags, uint ActiveProcessLimit, uint UserInterfaceRestrictions);

/// <summary>
/// A child process confined by a job object and, optionally, a low-integrity and a restricted token, with its
/// standard streams connected to pipes. It replaces <c>Process</c> + <c>sandbox-exec</c> in
/// NodeHelperProcess.swift. Read README.md for exactly what the confinement stops and what it
/// does not. Disposing the object kills the child; so does the end of the Vault process.
/// </summary>
internal sealed class SandboxedProcess : IDisposable
{
    /// <summary>The exit code of a child that was stopped by <see cref="Kill"/> or <see cref="Dispose"/>.</summary>
    public const int KilledExitCode = -1;

    /// <summary>How many bytes each pipe buffers before the writer has to wait for the reader.</summary>
    public const int PipeBufferSize = 65536;

    /// <summary>The longest <see cref="Dispose"/> waits for a killed child to be gone.</summary>
    public const uint DisposeWaitMilliseconds = 5000;

    private readonly Lock gate = new();
    private readonly NamedPipeServerStream input;
    private readonly SafePipeHandle inputHandle;
    private readonly ChildOutputStream output;
    private readonly ChildOutputStream? error;
    private readonly SafeKernelHandle job;
    private readonly SafeKernelHandle process;
    private readonly ExitWatcher watcher;
    private bool disposed;

    private SandboxedProcess(int processId, ProcessIdentity identity, bool userInterfaceRestricted, NamedPipeServerStream input, NamedPipeServerStream output,
        NamedPipeServerStream? error, SafeKernelHandle job, SafeKernelHandle process, ExitWatcher watcher)
    {
        ProcessId = processId;
        Identity = identity;
        UserInterfaceRestricted = userInterfaceRestricted;
        this.input = input;
        // Taken once, here: the property throws after the stream has been closed.
        inputHandle = input.SafePipeHandle;
        this.output = new ChildOutputStream(output);
        this.error = error is null ? null : new ChildOutputStream(error);
        this.job = job;
        this.process = process;
        this.watcher = watcher;
    }

    public int ProcessId { get; }

    /// <summary>Process id plus start time: names this child even after its id has been reused.</summary>
    public ProcessIdentity Identity { get; }

    /// <summary>True when the clipboard and window restrictions are in force for this child.</summary>
    public bool UserInterfaceRestricted { get; }

    /// <summary>
    /// The child's standard input. Writes are asynchronous and wait while the pipe is full;
    /// <see cref="TryWriteStandardInput"/> never waits. Disposing it (or
    /// <see cref="CloseStandardInput"/>) is how the child sees end of input. A write after the
    /// child has closed its end or exited throws <see cref="IOException"/>.
    /// </summary>
    public Stream StandardInput => input;

    /// <summary>
    /// The child's standard output. A read returns as soon as any bytes are available (it does not
    /// wait to fill the buffer) and returns 0 at the end: when the child closed its output or
    /// exited, was killed, or this object was disposed. Reads never throw for those reasons.
    /// </summary>
    public Stream StandardOutput => output;

    /// <summary>The child's standard error, like <see cref="StandardOutput"/>; null when it is discarded.</summary>
    public Stream? StandardError => error;

    /// <summary>
    /// Completes with the exit code when the child has exited, however that happened. After
    /// <see cref="Kill"/> or <see cref="Dispose"/> the code is <see cref="KilledExitCode"/> unless
    /// the child had already exited by itself. Never faults and is never cancelled.
    /// </summary>
    public Task<int> Exited => watcher.Task;

    /// <summary>False once the child has exited. Asks the system, so it is exact at the moment of the call.</summary>
    public bool IsRunning
    {
        get
        {
            lock (gate)
            {
                if (disposed) return !watcher.Task.IsCompleted;
                return PlatformNative.WaitForSingleObject(process, 0) == PlatformNative.WaitTimeout;
            }
        }
    }

    /// <summary>
    /// Reads back from Windows the limits of the job the child runs in (for tests and diagnostics):
    /// what is in force, not what was asked for.
    /// </summary>
    public unsafe SandboxedJobLimits QueryJobLimits()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            PlatformNative.JobObjectExtendedLimitInformationData limits = default;
            if (!PlatformNative.QueryInformationJobObject(job, PlatformNative.JobObjectExtendedLimitInformation, &limits,
                    (uint)sizeof(PlatformNative.JobObjectExtendedLimitInformationData), null))
                throw PlatformException.FromLastError("QueryInformationJobObject");
            uint restrictions = 0;
            if (!PlatformNative.QueryInformationJobObject(job, PlatformNative.JobObjectBasicUiRestrictions, &restrictions, sizeof(uint), null))
                throw PlatformException.FromLastError("QueryInformationJobObject");
            return new SandboxedJobLimits(limits.BasicLimitInformation.LimitFlags, limits.BasicLimitInformation.ActiveProcessLimit, restrictions);
        }
    }

    /// <summary>
    /// Starts the child. On any failure everything that was created is released (a child that was
    /// already started is killed) and <see cref="PlatformException"/> or
    /// <see cref="ArgumentException"/> is thrown.
    /// </summary>
    public static SandboxedProcess Start(SandboxedProcessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Path.IsPathFullyQualified(options.Executable)) throw new ArgumentException("The executable must be a full path.", nameof(options));
        if (!Path.IsPathFullyQualified(options.WorkingDirectory)) throw new ArgumentException("The working folder must be a full path.", nameof(options));
        var commandLine = WindowsCommandLine.Build(options.Executable, options.Arguments);
        var environment = ChildEnvironment.Block(options.Environment);

        NamedPipeServerStream? input = null, output = null, error = null;
        SafeFileHandle? childInput = null, childOutput = null, childError = null;
        SafeKernelHandle? job = null, token = null, process = null;
        try
        {
            (input, childInput) = CreatePipe(parentWrites: true);
            (output, childOutput) = CreatePipe(parentWrites: false);
            if (options.DiscardStandardError) childError = OpenNullDevice();
            else (error, childError) = CreatePipe(parentWrites: false);

            var restrictUserInterface = DecideUserInterface(options.UserInterface);
            job = CreateJob(options.SingleProcess, restrictUserInterface);
            if (options.LowIntegrity || options.RestrictedToken) token = CreateChildToken(options.LowIntegrity, options.RestrictedToken);

            // A restricted token cannot set up a console, not even a hidden one: no console at all then.
            var console = options.RestrictedToken ? PlatformNative.DetachedProcessFlag : PlatformNative.CreateNoWindow;
            (process, var processId) = Launch(options.Executable, commandLine, environment, options.WorkingDirectory, childInput, childOutput, childError, job, token, console);
            var identity = new ProcessIdentity(processId, ProcessCatalog.StartTime(process) ?? throw PlatformException.FromLastError("GetProcessTimes"));
            var watcher = new ExitWatcher(process);
            var started = new SandboxedProcess(processId, identity, restrictUserInterface, input, output, error, job, process, watcher);
            // From here the new object owns these; the finally block must leave them alone.
            input = output = error = null;
            job = process = null;
            return started;
        }
        finally
        {
            childInput?.Dispose();
            childOutput?.Dispose();
            childError?.Dispose();
            token?.Dispose();
            // Closing the job kills a child that was started but could not be handed over.
            job?.Dispose();
            process?.Dispose();
            input?.Dispose();
            output?.Dispose();
            error?.Dispose();
        }
    }

    /// <summary>
    /// Writes <paramref name="data"/> to the child's standard input without ever waiting: the
    /// counterpart of the Swift code's non-blocking <c>write</c>. True means every byte is in the
    /// pipe. False means the pipe is full because the child is not reading (some of the bytes may
    /// have been written), or the child has closed its input or exited, or the input was closed
    /// here. The pipe holds <see cref="PipeBufferSize"/> bytes. Do not call it while an
    /// asynchronous write on <see cref="StandardInput"/> is in progress.
    /// </summary>
    public unsafe bool TryWriteStandardInput(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return true;
        var pipe = inputHandle;
        var referenced = false;
        try
        {
            try { pipe.DangerousAddRef(ref referenced); }
            catch (ObjectDisposedException) { return false; }

            using var done = new ManualResetEvent(false);
            // The pipe handle belongs to the thread pool's completion port. The low bit of the
            // event handle tells Windows not to queue a completion there for this one request.
            NativeOverlapped overlapped = default;
            overlapped.EventHandle = done.SafeWaitHandle.DangerousGetHandle() | 1;
            fixed (byte* bytes = data)
            {
                if (!PlatformNative.WriteFile(pipe, bytes, (uint)data.Length, null, &overlapped))
                {
                    if (Marshal.GetLastPInvokeError() != PlatformNative.ErrorIoPending) return false;
                    // The pipe is full. Take the request back and wait until Windows has let go of
                    // the buffer; if the child read in the meantime the write may still complete.
                    _ = PlatformNative.CancelIoEx(pipe, &overlapped);
                    return PlatformNative.GetOverlappedResult(pipe, &overlapped, out var late, wait: true) && late == data.Length;
                }
                return PlatformNative.GetOverlappedResult(pipe, &overlapped, out var written, wait: true) && written == data.Length;
            }
        }
        finally
        {
            if (referenced) pipe.DangerousRelease();
        }
    }

    /// <summary>Closes the child's standard input; the child reads end of file after the bytes already written.</summary>
    public void CloseStandardInput() => input.Dispose();

    /// <summary>
    /// Stops the child (and everything else in its job) at once. There is no gentler signal on
    /// Windows for a process without a window: close its input first if it should get the chance
    /// to finish by itself. Safe to call more than once and after the child has exited.
    /// </summary>
    public void Kill()
    {
        lock (gate)
        {
            if (disposed) return;
            // Fails only when the job is already empty and gone; there is nothing to do then.
            _ = PlatformNative.TerminateJobObject(job, unchecked((uint)KilledExitCode));
        }
    }

    /// <summary>
    /// Kills the child if it still runs, waits until it is gone (so that its folder and files can
    /// be removed the moment this returns) and releases every handle. <see cref="Exited"/> still
    /// completes. The wait is short in practice and never longer than <see cref="DisposeWaitMilliseconds"/>.
    /// </summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            _ = PlatformNative.TerminateJobObject(job, unchecked((uint)KilledExitCode));
            // Ending a process takes Windows a moment; until then the child still holds its
            // working folder open.
            _ = PlatformNative.WaitForSingleObject(process, DisposeWaitMilliseconds);
            disposed = true;
            // The job is "kill on close": even if the call above failed, closing it ends the child.
            job.Dispose();
            process.Dispose();
        }
        input.Dispose();
        output.Dispose();
        error?.Dispose();
    }

    // ---- pipes ----

    /// <summary>
    /// One pipe: our end asynchronous, the child's end an ordinary blocking handle (what a program
    /// expects of a standard stream). The name is random and is used once, immediately.
    /// </summary>
    private static unsafe (NamedPipeServerStream Ours, SafeFileHandle Theirs) CreatePipe(bool parentWrites)
    {
        var name = "vault-child-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        // maxNumberOfServerInstances: 1 makes .NET pass FILE_FLAG_FIRST_PIPE_INSTANCE, so creation
        // fails if the name already exists; CurrentUserOnly keeps other users from connecting.
        var ours = new NamedPipeServerStream(name, parentWrites ? PipeDirection.Out : PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, PipeBufferSize, PipeBufferSize);
        SafeFileHandle? theirs = null;
        try
        {
            // The same rights CreatePipe gives the ends of an anonymous pipe.
            var access = parentWrites
                ? PlatformNative.GenericRead | PlatformNative.FileWriteAttributes
                : PlatformNative.GenericWrite | PlatformNative.FileReadAttributes;
            theirs = PlatformNative.CreateFileW(@"\\.\pipe\" + name, access, 0, null, PlatformNative.OpenExisting, PlatformNative.SecuritySqosPresent, 0);
            if (theirs.IsInvalid) throw PlatformException.FromLastError("CreateFile");
            ours.WaitForConnection(); // already connected: returns at once
            return (ours, theirs);
        }
        catch
        {
            theirs?.Dispose();
            ours.Dispose();
            throw;
        }
    }

    private static unsafe SafeFileHandle OpenNullDevice()
    {
        var handle = PlatformNative.CreateFileW("NUL", PlatformNative.GenericWrite, PlatformNative.FileShareRead | PlatformNative.FileShareWrite, null,
            PlatformNative.OpenExisting, 0, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new PlatformException("CreateFile", error);
        }
        return handle;
    }

    // ---- job ----

    private static bool DecideUserInterface(UserInterfaceRestriction wanted)
    {
        if (wanted == UserInterfaceRestriction.None) return false;
        // A job with user-interface limits cannot be nested inside another job, and the child
        // always joins the job Vault is in. So the limits are possible only when Vault is in none.
        if (!PlatformNative.IsProcessInJob(PlatformNative.GetCurrentProcess(), 0, out var inJob))
            throw PlatformException.FromLastError("IsProcessInJob");
        if (inJob == 0) return true;
        if (wanted == UserInterfaceRestriction.Required) throw new PlatformException("SetInformationJobObject", PlatformNative.ErrorNotSupported);
        return false;
    }

    private static unsafe SafeKernelHandle CreateJob(bool singleProcess, bool restrictUserInterface)
    {
        var job = PlatformNative.CreateJobObjectW(0, 0);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new PlatformException("CreateJobObject", error);
        }
        try
        {
            PlatformNative.JobObjectExtendedLimitInformationData limits = default;
            // Kill on close: when the last handle to the job goes away (Dispose, or Vault ending in
            // any way, a crash included) Windows ends every process in it. Die on unhandled
            // exception: a crashing child ends instead of waiting in an error dialog.
            limits.BasicLimitInformation.LimitFlags = PlatformNative.JobObjectLimitKillOnJobClose | PlatformNative.JobObjectLimitDieOnUnhandledException;
            if (singleProcess)
            {
                limits.BasicLimitInformation.LimitFlags |= PlatformNative.JobObjectLimitActiveProcess;
                limits.BasicLimitInformation.ActiveProcessLimit = 1;
            }
            if (!PlatformNative.SetInformationJobObject(job, PlatformNative.JobObjectExtendedLimitInformation, &limits,
                    (uint)sizeof(PlatformNative.JobObjectExtendedLimitInformationData)))
                throw PlatformException.FromLastError("SetInformationJobObject");
            if (restrictUserInterface)
            {
                var restrictions = PlatformNative.JobObjectUiLimitAll;
                if (!PlatformNative.SetInformationJobObject(job, PlatformNative.JobObjectBasicUiRestrictions, &restrictions, sizeof(uint)))
                    throw PlatformException.FromLastError("SetInformationJobObject");
            }
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    // ---- token ----

    /// <summary>
    /// A copy of Vault's own token with every privilege removed (except the one all programs need
    /// to walk folders) and the Administrators group switched to "deny only": the child never acts
    /// as an administrator, also when Vault itself was started elevated. Windows lets a program
    /// start a child with such a reduced copy of its own token without any special right.
    /// <para><paramref name="restricted"/> makes Windows check every access of the child twice,
    /// and both checks must pass:</para>
    /// <list type="number">
    /// <item>The ordinary check, with the user's own identity switched to "deny only". What is
    /// granted to the user alone (the profile, the registry hive under HKEY_CURRENT_USER) no longer
    /// passes; only what is granted to one of the user's groups does.</item>
    /// <item>The check against the "restricting" identities: the Users group (the system
    /// libraries, <c>Program Files</c> and what <see cref="PlatformFiles.AllowRestrictedAccess"/>
    /// opened), RESTRICTED (without it no program starts at all: measured) and one identity made
    /// up for this child alone. Everyone and the logon session, which the list once held, are not
    /// in it: Node does not need them, and each opened more (see README.md).</item>
    /// </list>
    /// <para>The made-up identity exists for the token's default access list, which Windows stamps
    /// on everything the child creates and on the child's own process, threads and token: the list
    /// names the logon session (for check 1), SYSTEM and that identity (for check 2). Without an
    /// entry that passes both checks the child cannot open even its own token, and programs that
    /// need to (CryptAcquireContext does, and through it the OpenSSL of Node 24) fail at start-up.
    /// Because the identity is new for every child, one sandboxed child cannot open another.</para>
    /// <para><paramref name="lowIntegrity"/> lowers the integrity level to "low".</para>
    /// </summary>
    private static unsafe SafeKernelHandle CreateChildToken(bool lowIntegrity, bool restricted)
    {
        const uint access = PlatformNative.TokenDuplicate | PlatformNative.TokenAssignPrimary | PlatformNative.TokenQuery
            | PlatformNative.TokenAdjustDefault | PlatformNative.TokenAdjustSessionId;
        if (!PlatformNative.OpenProcessToken(PlatformNative.GetCurrentProcess(), access, out var own))
        {
            var error = Marshal.GetLastPInvokeError();
            own.Dispose();
            throw new PlatformException("OpenProcessToken", error);
        }
        using (own)
        {
            SafeKernelHandle reduced;
            byte[] administrators = Binary(WellKnownSidType.BuiltinAdministratorsSid), users = Binary(WellKnownSidType.BuiltinUsersSid),
                code = Binary(WellKnownSidType.RestrictedCodeSid), user = PlatformFiles.CurrentUserSidBytes(), child = NewChildSid();
            // A token without a logon session (none is known among the user's own programs) keeps the
            // user's identity enabled: the default access list then has nothing else for check 1.
            var session = restricted ? LogonSessionSid(own) : null;
            fixed (byte* administratorsSid = administrators, usersSid = users, codeSid = code, userSid = user, childSid = child)
            {
                // Identities the token does not hold are ignored by Windows.
                var denyOnly = stackalloc PlatformNative.SidAndAttributes[2];
                denyOnly[0] = new PlatformNative.SidAndAttributes { Sid = (nint)administratorsSid };
                denyOnly[1] = new PlatformNative.SidAndAttributes { Sid = (nint)userSid };
                var denyOnlyCount = session is null ? 1u : 2u;
                var restricting = stackalloc PlatformNative.SidAndAttributes[3];
                restricting[0] = new PlatformNative.SidAndAttributes { Sid = (nint)usersSid };
                restricting[1] = new PlatformNative.SidAndAttributes { Sid = (nint)codeSid };
                restricting[2] = new PlatformNative.SidAndAttributes { Sid = (nint)childSid };
                var count = restricted ? 3u : 0u;
                if (!PlatformNative.CreateRestrictedToken(own, PlatformNative.DisableMaxPrivilege, denyOnlyCount, (nint)denyOnly, 0, 0, count,
                        count == 0 ? 0 : (nint)restricting, out reduced))
                {
                    var error = Marshal.GetLastPInvokeError();
                    reduced.Dispose();
                    throw new PlatformException("CreateRestrictedToken", error);
                }
            }
            try
            {
                // Always set, never inherited: Vault's own default list need not name anything the child holds
                // enabled. With UAC off it names only Administrators (deny-only in the child), SYSTEM and the
                // logon session (read and execute), and a child at low integrity then fails at start-up
                // (STATUS_DLL_INIT_FAILED). The user's identity is enabled in a token that is not restricted.
                SetDefaultAccessList(reduced, restricted ? session ?? user : user, child);
                if (lowIntegrity)
                {
                    // S-1-16-4096, the low mandatory level: revision 1, one sub-authority, authority 16.
                    var sid = stackalloc byte[12] { 1, 1, 0, 0, 0, 0, 0, 16, 0x00, 0x10, 0x00, 0x00 };
                    var label = new PlatformNative.SidAndAttributes { Sid = (nint)sid, Attributes = PlatformNative.SeGroupIntegrity };
                    if (!PlatformNative.SetTokenInformation(reduced, PlatformNative.TokenIntegrityLevel, &label, (uint)sizeof(PlatformNative.SidAndAttributes) + 12))
                        throw PlatformException.FromLastError("SetTokenInformation");
                }
                return reduced;
            }
            catch
            {
                reduced.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// The access list Windows puts on what the child creates without saying otherwise, and on the
    /// child's own process, threads and token: full access for <paramref name="ordinary"/> (an
    /// identity the child holds enabled: its logon session), for SYSTEM and for the child's own
    /// made-up identity. Nobody else is named, the Administrators group included.
    /// </summary>
    private static unsafe void SetDefaultAccessList(SafeKernelHandle token, byte[] ordinary, byte[] child)
    {
        var sddl = $"D:(A;;GA;;;{new SecurityIdentifier(ordinary, 0).Value})(A;;GA;;;SY)(A;;GA;;;{new SecurityIdentifier(child, 0).Value})";
        if (!PlatformNative.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            descriptor.Dispose();
            throw new PlatformException("ConvertStringSecurityDescriptorToSecurityDescriptor", error);
        }
        using (descriptor)
        {
            if (!PlatformNative.GetSecurityDescriptorDacl(descriptor.DangerousGetHandle(), out var present, out var list, out _) || present == 0 || list == 0)
                throw PlatformException.FromLastError("GetSecurityDescriptorDacl");
            // TOKEN_DEFAULT_DACL is one pointer to the list.
            if (!PlatformNative.SetTokenInformation(token, PlatformNative.TokenDefaultDacl, &list, (uint)sizeof(nint)))
                throw PlatformException.FromLastError("SetTokenInformation");
        }
    }

    /// <summary>
    /// An identity nobody else has: S-1-0-a-b-c-d with 128 random bits. Windows accepts any
    /// well-formed identity in the restricting list of a token; this one is in no access list
    /// anywhere, so it opens nothing but what the child itself creates.
    /// </summary>
    private static byte[] NewChildSid()
    {
        // Revision 1, four sub-authorities, authority 0 (the "null" authority), then the sub-authorities.
        var sid = new byte[8 + 16];
        sid[0] = 1;
        sid[1] = 4;
        RandomNumberGenerator.Fill(sid.AsSpan(8));
        return sid;
    }

    private static byte[] Binary(WellKnownSidType type)
    {
        var sid = new SecurityIdentifier(type, null);
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>The identity of the logon session the token belongs to (S-1-5-5-x-y), or null when the token names none.</summary>
    private static unsafe byte[]? LogonSessionSid(SafeKernelHandle token)
    {
        // The first call only asks for the size.
        _ = PlatformNative.GetTokenInformation(token, PlatformNative.TokenGroups, null, 0, out var needed);
        if (needed < sizeof(nint)) throw PlatformException.FromLastError("GetTokenInformation");
        var buffer = new byte[needed];
        fixed (byte* raw = buffer)
        {
            if (!PlatformNative.GetTokenInformation(token, PlatformNative.TokenGroups, raw, needed, out _))
                throw PlatformException.FromLastError("GetTokenInformation");
            // TOKEN_GROUPS: a count, then (aligned) that many SID_AND_ATTRIBUTES.
            var count = *(uint*)raw;
            var groups = (PlatformNative.SidAndAttributes*)(raw + sizeof(nint));
            for (var i = 0u; i < count; i++)
            {
                if ((groups[i].Attributes & PlatformNative.SeGroupLogonId) != PlatformNative.SeGroupLogonId) continue;
                return new ReadOnlySpan<byte>((void*)groups[i].Sid, (int)PlatformNative.GetLengthSid(groups[i].Sid)).ToArray();
            }
        }
        return null;
    }

    // ---- launch ----

    private static unsafe (SafeKernelHandle Process, int ProcessId) Launch(string executable, string commandLine, char[] environment, string workingDirectory,
        SafeFileHandle childInput, SafeFileHandle childOutput, SafeFileHandle childError, SafeKernelHandle job, SafeKernelHandle? token, uint console)
    {
        using var attributes = SafeProcThreadAttributeList.Create(2);
        // Only these three handles reach the child, whatever else in Vault happens to be inheritable.
        var inherited = stackalloc nint[3] { childInput.DangerousGetHandle(), childOutput.DangerousGetHandle(), childError.DangerousGetHandle() };
        attributes.Update(PlatformNative.ProcThreadAttributeHandleList, inherited, (nuint)(3 * sizeof(nint)));
        // The child is born inside the job: it never runs a single instruction outside it.
        var jobHandle = job.DangerousGetHandle();
        attributes.Update(PlatformNative.ProcThreadAttributeJobList, &jobHandle, (nuint)sizeof(nint));

        PlatformNative.StartupInfoEx startup = default;
        startup.StartupInfo.Size = (uint)sizeof(PlatformNative.StartupInfoEx);
        startup.StartupInfo.Flags = PlatformNative.StartfUseStdHandles;
        startup.StartupInfo.StdInput = inherited[0];
        startup.StartupInfo.StdOutput = inherited[1];
        startup.StartupInfo.StdError = inherited[2];
        startup.AttributeList = attributes.DangerousGetHandle();

        var flags = PlatformNative.ExtendedStartupInfoPresent | PlatformNative.CreateUnicodeEnvironment | console;
        var mutableCommandLine = (commandLine + '\0').ToCharArray(); // CreateProcess may write into it
        PlatformNative.ProcessInformation information = default;
        bool created;
        int error;
        // The handles are inheritable only while CreateProcess runs, to keep the moment short in
        // which some other CreateProcess call in this program could pick them up by accident.
        SetInheritable(childInput, true);
        SetInheritable(childOutput, true);
        SetInheritable(childError, true);
        try
        {
            fixed (char* line = mutableCommandLine, block = environment)
            {
                created = token is null
                    ? PlatformNative.CreateProcessW(executable, line, 0, 0, inheritHandles: true, flags, block, workingDirectory,
                        (PlatformNative.StartupInfo*)&startup, &information)
                    : PlatformNative.CreateProcessAsUserW(token, executable, line, 0, 0, inheritHandles: true, flags, block, workingDirectory,
                        (PlatformNative.StartupInfo*)&startup, &information);
                error = Marshal.GetLastPInvokeError();
            }
        }
        finally
        {
            _ = PlatformNative.SetHandleInformation(childInput, PlatformNative.HandleFlagInherit, 0);
            _ = PlatformNative.SetHandleInformation(childOutput, PlatformNative.HandleFlagInherit, 0);
            _ = PlatformNative.SetHandleInformation(childError, PlatformNative.HandleFlagInherit, 0);
        }
        GC.KeepAlive(job);
        if (!created) throw new PlatformException(token is null ? "CreateProcess" : "CreateProcessAsUser", error);
        _ = PlatformNative.CloseHandle(information.Thread);
        return (new SafeKernelHandle(information.Process, ownsHandle: true), (int)information.ProcessId);
    }

    private static void SetInheritable(SafeFileHandle handle, bool inheritable)
    {
        if (!PlatformNative.SetHandleInformation(handle, PlatformNative.HandleFlagInherit, inheritable ? PlatformNative.HandleFlagInherit : 0))
            throw PlatformException.FromLastError("SetHandleInformation");
    }

    // ---- exit ----

    /// <summary>
    /// Waits for the process on the thread pool and publishes its exit code. It owns its own
    /// duplicate of the process handle, so it keeps working after the owner was disposed.
    /// </summary>
    private sealed class ExitWatcher
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock gate = new();
        private readonly ProcessWaitHandle handle;
        private RegisteredWaitHandle? registration;
        private bool signaled;

        public ExitWatcher(SafeKernelHandle process)
        {
            handle = new ProcessWaitHandle(process);
            try
            {
                var registered = ThreadPool.RegisterWaitForSingleObject(handle, static (state, _) => ((ExitWatcher)state!).OnExit(), this, Timeout.Infinite,
                    executeOnlyOnce: true);
                lock (gate)
                {
                    if (signaled) _ = registered.Unregister(null);
                    else registration = registered;
                }
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        public Task<int> Task => completion.Task;

        private void OnExit()
        {
            var known = PlatformNative.GetExitCodeProcess(handle.SafeWaitHandle, out var code);
            lock (gate)
            {
                signaled = true;
                _ = registration?.Unregister(null);
                registration = null;
            }
            handle.Dispose();
            _ = completion.TrySetResult(known ? unchecked((int)code) : KilledExitCode);
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeKernelHandle process)
        {
            var self = PlatformNative.GetCurrentProcess();
            if (!PlatformNative.DuplicateHandle(self, process, self, out var duplicate, 0, inheritHandle: false, PlatformNative.DuplicateSameAccess))
                throw PlatformException.FromLastError("DuplicateHandle");
            SafeWaitHandle = new SafeWaitHandle(duplicate, ownsHandle: true);
        }
    }

    /// <summary>
    /// The reading end of one of the child's output pipes. The end of the stream, for whatever
    /// reason (the child closed it, exited, was killed, or the stream was disposed while a read
    /// was waiting), is a read that returns 0. Only the caller's own cancellation throws.
    /// </summary>
    private sealed class ChildOutputStream(NamedPipeServerStream pipe) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            try { return pipe.Read(buffer); }
            catch (IOException) { return 0; }
            catch (ObjectDisposedException) { return 0; }
            catch (InvalidOperationException) { return 0; } // the pipe was already seen broken
            catch (OperationCanceledException) { return 0; } // disposed while reading
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (IOException) { return 0; }
            catch (ObjectDisposedException) { return 0; }
            catch (InvalidOperationException) { return 0; }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return 0; }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) pipe.Dispose();
            base.Dispose(disposing);
        }
    }
}
