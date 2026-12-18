using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserHTTPServer.swift.
//
// What is different on Windows, and why:
// - Network.framework reports "ready" later, so Swift's start() waits for it and refuses a second start() in
//   between. A Windows socket is bound and listening when Start returns; StartAsync therefore never waits and
//   that in-between state does not exist.
// - The listening socket is opened for exclusive use. Without that, Windows lets another program bind the same
//   address and port and take the connections meant for Vault.
// - Sockets are read on the thread pool; everything Swift does on the main actor that touches the handler (the
//   Host check, the handler itself) runs on the context captured by the constructor.

/// <summary>
/// Binds only IPv4 loopback on an ephemeral port. The credential handler runs on the context that
/// created the server; locking Vault (<see cref="Stop"/>) closes every socket.
/// </summary>
public sealed class BrowserHTTPServer
{
    internal const int MaximumConnections = 32;
    internal const double ConnectionSeconds = 5;
    private const int ReadBytes = 8_192;

    private readonly ActorContext actor = ActorContext.Capture();
    private readonly Lock gate = new();
    private Session? session;
    private volatile Func<BrowserHTTPRequest, BrowserHTTPResponse>? handler;

    public ushort? Port
    {
        get { lock (gate) return session?.Port; }
    }

    public Func<BrowserHTTPRequest, BrowserHTTPResponse>? Handler
    {
        get => handler;
        set => handler = value;
    }

    /// <summary>How many connections are open right now.</summary>
    internal int ConnectionCount
    {
        get { lock (gate) return session?.Count ?? 0; }
    }

    public Task<ushort> StartAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<ushort>(cancellationToken);
        try { return Task.FromResult(Start()); }
        catch (SocketException error) { return Task.FromException<ushort>(error); }
    }

    private ushort Start()
    {
        Session started;
        lock (gate)
        {
            if (session is { } running) return running.Port;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start();
                started = new Session(listener, checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port));
            }
            catch
            {
                listener.Dispose();
                throw;
            }
            session = started;
        }
        _ = AcceptAsync(started);
        return started.Port;
    }

    public void Stop()
    {
        Session? stopped;
        lock (gate)
        {
            stopped = session;
            session = null;
        }
        stopped?.Close();
    }

    private async Task AcceptAsync(Session current)
    {
        while (!current.Stopping.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await current.Listener.AcceptSocketAsync(current.Stopping.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            // A client that gave up before it was accepted. The listener itself is fine.
            catch (SocketException) { continue; }
            if (current.Add(socket, MaximumConnections) is { } connection) _ = ServeAsync(current, connection);
            else socket.Dispose();
        }
    }

    private async Task ServeAsync(Session current, Connection connection)
    {
        try
        {
            var token = connection.Lifetime.Token;
            var buffer = new byte[ReadBytes];
            var accumulated = Array.Empty<byte>();
            while (true)
            {
                var count = await connection.Socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, token).ConfigureAwait(false);
                if (count > 0) accumulated = [.. accumulated, .. buffer.AsSpan(0, count)];
                BrowserHTTPResponse? response;
                try
                {
                    if (BrowserHTTPParser.Parse(accumulated) is { } request)
                    {
                        // The connection may have been dropped, or Vault locked, while this waited for its turn.
                        response = await actor.InvokeAsync(() => current.Holds(connection) ? Respond(current, request) : null).ConfigureAwait(false);
                    }
                    else if (count == 0) { return; }
                    else { continue; }
                }
                catch (BrowserHTTPError)
                {
                    response = BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Invalid request" }, 400);
                }
                if (response is null || !current.Holds(connection)) return;
                ReadOnlyMemory<byte> encoded = response.Encoded;
                while (encoded.Length > 0)
                {
                    encoded = encoded[await connection.Socket.SendAsync(encoded, SocketFlags.None, token).ConfigureAwait(false)..];
                }
                connection.Socket.Shutdown(SocketShutdown.Both);
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally { current.Remove(connection); }
    }

    private BrowserHTTPResponse Respond(Session current, BrowserHTTPRequest request)
    {
        if (request.Headers.GetValueOrDefault("host") != "127.0.0.1:" + current.Port.ToString(CultureInfo.InvariantCulture))
        {
            return BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Rejected" }, 403);
        }
        return handler?.Invoke(request) ?? BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Vault is locked" }, 403);
    }

    private sealed class Connection(Socket socket, CancellationTokenSource lifetime)
    {
        public Socket Socket { get; } = socket;
        public CancellationTokenSource Lifetime { get; } = lifetime;
    }

    /// <summary>One listening socket and its connections, from a start to the stop that ends it.</summary>
    private sealed class Session(TcpListener listener, ushort port)
    {
        private readonly Lock gate = new();
        private readonly HashSet<Connection> connections = [];
        private bool closed;

        public TcpListener Listener { get; } = listener;
        public ushort Port { get; } = port;
        public CancellationTokenSource Stopping { get; } = new();

        public int Count
        {
            get { lock (gate) return connections.Count; }
        }

        /// <summary>Registers the socket, or returns null when the server stopped or already serves <paramref name="limit"/> connections.</summary>
        public Connection? Add(Socket socket, int limit)
        {
            lock (gate)
            {
                if (closed || connections.Count >= limit) return null;
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Stopping.Token);
                var connection = new Connection(socket, lifetime);
                _ = connections.Add(connection);
                // Every connection is dropped after five seconds, answered or not.
                lifetime.CancelAfter(TimeSpan.FromSeconds(ConnectionSeconds));
                return connection;
            }
        }

        public bool Holds(Connection connection)
        {
            lock (gate) return !closed && connections.Contains(connection) && !connection.Lifetime.IsCancellationRequested;
        }

        public void Remove(Connection connection)
        {
            lock (gate) _ = connections.Remove(connection);
            connection.Socket.Dispose();
            connection.Lifetime.Dispose();
        }

        public void Close()
        {
            Connection[] open;
            lock (gate)
            {
                if (closed) return;
                closed = true;
                open = [.. connections];
            }
            Stopping.Cancel();
            Listener.Dispose();
            // The sockets are closed here, not when their readers notice the cancellation: nothing may be
            // answered once Vault is locked. Each reader then removes its own connection.
            foreach (var connection in open) connection.Socket.Dispose();
        }
    }
}
