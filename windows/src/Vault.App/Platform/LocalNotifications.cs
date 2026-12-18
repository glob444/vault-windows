using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Vault.App.Platform;

/// <summary>
/// Named notifications between programs of the same Windows user: the counterpart of
/// <c>DistributedNotificationCenter</c>, which the Swift app uses only for its scripted debug hooks
/// (<c>local.vault.debug.toggleDetails</c>, <c>.closeMain</c>, <c>.resize</c> with the object "WIDTHxHEIGHT",
/// enabled by the environment variable <c>VAULT_DEBUG_HOOKS=1</c>).
/// </summary>
/// <remarks>
/// One center listens per channel (use the bundle identifier, so Vault and Vault Test are separate).
/// Observers are called on the thread that created the center when it has a dispatcher (the user-interface
/// thread). Only programs running as the same Windows user can post; a notification carries a name and an
/// optional short text, nothing else, and is lost when nobody listens, as on the Mac.
/// </remarks>
public sealed class LocalNotificationCenter : IDisposable
{
    /// <summary>The longest notification accepted, name and object together, in UTF-8 bytes.</summary>
    public const int MaximumLength = 4096;

    private readonly string pipeName;
    private readonly SynchronizationContext? context;
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private readonly List<(string Name, Action<string?> Handler)> observers = [];
    private readonly Task loop;

    public LocalNotificationCenter(string channel)
    {
        pipeName = PipeName(channel);
        context = SynchronizationContext.Current;
        var token = stop.Token;
        NamedPipeServerStream? first = null;
        Task? waiting = null;
        try
        {
            // The first listener exists, and waits, before the constructor returns: a post right after it is not lost.
            first = CreateServer();
            waiting = first.WaitForConnectionAsync(token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The name is taken by a program this one may not share it with. Nothing can be received.
            first?.Dispose();
            first = null;
        }
        IsListening = first is not null && waiting is not null;
        loop = first is null || waiting is null ? Task.CompletedTask : Task.Run(() => ListenAsync(first, waiting, token));
    }

    /// <summary>False when the channel could not be opened (another program holds its name) or the center was disposed.</summary>
    public bool IsListening { get; private set; }

    /// <summary>Completes when the listener has closed its pipe after <see cref="Dispose"/>; for tests.</summary>
    internal Task Completion => loop;

    /// <summary><c>addObserver(forName:object:queue:using:)</c>. Dispose the result to remove the observer.</summary>
    public IDisposable AddObserver(string name, Action<string?> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(handler);
        var entry = (name, handler);
        lock (gate) observers.Add(entry);
        return new Removal(this, entry);
    }

    /// <summary>
    /// <c>postNotificationName(_:object:)</c> from another program (or a test): true when a center listening on
    /// <paramref name="channel"/> took the notification. Never throws for "nobody is listening".
    /// </summary>
    public static async Task<bool> PostAsync(string channel, string name, string? @object = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('\n', StringComparison.Ordinal)) throw new ArgumentException("A notification name cannot contain a line break.", nameof(name));
        var payload = Encoding.UTF8.GetBytes(@object is null ? name : name + "\n" + @object);
        if (payload.Length > MaximumLength) throw new ArgumentException("The notification is too long.", nameof(@object));
        try
        {
            await using var client = new NamedPipeClientStream(".", PipeName(channel), PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(2000, cancellationToken);
            await client.WriteAsync(payload, cancellationToken);
            await client.FlushAsync(cancellationToken);
            return true;
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The pipe a script writes to: <c>\\.\pipe\</c> followed by this name. The text written is the name, optionally a line feed and the object, in UTF-8.</summary>
    public static string PipeName(string channel)
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        var text = new StringBuilder("Vault.Notifications.");
        foreach (var character in channel)
        {
            _ = text.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' ? character : '_');
        }
        return text.ToString();
    }

    private NamedPipeServerStream CreateServer() =>
        new(pipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, MaximumLength, 0);

    /// <summary>
    /// One notification after the other, in the order the senders connected. A listener always waits for its
    /// sender from the moment its pipe exists: Windows drops what a sender wrote if the sender connects,
    /// writes and closes before the listener has started to wait.
    /// </summary>
    private async Task ListenAsync(NamedPipeServerStream first, Task firstWaiting, CancellationToken cancellationToken)
    {
        NamedPipeServerStream? server = first;
        var waiting = firstWaiting;
        try
        {
            while (true)
            {
                var current = server;
                bool arrived;
                try
                {
                    await waiting;
                    arrived = true;
                }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                    // This sender came and went before the wait began; only this notification is lost.
                    arrived = false;
                }
                server = null;
                await using (current)
                {
                    // The next listener waits before this message is read, so posts in quick succession all arrive.
                    server = CreateServer();
                    waiting = server.WaitForConnectionAsync(cancellationToken);
                    if (arrived && await ReadAsync(current, cancellationToken) is { } message) Dispatch(message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed: stop listening.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The pipe broke for good; notifications are a debugging aid and the app goes on without them.
            IsListening = false;
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
        }
    }

    /// <summary>One message is everything the sender wrote before closing; null when it is too long, empty or stalls.</summary>
    private static async Task<string?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        var buffer = new byte[MaximumLength + 1];
        var length = 0;
        try
        {
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token);
                if (read == 0) break;
                length += read;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // The sender did not finish in time.
        }
        catch (IOException)
        {
            return null; // The sender went away.
        }
        if (length == 0 || length > MaximumLength) return null;
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(buffer, 0, length);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private void Dispatch(string message)
    {
        var split = message.IndexOf('\n', StringComparison.Ordinal);
        var name = (split < 0 ? message : message[..split]).TrimEnd('\r');
        var @object = split < 0 ? null : message[(split + 1)..].TrimEnd('\r', '\n');
        if (name.Length == 0) return;
        if (context is null) Deliver(name, @object);
        else context.Post(_ => Deliver(name, @object), null);
    }

    private void Deliver(string name, string? @object)
    {
        Action<string?>[] targets;
        lock (gate)
        {
            if (stop.IsCancellationRequested) return;
            targets = [.. observers.Where(observer => string.Equals(observer.Name, name, StringComparison.Ordinal)).Select(observer => observer.Handler)];
        }
        foreach (var target in targets) target(@object);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (stop.IsCancellationRequested) return;
            stop.Cancel();
            observers.Clear();
            IsListening = false;
        }
        // The listener notices the cancellation at once and closes its pipe on its own thread.
        _ = loop.ContinueWith(_ => stop.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private sealed class Removal(LocalNotificationCenter center, (string Name, Action<string?> Handler) entry) : IDisposable
    {
        public void Dispose()
        {
            lock (center.gate) _ = center.observers.Remove(entry);
        }
    }
}
