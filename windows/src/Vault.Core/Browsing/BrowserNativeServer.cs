using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserNativeServer.swift.
//
// What is different on Windows, and why:
// - The private channel is a named pipe, \\.\pipe\vault-native-<32 random hex digits>, not a Unix socket in a
//   private folder. What the folder's mode does on the Mac, the pipe's access list does here: only the current
//   user may open it. That list is the one PipeOptions.CurrentUserOnly would write, with one entry more: a
//   named pipe, unlike a Unix socket, can also be opened from another computer (\\machine\pipe\name), and
//   CurrentUserOnly alone does nothing against the same account signing in from there. So everybody who comes
//   over the network is denied as well. The bridge still connects with PipeOptions.CurrentUserOnly, which
//   checks that the pipe belongs to the current user. The first instance is created with "first instance
//   only", so a pipe somebody else already opened under that name is never joined; the name is new and
//   unpredictable at every start.
// - The pipe is created without a buffer of its own, so a write ends when the other side has taken the bytes.
//   An answer is therefore never lost because Vault closes right after it, and an answer nobody reads within
//   the connection's five seconds is withdrawn with the connection.
// - A pipe is ready when it is created, so StartAsync never waits, and Swift's refusal of a second start()
//   while the first is still pending has nothing to refuse.
// - Pipes are read on the thread pool; the handler runs on the context captured by the constructor, where
//   Swift runs it on the main actor.
// - A Unix socket queues clients in its listen backlog until the server accepts them. A named pipe takes a
//   client only on an instance that is waiting, so several instances wait at once (Backlog): a burst of
//   clients does not depend on one accept loop opening instance after instance within the bridge's timeout.

/// <summary>
/// Private per-launch local pipe. Lock (<see cref="Stop"/>) closes every connection and the pipe itself,
/// so stale browser profiles cannot reconnect.
/// </summary>
public sealed class BrowserNativeServer
{
    internal const int MaximumConnections = 16;
    /// <summary>How many instances of the pipe wait for clients at the same time.</summary>
    internal const int Backlog = 4;
    internal const double ConnectionSeconds = 5;
    private const int ReadBytes = 8_192;

    private readonly ActorContext actor = ActorContext.Capture();
    private readonly Lock gate = new();
    private Session? session;
    private volatile Func<byte[], CancellationToken, Task<byte[]>>? handler;

    /// <summary>The pipe's full name while the server runs. Swift's name is kept; it is what goes into <see cref="BrowserNativeConfiguration.SocketPath"/>.</summary>
    public string? SocketPath
    {
        get { lock (gate) return session?.Path; }
    }

    /// <summary>
    /// Answers one request. The token it is given is never cancelled: as in Swift, a request that is being
    /// answered when Vault locks runs to its end and only its answer is dropped.
    /// </summary>
    public Func<byte[], CancellationToken, Task<byte[]>>? Handler
    {
        get => handler;
        set => handler = value;
    }

    /// <summary>How many connections are open right now.</summary>
    internal int ConnectionCount
    {
        get { lock (gate) return session?.Count ?? 0; }
    }

    public Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<string>(cancellationToken);
        try { return Task.FromResult(Start()); }
        catch (AssistError error) { return Task.FromException<string>(error); }
    }

    private string Start()
    {
        Session started;
        lock (gate)
        {
            if (session is { } running) return running.Path;
            var name = "vault-native-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var waiting = new List<NamedPipeServerStream>(Backlog);
            try
            {
                for (var index = 0; index < Backlog; index++) waiting.Add(Create(name, first: index == 0));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                foreach (var pipe in waiting) pipe.Dispose();
                throw AssistError.Unavailable;
            }
            started = new Session(name);
            session = started;
            foreach (var pipe in waiting) _ = AcceptAsync(started, pipe);
        }
        return started.Path;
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

    private static NamedPipeServerStream Create(string name, bool first)
    {
        var security = new PipeSecurity();
        using (var identity = WindowsIdentity.GetCurrent())
        {
            // What PipeOptions.CurrentUserOnly sets (owner and full control for the identity a new object of this
            // process belongs to), which is also what the client's CurrentUserOnly looks for.
            var owner = identity.Owner ?? throw new UnauthorizedAccessException();
            security.SetOwner(owner);
            security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        // And nobody who arrives over the network, whoever they are.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 0, 0, security);
    }

    /// <summary>
    /// One of the <see cref="Backlog"/> loops, each keeping one instance of the pipe waiting for the next client.
    /// When a client arrives, the instance that follows is opened before the client is served, so the pipe's name
    /// never disappears while Vault is unlocked.
    /// </summary>
    private async Task AcceptAsync(Session current, NamedPipeServerStream listening)
    {
        while (true)
        {
            if (!current.Listen(listening))
            {
                listening.Dispose();
                return;
            }
            var connected = false;
            try
            {
                await listening.WaitForConnectionAsync(current.Stopping.Token).ConfigureAwait(false);
                connected = true;
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            // A client that connected and left before Vault looked. The instance is spent; the pipe is fine.
            catch (IOException) { }
            current.Unlisten(listening);
            if (current.Stopping.IsCancellationRequested)
            {
                listening.Dispose();
                return;
            }
            NamedPipeServerStream next;
            try { next = Create(current.Name, first: false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Swift's listener "failed": the server stops, and the app starts a new one when it next needs it.
                listening.Dispose();
                Abandon(current);
                return;
            }
            if (connected && current.Add(listening, MaximumConnections) is { } connection) _ = ServeAsync(current, connection);
            else listening.Dispose();
            listening = next;
        }
    }

    private void Abandon(Session failed)
    {
        lock (gate)
        {
            if (ReferenceEquals(session, failed)) session = null;
        }
        failed.Close();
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
                var count = await connection.Pipe.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count > 0) accumulated = [.. accumulated, .. buffer.AsSpan(0, count)];
                if (BrowserNativeFrame.Decode(accumulated) is not { } request)
                {
                    if (count == 0) return;
                    continue;
                }
                // The connection may have been dropped, or Vault locked, while this waited for its turn.
                var response = await actor.InvokeAsync(async () =>
                {
                    if (!current.Holds(connection)) return null;
                    return handler is { } answer ? await answer(request, CancellationToken.None).ConfigureAwait(true) : "{\"ok\":false}"u8.ToArray();
                }).ConfigureAwait(false);
                if (response is null || !current.Holds(connection)) return;
                await connection.Pipe.WriteAsync(BrowserNativeFrame.Encode(response), token).ConfigureAwait(false);
                return;
            }
        }
        // A frame that breaks the limits, or an answer that cannot be framed: the connection is closed without a word.
        catch (AssistError) { }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally { current.Remove(connection); }
    }

    private sealed class Connection(NamedPipeServerStream pipe, CancellationTokenSource lifetime)
    {
        public NamedPipeServerStream Pipe { get; } = pipe;
        public CancellationTokenSource Lifetime { get; } = lifetime;
    }

    /// <summary>One pipe name and its connections, from a start to the stop that ends it.</summary>
    private sealed class Session(string name)
    {
        private readonly Lock gate = new();
        private readonly HashSet<Connection> connections = [];
        private readonly HashSet<NamedPipeServerStream> listening = [];
        private bool closed;

        public string Name { get; } = name;
        public string Path { get; } = BrowserNativeFrame.PipePrefix + name;
        public CancellationTokenSource Stopping { get; } = new();

        public int Count
        {
            get { lock (gate) return connections.Count; }
        }

        /// <summary>Notes an instance that waits for the next client, so <see cref="Close"/> can close it. False when the server has stopped.</summary>
        public bool Listen(NamedPipeServerStream pipe)
        {
            lock (gate)
            {
                if (closed) return false;
                _ = listening.Add(pipe);
                return true;
            }
        }

        /// <summary>The instance stopped waiting: a client arrived, or it failed.</summary>
        public void Unlisten(NamedPipeServerStream pipe)
        {
            lock (gate) _ = listening.Remove(pipe);
        }

        /// <summary>Registers the connection, or returns null when the server stopped or already serves <paramref name="limit"/> connections.</summary>
        public Connection? Add(NamedPipeServerStream pipe, int limit)
        {
            lock (gate)
            {
                if (closed || connections.Count >= limit) return null;
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Stopping.Token);
                var connection = new Connection(pipe, lifetime);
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
            connection.Pipe.Dispose();
            connection.Lifetime.Dispose();
        }

        public void Close()
        {
            Connection[] open;
            NamedPipeServerStream[] waiting;
            lock (gate)
            {
                if (closed) return;
                closed = true;
                open = [.. connections];
                waiting = [.. listening];
                listening.Clear();
            }
            Stopping.Cancel();
            // Closed here, not when their readers notice the cancellation: once Vault is locked the pipe's name
            // is gone and nothing more is answered. Each reader then removes its own connection.
            foreach (var pipe in waiting) pipe.Dispose();
            foreach (var connection in open) connection.Pipe.Dispose();
        }
    }
}
