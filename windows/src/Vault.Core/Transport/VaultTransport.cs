namespace Vault.Core;

// The C# face of Sources/VaultTransport/include/VaultTransport.h. On macOS these calls are
// libcurl; on Windows they are a managed implementation in this folder. The contract is the
// C header's, so SteamNetwork.cs and BrowserProxy.cs port line for line.

/// <summary>
/// One HTTPS request over an explicit route (<c>vault_transfer</c>). All credentials and
/// responses stay in memory. No redirect is followed and no direct retry is made.
/// </summary>
public interface IVaultTransfer : IDisposable
{
    /// <summary><c>vault_transfer_cancel</c>. Safe from any thread, before, during or after <see cref="SendAsync"/>.</summary>
    void Cancel();

    /// <summary>
    /// <c>vault_transfer_send</c>. Returns 0 on success, otherwise the libcurl <c>CURLcode</c> that
    /// libcurl would have returned for the same failure (7 could not connect, 28 timed out, 35/60 TLS,
    /// 42 cancelled, 43 bad argument, 56 receive failure, 97 proxy handshake, ...).
    /// </summary>
    /// <param name="url">The absolute https URL, as UTF-8.</param>
    /// <param name="method">The HTTP method, e.g. "GET" or "POST".</param>
    /// <param name="headers">Request header lines separated by "\n", as UTF-8: "Name: value".</param>
    /// <param name="body">The request body, or null for a request without one. An empty body is still a body.</param>
    /// <param name="proxy">"" for an explicitly direct route, else "http://host:port", "https://host:port" or "socks5h://host:port". Anything else returns 43.</param>
    /// <param name="username">Proxy user name as UTF-8; empty for none.</param>
    /// <param name="password">Proxy password as UTF-8; empty for none.</param>
    /// <param name="timeoutMilliseconds">Total time allowed. Connecting is allowed the smaller of this and 8000 ms.</param>
    /// <param name="certificateAuthority">Path of a PEM file to trust instead of the system roots (test fixtures only), or null.</param>
    Task<int> SendAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> headers, ReadOnlyMemory<byte>? body,
        string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority);

    /// <summary><c>vault_transfer_body</c>: the decoded response body (at most 8 MiB), valid until disposal.</summary>
    ReadOnlyMemory<byte> Body { get; }

    /// <summary>
    /// <c>vault_transfer_headers</c>: every response header block received, exactly as on the wire and in order
    /// (a proxy's CONNECT reply and any 1xx blocks first), each ending with an empty line; at most 128 KiB.
    /// </summary>
    ReadOnlyMemory<byte> Headers { get; }

    /// <summary><c>vault_transfer_status</c>: the final HTTP status code.</summary>
    int Status { get; }
}

/// <summary>Account-scoped loopback SOCKS5 relay (<c>vault_browser_proxy</c>). Upstream credentials remain in memory.</summary>
public interface IVaultBrowserProxy : IDisposable
{
    /// <summary><c>vault_browser_proxy_port</c>: the loopback port the relay listens on.</summary>
    ushort Port { get; }

    /// <summary><c>vault_browser_proxy_enable_destination_audit</c>: opt-in, bounded, in-memory host audit.</summary>
    void EnableDestinationAudit();

    /// <summary><c>vault_browser_proxy_copy_destinations</c>: newline-separated hosts, or null when the audit is off or overflowed.</summary>
    string? CopyDestinations();

    /// <summary><c>vault_browser_proxy_cancel</c>: stop accepting and drop every connection. Idempotent.</summary>
    void Cancel();
}

public static class VaultTransport
{
    /// <summary><c>vault_transfer_create</c>.</summary>
    public static IVaultTransfer CreateTransfer() => new ManagedTransfer();

    /// <summary>
    /// <c>vault_browser_proxy_create_with_host_rules</c>. Returns null where the C function returns NULL
    /// (bad endpoint, invalid rules, no free port).
    /// </summary>
    /// <param name="proxy">"" for a direct upstream, else an http://, https:// or socks5h:// endpoint.</param>
    /// <param name="username">Upstream proxy user name as UTF-8; empty for none. Copied.</param>
    /// <param name="password">Upstream proxy password as UTF-8; empty for none. Copied.</param>
    /// <param name="certificateAuthority">Path of a PEM file to trust for an https:// upstream (test fixtures only), or null.</param>
    /// <param name="allowedHosts">Newline-separated rules, exact host or *.domain. Null is unrestricted; "" denies all. Invalid rules fail creation.</param>
    /// <param name="blockedHosts">Same syntax; wins over <paramref name="allowedHosts"/>, also on an unrestricted relay. Null blocks nothing; "" fails creation.</param>
    public static IVaultBrowserProxy? CreateBrowserProxy(string proxy, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        string? certificateAuthority, string? allowedHosts, string? blockedHosts) =>
        ManagedBrowserProxy.Create(proxy, username, password, certificateAuthority, allowedHosts, blockedHosts);
}
