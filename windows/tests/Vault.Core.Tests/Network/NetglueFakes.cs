using System.Text;

namespace Vault.Core.Tests;

/// <summary>
/// An <see cref="IVaultTransfer"/> that records what the network hands to the transport and answers as told.
/// It keeps the buffers it was given, so a test can check that the network erased them after the call.
/// </summary>
internal sealed class NetglueFakeTransfer : IVaultTransfer
{
    private readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The answer.
    public int Code { get; set; }
    public int ResponseStatus { get; set; } = 200;
    public byte[] ResponseBody { get; set; } = [];
    public byte[] ResponseHeaders { get; set; } = [];
    /// <summary>When set, the transfer waits for it (or for a cancellation it honours) before answering.</summary>
    public TaskCompletionSource? Gate { get; set; }
    /// <summary>libcurl aborts a cancelled transfer with CURLE_ABORTED_BY_CALLBACK (42). False: finish anyway.</summary>
    public bool HonoursCancellation { get; set; } = true;

    // What was sent, copied when it was sent.
    public bool Sent { get; private set; }
    public string? Url { get; private set; }
    public string? Method { get; private set; }
    public string? HeaderLines { get; private set; }
    public byte[]? Body { get; private set; }
    public string? Proxy { get; private set; }
    public string? Username { get; private set; }
    public string? Password { get; private set; }
    public int TimeoutMilliseconds { get; private set; }
    public string? CertificateAuthority { get; private set; }

    // The buffers themselves.
    public ReadOnlyMemory<byte> UrlBuffer { get; private set; }
    public ReadOnlyMemory<byte> HeaderBuffer { get; private set; }
    public ReadOnlyMemory<byte>? BodyBuffer { get; private set; }
    public ReadOnlyMemory<byte> UsernameBuffer { get; private set; }
    public ReadOnlyMemory<byte> PasswordBuffer { get; private set; }

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int CancelCount { get; private set; }
    public bool Disposed { get; private set; }

    public void Cancel()
    {
        CancelCount++;
        _ = cancelled.TrySetResult();
    }

    public async Task<int> SendAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> headers, ReadOnlyMemory<byte>? body,
        string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority)
    {
        Sent = true;
        Url = Encoding.UTF8.GetString(url.Span); Method = method; HeaderLines = Encoding.UTF8.GetString(headers.Span);
        Body = body?.ToArray(); Proxy = proxy; Username = Encoding.UTF8.GetString(username.Span); Password = Encoding.UTF8.GetString(password.Span);
        TimeoutMilliseconds = timeoutMilliseconds; CertificateAuthority = certificateAuthority;
        UrlBuffer = url; HeaderBuffer = headers; BodyBuffer = body; UsernameBuffer = username; PasswordBuffer = password;
        _ = Started.TrySetResult();
        if (HonoursCancellation && cancelled.Task.IsCompleted) return 42;
        if (Gate is { } gate)
        {
            _ = HonoursCancellation ? await Task.WhenAny(gate.Task, cancelled.Task) : await Task.WhenAny(gate.Task);
            if (HonoursCancellation && cancelled.Task.IsCompleted) return 42;
        }
        return Code;
    }

    // Body is taken by the recorded request body; the response body is the interface's.
    ReadOnlyMemory<byte> IVaultTransfer.Body => ResponseBody;
    public ReadOnlyMemory<byte> Headers => ResponseHeaders;
    public int Status => ResponseStatus;

    public void Dispose() => Disposed = true;

    internal static bool IsErased(ReadOnlyMemory<byte> buffer) => !buffer.Span.ContainsAnyExcept((byte)0);
}

/// <summary>Makes <see cref="NetglueFakeTransfer"/>s for a network and keeps them for the test.</summary>
internal sealed class NetglueTransfers
{
    private readonly Lock gate = new();
    private readonly List<NetglueFakeTransfer> made = [];

    /// <summary>Sets up each new transfer before the network uses it.</summary>
    public Action<NetglueFakeTransfer> Prepare { get; set; } = _ => { };

    public IReadOnlyList<NetglueFakeTransfer> Made
    {
        get { lock (gate) return [.. made]; }
    }

    public NetglueFakeTransfer Last => Made[^1];

    public IVaultTransfer Create()
    {
        var transfer = new NetglueFakeTransfer();
        Prepare(transfer);
        lock (gate) made.Add(transfer);
        return transfer;
    }

    public SteamNetwork Network(string? certificateAuthority = null) => new(certificateAuthority, Create);
}

/// <summary>An <see cref="IVaultBrowserProxy"/> that records how it was used.</summary>
internal sealed class NetglueFakeRelay : IVaultBrowserProxy
{
    public ushort Port { get; init; } = 4242;
    public string? Destinations { get; set; }
    public bool AuditEnabled { get; private set; }
    public int CancelCount { get; private set; }
    public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int DisposeCount;

    public void EnableDestinationAudit() => AuditEnabled = true;
    public string? CopyDestinations() => Destinations;
    public void Cancel() => CancelCount++;

    public void Dispose()
    {
        _ = Interlocked.Increment(ref DisposeCount);
        _ = Disposed.TrySetResult();
    }
}

/// <summary>A <see cref="BrowserRelayFactory"/> that records its arguments and returns a fake relay (or null).</summary>
internal sealed class NetglueRelays
{
    public int Calls { get; private set; }
    public string? Proxy { get; private set; }
    public string? Username { get; private set; }
    public string? Password { get; private set; }
    public string? CertificateAuthority { get; private set; }
    public string? AllowedHosts { get; private set; }
    public string? BlockedHosts { get; private set; }
    public bool Fails { get; set; }
    public NetglueFakeRelay Relay { get; } = new();

    public IVaultBrowserProxy? Create(string proxy, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        string? certificateAuthority, string? allowedHosts, string? blockedHosts)
    {
        Calls++;
        Proxy = proxy; Username = Encoding.UTF8.GetString(username); Password = Encoding.UTF8.GetString(password);
        CertificateAuthority = certificateAuthority; AllowedHosts = allowedHosts; BlockedHosts = blockedHosts;
        return Fails ? null : Relay;
    }
}
