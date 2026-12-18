using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core;

// Port of Sources/VaultCore/NodeHelperProcess.swift.
//
// Windows mechanisms that replace Swift ones (see windows/src/Vault.Core/Platform/README.md):
// - Process + sandbox-exec becomes SandboxedProcess with every confinement it has: a job object (the child cannot
//   start another process, and it dies with Vault, a crash included), a restricted low-integrity token, no window, the
//   clipboard and other programs' windows closed to it, and an environment holding only SystemRoot, windir and
//   SystemDrive. The sandbox profile file has no counterpart: nothing is written or deleted. Two layers enforce the
//   profile's file rules: Windows itself, through the token (the helper can open nothing of the user's: not the
//   profile, not the vault folder, not the registry hive, not Credential Manager, and it can write nowhere), and Node's
//   permission model (--permission) inside the helper, which narrows reading further to the script's folder.
//   SandboxOptions says which setting stands for which rule of the profile, and where Windows enforces nothing.
// - The profile's "allow file-read* (literal node) (subpath folder)" becomes PlatformFiles.AllowRestrictedAccess on
//   node.exe and on the script's folder, made here before every start (it does nothing when the entry is there, as on
//   every start but the first, and nothing under Program Files, where no entry is needed).
// - The pinned Node 24.20.0 seeds its OpenSSL through CryptAcquireContext, which opens the process's own token. An
//   earlier restricted token did not let the child do that when Vault ran elevated (or with UAC off), and Node aborted
//   with "Assertion failed: ncrypto::CSPRNG(nullptr, 0)". SandboxedProcess now gives the child a default access list
//   that names it; README.md has the measurements.
// - O_NONBLOCK + write loop becomes SandboxedProcess.TryWriteStandardInput, which never waits either.
// - The 4096-byte POSIX read loop becomes StandardOutput.ReadAsync(4096 bytes), which also returns what is available.
// - process.terminate() (SIGTERM), then SIGKILL after a second: Windows has no SIGTERM for a windowless process. The
//   helper's standard input is closed (the worker scripts answer that by cancelling, as they answer SIGTERM on macOS),
//   then the job is ended a second later if the helper is still running.
// - Swift's deinit becomes Dispose(): it stops the helper the same way, without calling `stopped`, and also frees the
//   relay (BrowserProxy.Dispose). Swift frees both when the last reference goes; here the owner disposes.
// - @MainActor: `receive`, `stopped` and the deadline run through the ActorContext captured by the constructor.
// - Data passed to `receive` is a span over a pinned buffer that is erased when `receive` returns (Swift erases the
//   line it delivers in the same way); copy what must be kept.
// - The constructor takes `receive` and `stopped` before the parameters with defaults: C# allows no required parameter
//   after an optional one.
// - The internal constructor's relay factory is an addition for tests, as in BrowserProxy.

/// <summary>
/// A bounded, private pipe to a sandboxed helper. The relay alone can use the
/// account's network route; helpers never receive proxy credentials.
/// </summary>
public sealed class NodeHelperProcess : IDisposable
{
    public sealed class Failure : Exception, IEquatable<Failure>
    {
        public enum Case { Unavailable, InvalidRequest, Closed }

        public Case Kind { get; }

        private Failure(Case kind) => Kind = kind;

        public static Failure Unavailable => new(Case.Unavailable);
        public static Failure InvalidRequest => new(Case.InvalidRequest);
        public static Failure Closed => new(Case.Closed);

        /// <summary>Swift's <c>localizedDescription</c> for an error without <c>LocalizedError</c>.</summary>
        public override string Message =>
            string.Create(CultureInfo.InvariantCulture, $"The operation couldn’t be completed. (VaultCore.NodeHelperProcess.Failure error {(int)Kind}.)");

        public bool Equals(Failure? other) => other is not null && other.Kind == Kind;
        public override bool Equals(object? obj) => Equals(obj as Failure);
        public override int GetHashCode() => Kind.GetHashCode();
        public static bool operator ==(Failure? left, Failure? right) => left is null ? right is null : left.Equals(right);
        public static bool operator !=(Failure? left, Failure? right) => !(left == right);
    }

    /// <summary>Longest allowed run: a 40-expander backpack batch.</summary>
    public const double MaxTimeout = 1300;

    /// <summary>Requests of this many bytes or more (before the line feed) are refused.</summary>
    private const int MaximumRequest = 32768;
    /// <summary>A partial line longer than this stops the helper.</summary>
    private const int MaximumPending = 65536;
    private const int ChunkSize = 4096;
    /// <summary>Swift's <c>asyncAfter(deadline: .now() + 1)</c> between SIGTERM and SIGKILL.</summary>
    private static readonly TimeSpan TerminateGrace = TimeSpan.FromSeconds(1);

    private readonly SandboxedProcess process;
    private readonly BrowserProxy relay;
    private readonly ActorContext actor;
    private readonly CancellationTokenSource reader = new();
    private readonly CancellationTokenSource deadline = new();
    private readonly Lock gate = new();
    private readonly Lock writer = new();
    private readonly Action<ReadOnlySpan<byte>> receive;
    private readonly Action stopped;
    private bool active = true;
    private bool disposed;
    private int stopping;

    public bool IsRunning => process.IsRunning;
    public ushort RelayPort => relay.Port;
    public IReadOnlyList<string>? DestinationAudit => relay.DestinationAudit;

    /// <summary>For tests: the helper's process id, and its exit (it completes once the process is gone).</summary>
    internal int ProcessId => process.ProcessId;
    internal Task<int> Exited => process.Exited;

    /// <summary>For tests: what Windows reports about the helper's job, and whether the clipboard and window limits are in force.</summary>
    internal SandboxedJobLimits JobLimits => process.QueryJobLimits();
    internal bool UserInterfaceRestricted => process.UserInterfaceRestricted;

    public NodeHelperProcess(string runtime, string script, Action<ReadOnlySpan<byte>> receive, Action stopped,
        ProxyEndpoint? proxyEndpoint = null, double timeout = 100, bool auditDestinations = false)
        : this(runtime, script, receive, stopped, proxyEndpoint, timeout, auditDestinations, relays: null) { }

    internal NodeHelperProcess(string runtime, string script, Action<ReadOnlySpan<byte>> receive, Action stopped,
        ProxyEndpoint? proxyEndpoint, double timeout, bool auditDestinations, BrowserRelayFactory? relays)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(stopped);
        // Swift also requires /usr/bin/sandbox-exec here. SandboxedProcess needs nothing that a supported Windows lacks.
        if (!(timeout > 0) || !double.IsFinite(timeout) || timeout > MaxTimeout) throw Failure.Unavailable;
        this.receive = receive; this.stopped = stopped;
        actor = ActorContext.Capture();
        relay = new BrowserProxy(proxyEndpoint, certificateAuthority: null, BrowserProxy.SteamAllowedHosts, relays: relays);
        if (auditDestinations) relay.EnableDestinationAudit();
        try
        {
            // resolvingSymlinksInPath and the profile's realpath: links, junctions and short names resolved.
            var node = PlatformFiles.ResolveFinalPath(runtime);
            var main = PlatformFiles.ResolveFinalPath(script);
            var folder = Path.GetDirectoryName(main) ?? throw Failure.Unavailable;
            AllowHelperToRead(node);
            AllowHelperToRead(folder);
            process = SandboxedProcess.Start(SandboxOptions(node, [.. SandboxArguments(folder), main], folder));
        }
        catch (Exception error) when (error is PlatformException or ArgumentException or Failure)
        {
            relay.Dispose();
            throw Failure.Unavailable;
        }
        _ = Task.Run(() => ReadAsync(process.StandardOutput, reader.Token));
        _ = DeadlineAsync(timeout, deadline.Token);
    }

    /// <summary>
    /// The Windows counterpart of each rule of the Swift sandbox profile, as far as one exists. Everything named
    /// "Windows" below is enforced by the operating system on the helper process, whatever runs inside it; "Node" is
    /// the permission model of the runtime, a second layer inside the helper. The tests in HelperConfinementTests try
    /// each forbidden thing both ways.
    /// <list type="bullet">
    /// <item><c>(deny default)</c>, <c>(allow process-exec (literal node))</c>: Windows: the job allows one process and
    /// no leaving it (SingleProcess). Node: no child processes and worker threads (no --allow-child-process, no
    /// --allow-worker), native addons (no --allow-addons), WASI (no --allow-wasi), inspector (no --allow-inspector).</item>
    /// <item><c>(allow file-read* (literal node) (subpath folder) ...)</c>: Windows: the restricted token opens only
    /// what the Users group may read (the system folders, Program Files, and what AllowRestrictedAccess opened: node.exe
    /// and the script's folder). The user's profile, the vault folder, other programs' data in the profile, the
    /// registry hive of the user and Credential Manager are closed. Node: --allow-fs-read names the script's folder,
    /// with node_modules, and nothing else, so what the Users group may read elsewhere is refused by Node.</item>
    /// <item><c>(allow file-read-metadata)</c>: Node's permission model refuses metadata outside the folder too, and
    /// Windows refuses it in the user's folders; both are stricter.</item>
    /// <item><c>(deny file-write*)</c>: Windows: the restricted low-integrity token can create, change or delete
    /// nothing anywhere (tested in the profile, in AppData\LocalLow, in ProgramData, in the Windows temporary folder
    /// and in its own folder), nor write the registry. Node: no --allow-fs-write.</item>
    /// <item><c>(allow network-outbound (remote ip "localhost:port"))</c> and <c>(deny network-inbound)</c>: NOT ENFORCED
    /// on Windows. The helper is told to use the loopback relay (the relayPort field of each request), but nothing
    /// at the operating-system level stops it from connecting elsewhere or listening: without administrator rights
    /// there is no per-process firewall rule, an AppContainer cannot reach a loopback server without an
    /// administrator's exemption, and Node 24 has no network permission.</item>
    /// <item><c>sysctl-read</c>, <c>mach-lookup</c>, <c>/dev/urandom</c>: macOS services with no counterpart to grant.</item>
    /// </list>
    /// </summary>
    internal static SandboxedProcessOptions SandboxOptions(string executable, IReadOnlyList<string> arguments, string folder) => new()
    {
        Executable = executable,
        Arguments = arguments,
        WorkingDirectory = folder,
        // Swift: an empty environment. Windows programs need these three (without SystemRoot node.exe aborts);
        // nothing else of Vault's is passed on. The helper needs no PATH: it must not start anything.
        Environment = ChildEnvironment.FromCurrent(ChildEnvironment.SystemNames),
        LowIntegrity = true,
        RestrictedToken = true,
        SingleProcess = true,
        UserInterface = UserInterfaceRestriction.WhenAvailable,
        DiscardStandardError = true,
    };

    /// <summary>The switches for Node itself, in front of the script.</summary>
    internal static IReadOnlyList<string> SandboxArguments(string folder) =>
    [
        // Without these Node examines every folder above the script to resolve links, and Windows refuses the
        // helper those folders (EPERM). The paths given here are resolved already (ResolveFinalPath).
        "--preserve-symlinks", "--preserve-symlinks-main",
        // An existing folder is matched as a folder: a sibling whose name merely starts with the same text is not
        // granted (tested). Commas in the path are not separators.
        "--permission", "--allow-fs-read=" + folder,
    ];

    /// <summary>
    /// The profile's <c>allow file-read*</c> for node.exe and the script's folder. Where Vault may not change the
    /// access list (an installation under Program Files, which the Users group can read anyway) nothing is needed;
    /// if the helper cannot read its files after all, it ends at once and the caller sees it stop.
    /// </summary>
    private static void AllowHelperToRead(string path)
    {
        try { PlatformFiles.AllowRestrictedAccess(path); }
        catch (PlatformException error) when (error.IsAccessDenied) { }
    }

    /// <summary>
    /// Sends <paramref name="object"/> with <c>relayPort</c> set, as one line. The bytes are built in a pinned buffer
    /// without an intermediate string and erased afterwards. Throws <see cref="Failure.Closed"/> when the helper has
    /// stopped or does not take the line, and <see cref="Failure.InvalidRequest"/> when the line is too long.
    /// </summary>
    public void Send(JsonObject @object)
    {
        ArgumentNullException.ThrowIfNull(@object);
        lock (gate) { if (!active) throw Failure.Closed; }
        var data = new RequestBuffer();
        try
        {
            data.WriteObject(@object, relay.Port);
            if (data.Count >= MaximumRequest) throw Failure.InvalidRequest;
            data.Append((byte)'\n');
            bool written;
            lock (writer) { written = process.TryWriteStandardInput(data.Span); }
            if (!written)
            {
                Cancel();
                throw Failure.Closed;
            }
        }
        finally { data.Erase(); }
    }

    public void Cancel() => _ = CancelCore();

    /// <summary>Swift's <c>cancel()</c>; true when this call made the helper inactive.</summary>
    private bool CancelCore()
    {
        lock (gate)
        {
            if (!active) return false;
            active = false;
        }
        deadline.Cancel(); reader.Cancel();
        relay.Stop();
        process.CloseStandardInput();
        Stop();
        return true;
    }

    private void Deliver(byte[] line, int count)
    {
        lock (gate) { if (!active) return; }
        receive(line.AsSpan(0, count));
    }

    private void Ended()
    {
        if (CancelCore()) stopped();
    }

    /// <summary>Swift's <c>deinit</c>: stops the helper and the relay without reporting it, and frees both.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            // No callback runs after Dispose, as none can reach a deallocated Swift object.
            active = false;
        }
        deadline.Cancel(); reader.Cancel();
        relay.Dispose();
        process.CloseStandardInput();
        Stop();
    }

    /// <summary>
    /// Swift's <c>stop(_:profile:)</c>: SIGTERM, then SIGKILL after a second if the helper still runs. On Windows the
    /// polite request is the end of its input (closed by the callers); the job is ended a second later.
    /// </summary>
    private void Stop()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        _ = StopAsync(process);
    }

    private static async Task StopAsync(SandboxedProcess process)
    {
        _ = await Task.WhenAny(process.Exited, Task.Delay(TerminateGrace)).ConfigureAwait(false);
        // Kills the job if the helper is still running, waits until it is gone and releases the handles.
        process.Dispose();
    }

    private async Task DeadlineAsync(double timeout, CancellationToken cancellationToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(timeout), cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (cancellationToken.IsCancellationRequested) return;
        actor.Post(Ended);
    }

    private async Task ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var pending = CredentialBytes.Allocate(MaximumPending + ChunkSize);
        var chunk = CredentialBytes.Allocate(ChunkSize);
        var count = 0;
        ExceptionDispatchInfo? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                try { read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false); }
                // Swift's loop ends on any read error (`guard count > 0 else { break }`).
                catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { break; }
                if (read <= 0) break;
                // StandardOutput.ReadAsync returns the bytes available, like POSIX read: it never waits for a full
                // buffer, which would stall a helper that is waiting for the app's next command.
                chunk.AsSpan(0, read).CopyTo(pending.AsSpan(count));
                count += read;
                CryptographicOperations.ZeroMemory(chunk);
                if (count > MaximumPending) break;
                int end;
                while ((end = pending.AsSpan(0, count).IndexOf((byte)'\n')) >= 0)
                {
                    var line = CredentialBytes.Allocate(end);
                    pending.AsSpan(0, end).CopyTo(line);
                    pending.AsSpan(end + 1, count - end - 1).CopyTo(pending);
                    CryptographicOperations.ZeroMemory(pending.AsSpan(count - end - 1, end + 1));
                    count -= end + 1;
                    try { await actor.InvokeAsync(() => Deliver(line, line.Length)).ConfigureAwait(false); }
                    finally { CryptographicOperations.ZeroMemory(line); }
                }
            }
        }
        catch (Exception error)
        {
            // The read's own cancellation ends the loop above, so only `receive` can get here (a bug of the caller's;
            // Swift's closure cannot throw). Stop the helper, then raise the error on the context `receive` runs on.
            failure = ExceptionDispatchInfo.Capture(error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pending);
            CryptographicOperations.ZeroMemory(chunk);
        }
        await actor.InvokeAsync(Ended).ConfigureAwait(false);
        if (failure is not null) actor.Post(failure.Throw);
    }

    /// <summary>
    /// <c>JSONSerialization.data(withJSONObject:)</c> into a pinned buffer that is erased when it grows and at the end,
    /// in VaultJson's (Swift's) format, so that no secret passes through a managed string.
    /// </summary>
    private sealed class RequestBuffer
    {
        private byte[] buffer = CredentialBytes.Allocate(1024);

        public int Count { get; private set; }

        public ReadOnlySpan<byte> Span => buffer.AsSpan(0, Count);

        public void Erase()
        {
            CryptographicOperations.ZeroMemory(buffer);
            Count = 0;
        }

        public void Append(byte value) => Append([value]);

        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (Count + bytes.Length > buffer.Length)
            {
                var larger = CredentialBytes.Allocate(Math.Max(buffer.Length * 2, Count + bytes.Length));
                buffer.AsSpan(0, Count).CopyTo(larger);
                CryptographicOperations.ZeroMemory(buffer);
                buffer = larger;
            }
            bytes.CopyTo(buffer.AsSpan(Count));
            Count += bytes.Length;
        }

        /// <summary>The caller's members (a "relayPort" member is replaced, as Swift's subscript does), then relayPort.</summary>
        public void WriteObject(JsonObject value, ushort relayPort)
        {
            Append((byte)'{');
            var first = true;
            foreach (var member in value)
            {
                if (string.Equals(member.Key, "relayPort", StringComparison.Ordinal)) continue;
                if (!first) Append((byte)',');
                first = false;
                WriteString(member.Key);
                Append((byte)':');
                Write(member.Value);
            }
            if (!first) Append((byte)',');
            WriteString("relayPort");
            Append((byte)':');
            Append(Encoding.ASCII.GetBytes(relayPort.ToString(CultureInfo.InvariantCulture)));
            Append((byte)'}');
        }

        private void Write(JsonNode? node)
        {
            switch (node)
            {
                case null:
                    Append("null"u8);
                    break;
                case JsonObject value:
                    Append((byte)'{');
                    var first = true;
                    foreach (var member in value)
                    {
                        if (!first) Append((byte)',');
                        first = false;
                        WriteString(member.Key);
                        Append((byte)':');
                        Write(member.Value);
                    }
                    Append((byte)'}');
                    break;
                case JsonArray value:
                    Append((byte)'[');
                    for (var i = 0; i < value.Count; i++)
                    {
                        if (i > 0) Append((byte)',');
                        Write(value[i]);
                    }
                    Append((byte)']');
                    break;
                default:
                    if (node.GetValueKind() == JsonValueKind.String) WriteString(node.GetValue<string>());
                    // Numbers, true, false: never secret. VaultJson writes them the same way.
                    else Append(Encoding.UTF8.GetBytes(node.ToJsonString()));
                    break;
            }
        }

        /// <summary>VaultJson's escaping (Swift's: <c>\/</c> for a slash), UTF-8 encoded straight into the buffer.</summary>
        private void WriteString(string value)
        {
            Append((byte)'"');
            Span<byte> encoded = stackalloc byte[4];
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                switch (c)
                {
                    case '"': Append("\\\""u8); break;
                    case '\\': Append("\\\\"u8); break;
                    case '/': Append("\\/"u8); break;
                    case '\b': Append("\\b"u8); break;
                    case '\f': Append("\\f"u8); break;
                    case '\n': Append("\\n"u8); break;
                    case '\r': Append("\\r"u8); break;
                    case '\t': Append("\\t"u8); break;
                    case < ' ' or '\u007f':
                        Append("\\u00"u8);
                        Append([HexDigit(c >> 4), HexDigit(c & 0xF)]);
                        break;
                    default:
                        // A lone surrogate becomes U+FFFD, as Encoding.UTF8 (and so VaultJson) writes it.
                        Rune rune;
                        if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        {
                            rune = new Rune(c, value[i + 1]);
                            i++;
                        }
                        else rune = char.IsSurrogate(c) ? Rune.ReplacementChar : new Rune(c);
                        var length = rune.EncodeToUtf8(encoded);
                        Append(encoded[..length]);
                        encoded.Clear();
                        break;
                }
            }
            Append((byte)'"');
        }

        private static byte HexDigit(int value) => (byte)(value < 10 ? '0' + value : 'a' + value - 10);
    }
}
