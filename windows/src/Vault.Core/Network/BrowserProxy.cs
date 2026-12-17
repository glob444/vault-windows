using System.Security.Cryptography;
using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserProxy.swift. The relay is an IVaultBrowserProxy from
// VaultTransport.CreateBrowserProxy (Transport/VaultTransport.cs) in place of the C relay.
// - Swift frees the relay in deinit, off the calling thread; here Dispose() does the same. Dispose a relay you
//   no longer need: unlike Swift, dropping the last reference does not stop it at once.
// - The internal constructors take an optional relay factory, an addition for tests (Swift's C functions cannot
//   be replaced); the public behaviour is unchanged.

/// <summary>Creates the relay: <c>vault_browser_proxy_create_with_host_rules</c> and its narrower variants.</summary>
internal delegate IVaultBrowserProxy? BrowserRelayFactory(string proxy, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
    string? certificateAuthority, string? allowedHosts, string? blockedHosts);

/// <summary>
/// Local SOCKS5 transport for Chrome. Only the transport receives upstream credentials;
/// the browser sees an ephemeral loopback port and retains end-to-end TLS.
/// </summary>
public sealed class BrowserProxy : IDisposable
{
    /// <summary>Steam helper destinations. Wildcards match subdomains, not the bare domain.</summary>
    public static IReadOnlyList<string> SteamAllowedHosts { get; } =
        ["*.steamserver.net", "*.steampowered.com", "steamcommunity.com", "*.steamcontent.com"];

    /// <summary>
    /// Hosts that carry only Steam's game pictures and trailers: most of a store
    /// page's bytes, and none of its code. Exact names, so page files keep loading.
    /// </summary>
    public static IReadOnlyList<string> SteamMediaHosts { get; } =
        [.. new[] { "shared", "video" }.SelectMany(name => new[] { "akamai.", "fastly.", "cloudflare.", "" }.Select(cdn => $"{name}.{cdn}steamstatic.com"))];

    /// <summary>The size of Swift's buffer for the audit, terminating zero included.</summary>
    private const int AuditCapacity = 16384;

    public ProxyEndpoint? Endpoint { get; }
    public IReadOnlyList<string> BlockedHosts { get; }
    public ushort Port { get; }
    private readonly IVaultBrowserProxy relay;
    private int disposed;

    /// <summary>Prevent a single rule from injecting extra transport rules or truncating one.</summary>
    private static string? Rules(IReadOnlyList<string>? hosts)
    {
        if (hosts is null) return null;
        if (hosts.Any(host => host.Length == 0 || host.Contains('\0', StringComparison.Ordinal)
                || host.Contains('\n', StringComparison.Ordinal) || host.Contains('\r', StringComparison.Ordinal)))
        {
            throw ProxyError.BrowserRelay;
        }
        return string.Join("\n", hosts);
    }

    /// <summary>
    /// A null list preserves browser routing; an empty list denies all destinations.
    /// Blocked hosts are refused on every relay, before anything is sent upstream.
    /// </summary>
    public BrowserProxy(ProxyEndpoint? endpoint, IReadOnlyList<string>? allowedHosts = null, IReadOnlyList<string>? blockedHosts = null)
        : this(endpoint, certificateAuthority: null, allowedHosts, blockedHosts) { }

    /// <summary>Test fixtures can trust a local CA without changing public certificate policy.</summary>
    internal BrowserProxy(ProxyEndpoint? endpoint, string? certificateAuthority, IReadOnlyList<string>? allowedHosts = null,
        IReadOnlyList<string>? blockedHosts = null, BrowserRelayFactory? relays = null)
    {
        blockedHosts ??= [];
        var address = endpoint?.ValidatedURL() ?? "";
        string? allowed = Rules(allowedHosts), blocked = Rules(blockedHosts.Count == 0 ? null : blockedHosts);
        var user = Pinned(endpoint?.Username ?? "");
        var secret = Pinned(endpoint?.Password ?? "");
        IVaultBrowserProxy? created;
        try
        {
            created = (relays ?? VaultTransport.CreateBrowserProxy)(address, user, secret, certificateAuthority, allowed, blocked);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(user);
            CryptographicOperations.ZeroMemory(secret);
        }
        relay = created ?? throw ProxyError.BrowserRelay;
        Endpoint = endpoint; BlockedHosts = [.. blockedHosts];
        Port = relay.Port;
    }

    public BrowserProxy(CredentialProxyEndpoint? credentialEndpoint, IReadOnlyList<string>? allowedHosts = null)
        : this(credentialEndpoint, certificateAuthority: null, allowedHosts) { }

    internal BrowserProxy(CredentialProxyEndpoint? credentialEndpoint, string? certificateAuthority, IReadOnlyList<string>? allowedHosts = null,
        BrowserRelayFactory? relays = null)
    {
        var allowed = Rules(allowedHosts);
        var owned = credentialEndpoint?.IndependentCopy();
        try
        {
            var username = owned?.Username ?? new CredentialBytes([]);
            var password = owned?.Password ?? new CredentialBytes([]);
            // Swift's withCString: the relay borrows erasable copies only for the call; it keeps copies of its own.
            var user = username.PinnedCopy();
            var secret = password.PinnedCopy();
            IVaultBrowserProxy? created;
            try
            {
                created = (relays ?? VaultTransport.CreateBrowserProxy)(owned?.Address ?? "", user, secret, certificateAuthority, allowed, null);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(user);
                CryptographicOperations.ZeroMemory(secret);
            }
            // Native relay owns erasable copies. Never populate the legacy string endpoint.
            relay = created ?? throw ProxyError.BrowserRelay;
            Endpoint = null; BlockedHosts = []; Port = relay.Port;
        }
        finally { owned?.Zeroize(); }
    }

    /// <summary>S0 evidence only: never log or persist this snapshot.</summary>
    public void EnableDestinationAudit() => relay.EnableDestinationAudit();

    public IReadOnlyList<string>? DestinationAudit
    {
        get
        {
            // vault_browser_proxy_copy_destinations into a 16 KiB buffer fails when the list does not fit.
            if (relay.CopyDestinations() is not { } text || Encoding.UTF8.GetByteCount(text) + 1 > AuditCapacity) return null;
            // String(cString:) ends at the first zero.
            var end = text.IndexOf('\0', StringComparison.Ordinal);
            return SplitLines(end < 0 ? text : text[..end]);
        }
    }

    /// <summary>
    /// Swift's <c>split(separator: "\n")</c> on a String: empty pieces are dropped, and "\r\n" is one Character,
    /// so a line feed right after a carriage return does not separate.
    /// </summary>
    private static List<string> SplitLines(string text)
    {
        List<string> pieces = [];
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n' || (i > 0 && text[i - 1] == '\r')) continue;
            if (i > start) pieces.Add(text[start..i]);
            start = i + 1;
        }
        if (text.Length > start) pieces.Add(text[start..]);
        return pieces;
    }

    public void Stop() => relay.Cancel();

    /// <summary>Swift's <c>deinit</c>: stop, then free the relay off the calling thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Stop();
        // Joining cancelled handshakes must not block the UI or vault locking.
        _ = Task.Run(relay.Dispose);
    }

    /// <summary>UTF-8 of a legacy string credential in a pinned buffer the caller erases.</summary>
    private static byte[] Pinned(string text)
    {
        var bytes = CredentialBytes.Allocate(Encoding.UTF8.GetByteCount(text));
        _ = Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }
}
