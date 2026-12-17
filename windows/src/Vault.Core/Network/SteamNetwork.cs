using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamNetwork.swift.
//
// On macOS the transfer is libcurl behind Sources/VaultTransport; here it is an IVaultTransfer from
// VaultTransport.CreateTransfer() (Transport/VaultTransport.cs), whose members mirror the C functions.
// - Swift runs the blocking C call on DispatchQueue.global inside withTaskCancellationHandler, whose onCancel
//   cancels the transfer. Here the transfer runs on the thread pool (Task.Run) and a CancellationToken
//   registration cancels it. As in Swift the call still waits for the transfer to end: a transfer aborted by
//   cancellation reports its transport code (42) as ProxyError.connection / directConnection, and a request
//   cancelled before it starts, or after it finished, throws OperationCanceledException (CancellationError).
// - withCString/withBytes become independent pinned copies passed as ReadOnlyMemory and erased afterwards.
// - The internal constructor taking a transfer factory is an addition for tests (Swift's C function cannot be
//   replaced); the public behaviour is unchanged.

/// <summary>
/// The only HTTP transport used for Steam. Every operation captures a generation;
/// changing policy invalidates its remaining steps (including auth polling).
/// </summary>
public sealed class SteamNetwork
{
    private sealed class Transfer : IDisposable
    {
        internal IVaultTransfer Handle { get; }

        internal Transfer(Func<IVaultTransfer?> create) => Handle = create() ?? throw SteamWebError.BadResponse;

        internal void Cancel() => Handle.Cancel();

        public void Dispose() => Handle.Dispose();
    }

    private readonly System.Threading.Lock mutex = new();
    private ProxySettings? settings;
    private CredentialProxySettings? credentialSettings;
    private Guid generation = Guid.NewGuid();
    private readonly Dictionary<Guid, Transfer> active = [];
    private readonly string? certificateAuthority;
    private readonly Func<IVaultTransfer?> createTransfer;

    /// <summary>Locked until the encrypted policy has been loaded.</summary>
    public SteamNetwork() : this(null, VaultTransport.CreateTransfer) { }

    /// <summary>Isolated TLS fixtures still verify certificates. No public trust override.</summary>
    internal SteamNetwork(string certificateAuthority) : this(certificateAuthority, VaultTransport.CreateTransfer) { }

    /// <summary>Tests: the same network over another transfer implementation.</summary>
    internal SteamNetwork(string? certificateAuthority, Func<IVaultTransfer?> createTransfer)
    {
        this.certificateAuthority = certificateAuthority;
        this.createTransfer = createTransfer;
    }

    /// <summary>
    /// Save and switch atomically with respect to request registration. Never
    /// display an enabled policy while a previous direct socket is still alive.
    /// </summary>
    public void Configure(ProxySettings settings, Action? persist = null)
    {
        lock (mutex)
        {
            if (active.Count != 0) throw ProxyError.Busy;
            persist?.Invoke();
            credentialSettings?.Zeroize(); credentialSettings = null;
            this.settings = settings;
            generation = Guid.NewGuid();
        }
    }

    /// <summary>
    /// A new account's own port, saved by an ordinary account save. Accepted
    /// only when ports were added and nothing else differs, so no existing
    /// route moves and running requests keep their generation.
    /// </summary>
    public bool AdoptNewAccountPorts(ProxySettings proposed)
    {
        lock (mutex)
        {
            if (settings is not { } expected || expected.AccountPorts is not { } known || proposed.AccountPorts is not { } added
                || !known.Assigned.All(pair => added.Assigned.TryGetValue(pair.Key, out var port) && port == pair.Value))
            {
                return false;
            }
            expected = expected with { AccountPorts = known with { Assigned = added.Assigned } };
            if (expected != proposed) return false;
            settings = proposed;
            return true;
        }
    }

    /// <summary>The network owns a deep copy; caller erasure cannot silently change a route.</summary>
    public void Configure(CredentialProxySettings settings, Action? persist = null)
    {
        lock (mutex)
        {
            if (active.Count != 0) throw ProxyError.Busy;
            var owned = settings.IndependentCopy();
            try { persist?.Invoke(); }
            catch
            {
                owned.Zeroize();
                throw;
            }
            credentialSettings?.Zeroize(); credentialSettings = owned;
            this.settings = null; generation = Guid.NewGuid();
        }
    }

    public void Lock()
    {
        lock (mutex)
        {
            credentialSettings?.Zeroize(); credentialSettings = null;
            settings = null; generation = Guid.NewGuid();
            foreach (var transfer in active.Values) transfer.Cancel();
        }
    }

    public SteamConnection Connection(Guid? accountID = null)
    {
        lock (mutex) return new SteamConnection(this, generation, accountID);
    }

    private ProxyEndpoint? Begin(SteamConnection connection, Guid id, Transfer transfer)
    {
        lock (mutex)
        {
            if (settings is not { } current) throw credentialSettings is null ? ProxyError.Locked : ProxyError.Unsupported;
            if (connection.Generation != generation) throw ProxyError.Changed;
            var endpoint = current.Route(connection.AccountID);
            active[id] = transfer;
            return endpoint;
        }
    }

    private CredentialProxyEndpoint? BeginBytes(SteamConnection connection, Guid id, Transfer transfer)
    {
        lock (mutex)
        {
            if (credentialSettings is not { } current) throw settings is null ? ProxyError.Locked : ProxyError.Unsupported;
            if (connection.Generation != generation) throw ProxyError.Changed;
            var endpoint = current.Route(connection.AccountID)?.IndependentCopy();
            active[id] = transfer;
            return endpoint;
        }
    }

    private void Finish(Guid id)
    {
        lock (mutex) _ = active.Remove(id);
    }

    private bool IsCurrentByteConnection(SteamConnection connection)
    {
        lock (mutex) return generation == connection.Generation && credentialSettings is not null;
    }

    /// <summary>Swift's <c>deinit { credentialSettings?.zeroize() }</c>.</summary>
    ~SteamNetwork() => credentialSettings?.Zeroize();

    internal async Task<CredentialHTTPResponse> SendAsync(CredentialHTTPRequest request, SteamConnection connection, CancellationToken cancellationToken)
    {
        var owned = request.Snapshot();
        try
        {
            using var transfer = new Transfer(createTransfer);
            var id = Guid.NewGuid();
            var endpoint = BeginBytes(connection, id, transfer);
            try
            {
                CredentialHTTPResponse result;
                using (cancellationToken.Register(transfer.Cancel))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    result = await Task.Run(async () =>
                    {
                        var username = endpoint?.Username ?? new CredentialBytes([]);
                        var password = endpoint?.Password ?? new CredentialBytes([]);
                        var code = await owned.UrlBytes.WithIndependentCopyAsync(url =>
                            owned.HeaderBytes.WithIndependentCopyAsync(headers =>
                                username.WithIndependentCopyAsync(user =>
                                    password.WithIndependentCopyAsync(secret =>
                                        owned.BodyBytes.WithIndependentCopyAsync(body =>
                                            transfer.Handle.SendAsync(url, owned.Method, headers, owned.HasBody ? (ReadOnlyMemory<byte>?)body : null,
                                                endpoint?.Address ?? "", user, secret, owned.TimeoutMilliseconds, certificateAuthority))))))
                            .ConfigureAwait(false);
                        if (code != 0) throw endpoint is null ? ProxyError.DirectConnection(code) : ProxyError.Connection(code);
                        var bodyCopy = new CredentialBytes(transfer.Handle.Body.Span);
                        var headerCopy = new CredentialBytes(transfer.Handle.Headers.Span);
                        return new CredentialHTTPResponse(transfer.Handle.Status, bodyCopy, headerCopy);
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    result.Zeroize();
                    throw new OperationCanceledException(cancellationToken);
                }
                // Lock/policy invalidation also applies if cancellation races with completion.
                if (!IsCurrentByteConnection(connection)) { result.Zeroize(); throw ProxyError.Changed; }
                return result;
            }
            finally
            {
                endpoint?.Zeroize();
                Finish(id);
            }
        }
        finally { owned.Zeroize(); }
    }

    internal async Task<(byte[] Data, HTTPURLResponse Response)> SendAsync(URLRequest request, SteamConnection connection, CancellationToken cancellationToken)
    {
        // URLRequest is a value in Swift: what is sent is fixed when send is called.
        var url = request.Url;
        if (SwiftURL.Scheme(url) != "https" || !SwiftURL.HasHost(url) || SwiftURL.HasUserInfo(url)) throw SteamWebError.BadResponse;
        var headers = request.AllHTTPHeaderFields.ToList();
        // Checked per UTF-16 unit. Swift compares Characters, so its check misses a "\r\n" pair (one grapheme);
        // libcurl would then split that header in two. Refusing it here closes that header injection.
        if (!headers.All(field =>
                !field.Key.AsSpan().ContainsAny('\r', '\n', '\0') && !field.Key.Contains(':', StringComparison.Ordinal)
                && !field.Value.AsSpan().ContainsAny('\r', '\n', '\0')
                && field.Key.ToLowerInvariant() is not ("proxy-authorization" or "host")))
        {
            throw SteamWebError.BadResponse;
        }
        var method = request.HttpMethod;
        var requestBody = request.HttpBody;
        var timeout = request.TimeoutInterval;
        using var transfer = new Transfer(createTransfer);
        var id = Guid.NewGuid();
        var endpoint = Begin(connection, id, transfer);
        try
        {
            var proxy = endpoint?.ValidatedURL() ?? "";
            (byte[] Data, HTTPURLResponse Response) result;
            using (cancellationToken.Register(transfer.Cancel))
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = await Task.Run(async () =>
                {
                    var address = Pinned(url.OriginalString);
                    var lines = Pinned(string.Join("\n", headers.Select(field => field.Key + ": " + field.Value)));
                    var user = Pinned(endpoint?.Username ?? "");
                    var secret = Pinned(endpoint?.Password ?? "");
                    int code;
                    try
                    {
                        // An empty Data has no base address in Swift, so it is sent as no body at all.
                        // (The cast matters: a null byte[] would convert to an empty, non-null ReadOnlyMemory.)
                        code = await transfer.Handle.SendAsync(address, method, lines, requestBody is { Length: > 0 } body ? (ReadOnlyMemory<byte>?)body : null,
                            proxy, user, secret, (int)SwiftMath.Max(100, SwiftMath.Min(20_000, timeout * 1000)), certificateAuthority).ConfigureAwait(false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(lines);
                        CryptographicOperations.ZeroMemory(user);
                        CryptographicOperations.ZeroMemory(secret);
                    }
                    if (code != 0) throw endpoint is null ? ProxyError.DirectConnection(code) : ProxyError.Connection(code);
                    var data = transfer.Handle.Body.ToArray();
                    // Ignore interim CONNECT / 100 response headers.
                    var blocks = Encoding.UTF8.GetString(transfer.Handle.Headers.Span).Split("\r\n\r\n");
                    var last = blocks.LastOrDefault(block => block.StartsWith("HTTP/", StringComparison.Ordinal)) ?? "";
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var line in last.Split("\r\n").Skip(1))
                    {
                        var colon = line.IndexOf(':', StringComparison.Ordinal);
                        if (colon >= 0) fields[line[..colon]] = TrimmingWhitespaces(line[(colon + 1)..]);
                    }
                    return (data, new HTTPURLResponse(url, transfer.Handle.Status, fields));
                }, CancellationToken.None).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally { Finish(id); }
    }

    /// <summary>UTF-8 in a pinned buffer the caller erases.</summary>
    private static byte[] Pinned(string text)
    {
        var bytes = CredentialBytes.Allocate(Encoding.UTF8.GetByteCount(text));
        _ = Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    /// <summary><c>trimmingCharacters(in: .whitespaces)</c>: tab and Unicode space separators, not newlines.</summary>
    private static string TrimmingWhitespaces(string text)
    {
        static bool IsWhitespace(char c) => c == '\t' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        int first = 0, last = text.Length;
        while (first < last && IsWhitespace(text[first])) first++;
        while (last > first && IsWhitespace(text[last - 1])) last--;
        return text[first..last];
    }
}

/// <summary>A route captured from a <see cref="SteamNetwork"/>: its generation and account.</summary>
public sealed class SteamConnection
{
    private readonly SteamNetwork network;
    internal Guid Generation { get; }
    internal Guid? AccountID { get; }

    internal SteamConnection(SteamNetwork network, Guid generation, Guid? accountID)
    {
        this.network = network; Generation = generation; AccountID = accountID;
    }

    /// <summary>A connection of a network that was never configured: every request fails as locked.</summary>
    public static SteamConnection Blocked => new SteamNetwork().Connection();

    public Task<CredentialHTTPResponse> SendAsync(CredentialHTTPRequest request, CancellationToken cancellationToken = default) =>
        network.SendAsync(request, this, cancellationToken);

    public Task<(byte[] Data, HTTPURLResponse Response)> SendAsync(URLRequest request, CancellationToken cancellationToken = default) =>
        network.SendAsync(request, this, cancellationToken);
}
