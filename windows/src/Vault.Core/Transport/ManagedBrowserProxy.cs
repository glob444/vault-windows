using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vault.Core;

// Managed port of Sources/VaultTransport/BrowserProxy.c: a SOCKS5 relay on a loopback port that the account's
// browser uses as its only proxy. Every connection the browser asks for is checked against the host rules and
// then opened through the account's upstream proxy (libcurl with CURLOPT_CONNECT_ONLY in the C file). The relay
// never resolves a name the browser sends on a proxy route, and it never looks inside the relayed bytes.
internal sealed class ManagedBrowserProxy : IVaultBrowserProxy
{
    // The limits of the C file.
    private const int MaximumClients = 128;
    private const int Backlog = 64;
    private const int HandshakeTimeout = 10_000; // SO_RCVTIMEO and SO_SNDTIMEO on a client socket.
    private const int ConnectTimeout = 8000;     // CURLOPT_CONNECTTIMEOUT_MS
    private const int RelayBufferSize = 65536;
    private const int AuditCapacity = 16384;     // sizeof(audit_hosts)

    // After the upstream side has closed, how long the relay keeps reading (and dropping) what the browser still
    // sends before it closes the browser's socket. See RelayAsync.
    private const int LingerTimeout = 2000;

    private sealed class Client(Socket socket)
    {
        public Socket Socket { get; } = socket;
    }

    private sealed class RelayState
    {
        public volatile bool Discard;
    }

    private readonly Lock gate = new();
    // Never disposed: Cancel may be called at any time, also after Dispose. It holds no handle.
    private readonly CancellationTokenSource cancellation = new();
    private readonly Socket listener;
    private readonly TransportRoute? route;
    private readonly TransportCredentials credentials;
    private readonly string? certificateAuthority, allowedHosts, blockedHosts;
    private readonly Dictionary<long, Client> clients = [];
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder audit = new();
    private long nextClient;
    private bool cancelled, disposed, acceptEnded, erased, auditEnabled, auditOverflow;
    private Exception? fault;

    private ManagedBrowserProxy(Socket listener, ushort port, TransportRoute? route, TransportCredentials credentials,
        string? certificateAuthority, string? allowedHosts, string? blockedHosts)
    {
        this.listener = listener;
        Port = port;
        this.route = route;
        this.credentials = credentials;
        this.certificateAuthority = certificateAuthority;
        this.allowedHosts = allowedHosts;
        this.blockedHosts = blockedHosts;
    }

    /// <summary>Port of <c>vault_browser_proxy_create_with_host_rules</c>. Null where the C function returns NULL.</summary>
    public static ManagedBrowserProxy? Create(string proxy, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        string? certificateAuthority, string? allowedHosts, string? blockedHosts)
    {
        // An empty block list would read as "nothing blocked"; callers pass null for that.
        if (!TransportHostRules.ValidRules(allowedHosts) ||
            (blockedHosts is not null && (blockedHosts.Length == 0 || !TransportHostRules.ValidRules(blockedHosts)))) return null;
        // A direct upstream exists only together with an allow list.
        if (proxy is null || (proxy.Length == 0 && allowedHosts is null) ||
            (proxy.Length > 0 && !TransportRoute.HasAcceptedScheme(proxy))) return null;
        // A C string cannot hold a NUL; credentials that have one are refused instead of cut off there.
        if (username.Contains((byte)0) || password.Contains((byte)0)) return null;

        Socket? listener = null;
        TransportCredentials? credentials = null;
        try
        {
            listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(Backlog);
            var port = (ushort)((IPEndPoint)listener.LocalEndPoint!).Port;
            credentials = new TransportCredentials(username, password);
            // A proxy string libcurl could not use makes every connection fail, as in the C file, where libcurl
            // meets it only when a browser connects.
            var relay = new ManagedBrowserProxy(listener, port, TransportRoute.Parse(proxy), credentials, certificateAuthority, allowedHosts, blockedHosts);
            _ = Task.Run(relay.AcceptClientsAsync);
            return relay;
        }
        catch (SocketException)
        {
            listener?.Dispose();
            credentials?.Dispose();
            return null;
        }
    }

    public ushort Port { get; }

    /// <summary>Completes when the relay has been cancelled and the listener and every connection have ended.</summary>
    internal Task Drained => drained.Task;

    /// <summary>The number of browser connections the relay holds open.</summary>
    internal int ConnectionCount
    {
        get
        {
            lock (gate) return clients.Count;
        }
    }

    /// <summary>True once the upstream credentials have been erased (after <see cref="Dispose"/>, when everything has ended).</summary>
    internal bool Erased
    {
        get
        {
            lock (gate) return erased;
        }
    }

    /// <summary>An exception no connection is expected to end with, kept so that it does not vanish with its task.</summary>
    internal Exception? Fault
    {
        get
        {
            lock (gate) return fault;
        }
    }

    public void EnableDestinationAudit()
    {
        lock (gate) auditEnabled = true;
    }

    public string? CopyDestinations()
    {
        lock (gate) return auditEnabled && !auditOverflow ? audit.ToString() : null;
    }

    public void Cancel()
    {
        Client[] open;
        lock (gate)
        {
            if (cancelled) return;
            cancelled = true;
            open = [.. clients.Values];
        }
        // The C function shuts the listener and every client socket down at once; the upstream side of each
        // connection ends with the token.
        listener.Dispose();
        foreach (var client in open) client.Socket.Dispose();
        // On a pool thread, so that nothing that reacts to the cancellation runs on the caller's thread.
        _ = ThreadPool.QueueUserWorkItem(static source => source.Cancel(), cancellation, preferLocal: false);
        CheckDrained();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        // The C function waits here for every thread to end. Nothing is waited for on the caller's thread: the
        // credentials are erased by whichever connection ends last.
        Cancel();
        CheckDrained();
    }

    private void CheckDrained()
    {
        lock (gate)
        {
            if (!acceptEnded || clients.Count > 0) return;
            if (disposed && !erased)
            {
                credentials.Dispose();
                erased = true;
            }
            if (cancelled) _ = drained.TrySetResult();
        }
    }

    private bool IsCancelled
    {
        get
        {
            lock (gate) return cancelled;
        }
    }

    /// <summary>Port of <c>accept_clients</c>.</summary>
    private async Task AcceptClientsAsync()
    {
        try
        {
            while (!IsCancelled)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptAsync(cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // A connection that failed before it was accepted; the C loop polls again after 100 ms at most.
                    if (IsCancelled) break;
                    try
                    {
                        await Task.Delay(100, cancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
                Client? client = null;
                long id = 0;
                lock (gate)
                {
                    if (!cancelled && clients.Count < MaximumClients)
                    {
                        client = new Client(socket);
                        id = ++nextClient;
                        clients.Add(id, client);
                    }
                }
                if (client is null)
                {
                    socket.Dispose();
                    continue;
                }
                _ = Task.Run(() => ServeAsync(id, client));
            }
        }
        finally
        {
            listener.Dispose();
            lock (gate) acceptEnded = true;
            CheckDrained();
        }
    }

    /// <summary>Port of <c>handle_client</c>'s bookkeeping around one connection.</summary>
    private async Task ServeAsync(long id, Client client)
    {
        Exception? unexpected = null;
        try
        {
            await HandleClientAsync(client);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException or TransportException)
        {
            // The browser or the upstream side went away, or the relay was cancelled: the connection just ends.
        }
        catch (Exception error)
        {
            // Not expected from a connection. Nobody awaits this task, so the error is kept where it can be seen.
            unexpected = error;
        }
        client.Socket.Dispose();
        lock (gate)
        {
            _ = clients.Remove(id);
            if (unexpected is not null) fault ??= unexpected;
        }
        CheckDrained();
    }

    private async Task HandleClientAsync(Client client)
    {
        var token = cancellation.Token;
        client.Socket.NoDelay = true;
        await using var browser = new NetworkStream(client.Socket, ownsSocket: false);
        var destination = await ReadDestinationAsync(browser, token);
        if (destination is null) return;
        Stream? upstream = null;
        try
        {
            upstream = await ConnectUpstreamAsync(destination, token);
        }
        catch (TransportException)
        {
            // libcurl failed: the browser is told so below.
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The upstream connection took longer than libcurl's connect timeout.
        }
        if (upstream is null || IsCancelled)
        {
            if (upstream is not null) await upstream.DisposeAsync();
            _ = await ReplyAsync(browser, 1, token);
            return;
        }
        await using (upstream)
        {
            if (!await ReplyAsync(browser, 0, token)) return;
            await RelayAsync(client.Socket, browser, upstream, token);
        }
    }

    /// <summary>
    /// One <c>recv</c> or <c>send</c> on the browser's socket under the C file's 10 second socket timeout.
    /// False where the C call fails or the relay is cancelled.
    /// </summary>
    private static async Task<bool> ReadExactAsync(Stream browser, Memory<byte> target, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            while (!target.IsEmpty)
            {
                limit.CancelAfter(HandshakeTimeout);
                var count = await browser.ReadAsync(target, limit.Token);
                if (count == 0) return false;
                target = target[count..];
            }
            return true;
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> WriteExactAsync(Stream browser, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            limit.CancelAfter(HandshakeTimeout);
            await browser.WriteAsync(data, limit.Token);
            return true;
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Port of <c>reply</c>: a SOCKS5 reply with the bound address 127.0.0.1:0.</summary>
    private static Task<bool> ReplyAsync(Stream browser, byte status, CancellationToken token) =>
        WriteExactAsync(browser, new byte[] { 5, status, 0, 1, 127, 0, 0, 1, 0, 0 }, token);

    /// <summary>
    /// Port of <c>destination</c>: the SOCKS5 greeting and request of the browser, the host policy and the audit.
    /// Null when the connection is to be closed (after the reply the C function sends, if it sends one).
    /// </summary>
    private async Task<TransportEndpoint?> ReadDestinationAsync(Stream browser, CancellationToken token)
    {
        var head = new byte[4];
        var bytes = new byte[256];
        if (!await ReadExactAsync(browser, head.AsMemory(0, 2), token) || head[0] != 5 || head[1] == 0) return null;
        int count = head[1];
        if (!await ReadExactAsync(browser, bytes.AsMemory(0, count), token)) return null;
        var anonymous = bytes.AsSpan(0, count).Contains((byte)0);
        if (!await WriteExactAsync(browser, new byte[] { 5, anonymous ? (byte)0 : (byte)255 }, token) || !anonymous) return null;
        if (!await ReadExactAsync(browser, head, token) || head[0] != 5 || head[2] != 0) return null;
        if (head[1] != 1)
        {
            // CONNECT only; never UDP.
            _ = await ReplyAsync(browser, 7, token);
            return null;
        }
        var addressType = head[3];
        string host;
        TransportEndpoint? address = null;
        if (addressType == 3)
        {
            if (!await ReadExactAsync(browser, bytes.AsMemory(0, 1), token) || bytes[0] == 0) return null;
            count = bytes[0];
            if (!await ReadExactAsync(browser, bytes.AsMemory(0, count), token)) return null;
            // Reject URL syntax, control bytes and embedded NULs. The upstream proxy, never local DNS, resolves this.
            foreach (var c in bytes.AsSpan(0, count))
            {
                if (!(c is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)'-'))
                    return null;
            }
            host = Encoding.ASCII.GetString(bytes, 0, count);
        }
        else if (addressType is 1 or 4)
        {
            count = addressType == 4 ? 16 : 4;
            if (!await ReadExactAsync(browser, bytes.AsMemory(0, count), token)) return null;
            address = TransportEndpoint.FromAddress(bytes.AsSpan(0, count), 0);
            host = address.Host;
        }
        else
        {
            _ = await ReplyAsync(browser, 8, token);
            return null;
        }
        var portBytes = new byte[2];
        if (!await ReadExactAsync(browser, portBytes, token)) return null;
        var port = (portBytes[0] << 8) | portBytes[1];
        if (port == 0) return null;
        // Enforce policy before opening an upstream connection or performing DNS.
        if (!TransportHostRules.HostAllowed(allowedHosts, blockedHosts, addressType, host))
        {
            _ = await ReplyAsync(browser, 2, token);
            return null;
        }
        // Opt-in evidence stays in memory and contains only authorized host names.
        lock (gate)
        {
            if (auditEnabled)
            {
                if (audit.Length + host.Length + 2 <= AuditCapacity) _ = audit.Append(host).Append('\n');
                else auditOverflow = true;
            }
        }
        // The C function now writes "http://host:port/" for libcurl, whose URL parser rewrites a numeric IPv4
        // form of a name (such as "2130706433") to dotted decimal. The endpoint is what libcurl ends up with.
        return address is null
            ? TransportEndpoint.Create(host, port)
            : TransportEndpoint.FromAddress(bytes.AsSpan(0, count), port);
    }

    /// <summary>Port of <c>connect_upstream</c>: the connection libcurl opens with CURLOPT_CONNECT_ONLY.</summary>
    private async Task<Stream> ConnectUpstreamAsync(TransportEndpoint destination, CancellationToken token)
    {
        // What libcurl refuses before it connects anywhere: a proxy string it cannot parse, a "%00" in a credential.
        if (route is null) throw new TransportException(TransportCode.CouldntResolveProxy);
        if (!credentials.Valid) throw new TransportException(TransportCode.UrlMalformat);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(ConnectTimeout);
        return await TransportConnector.OpenAsync(route, destination, credentials, certificateAuthority, null,
            Environment.TickCount64 + ConnectTimeout, limit.Token);
    }

    /// <summary>
    /// Port of <c>relay</c>: bytes in both directions until one side ends. As in the C loop, the browser closing
    /// its side ends the connection at once, and the upstream side closing ends it once everything it sent has
    /// been written to the browser.
    /// </summary>
    private static async Task RelayAsync(Socket socket, Stream browser, Stream upstream, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new RelayState();
        var up = PumpUpAsync(browser, upstream, state, stop.Token);
        var down = PumpDownAsync(upstream, browser, stop.Token);
        try
        {
            var first = await Task.WhenAny(up, down);
            if (first == down && down.IsCompletedSuccessfully)
            {
                // The upstream side closed and the browser has been sent everything. The C file closes the
                // browser's socket now. On Windows, closing a socket that still holds unread bytes resets the
                // connection, which can cost the browser the end of what was just sent. So: end the sending
                // direction (the browser sees the close), drop what the browser still sends, and close when the
                // browser has closed its side or after a short time.
                state.Discard = true;
                try
                {
                    socket.Shutdown(SocketShutdown.Send);
                    using var linger = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    _ = await Task.WhenAny(up, Task.Delay(LingerTimeout, linger.Token));
                    linger.Cancel();
                }
                catch (SocketException)
                {
                    // The browser is already gone.
                }
                catch (ObjectDisposedException)
                {
                    // The relay was cancelled.
                }
            }
        }
        finally
        {
            stop.Cancel();
            await ObserveAsync(up);
            await ObserveAsync(down);
        }
    }

    private static async Task ObserveAsync(Task pump)
    {
        try
        {
            await pump;
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // One side went away or the relay stopped: that is how a relayed connection ends.
        }
    }

    /// <summary>Browser to upstream. Ends when the browser closes its side.</summary>
    private static async Task PumpUpAsync(Stream browser, Stream upstream, RelayState state, CancellationToken token)
    {
        var buffer = TransportSecret.Allocate(RelayBufferSize);
        try
        {
            while (true)
            {
                var count = await browser.ReadAsync(buffer, token);
                if (count == 0) return;
                if (state.Discard) continue;
                try
                {
                    await upstream.WriteAsync(buffer.AsMemory(0, count), token);
                }
                catch (IOException) when (state.Discard)
                {
                    // The upstream side has closed in the meantime; what the browser still sends is dropped.
                }
            }
        }
        finally
        {
            TransportSecret.Erase(buffer);
        }
    }

    /// <summary>Upstream to browser. Ends normally when the upstream side closes after all its bytes were passed on.</summary>
    private static async Task PumpDownAsync(Stream upstream, Stream browser, CancellationToken token)
    {
        var buffer = TransportSecret.Allocate(RelayBufferSize);
        try
        {
            while (true)
            {
                var count = await upstream.ReadAsync(buffer, token);
                if (count == 0) return;
                await browser.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        finally
        {
            TransportSecret.Erase(buffer);
        }
    }
}
