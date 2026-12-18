using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace Vault.Core.Tests;

/// <summary>
/// Vault's private pipe (BrowserNativeServer) and the frames on it, against peers that are not the bridge:
/// broken frames, silence, floods, and a Vault that locks in the middle.
/// </summary>
public sealed partial class BrowsingPipeTests
{
    private static readonly byte[] NotOk = "{\"ok\":false}"u8.ToArray();

    /// <summary>A client that knows nothing of frames: whatever bytes a program of the same user may send.</summary>
    private static async Task<NamedPipeClientStream> RawAsync(string path)
    {
        var pipe = new NamedPipeClientStream(".", path[BrowserNativeFrame.PipePrefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync((int)BrowsingTestSupport.Limit.TotalMilliseconds).WaitAsync(BrowsingTestSupport.Limit);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    /// <summary>Everything the server sends until it closes its end. A broken pipe counts as closed.</summary>
    private static async Task<byte[]> ReadToEndAsync(Stream pipe)
    {
        var received = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var count = await pipe.ReadAsync(buffer).AsTask().WaitAsync(BrowsingTestSupport.Limit);
                if (count == 0) break;
                received.Write(buffer, 0, count);
            }
        }
        catch (IOException) { }
        return received.ToArray();
    }

    private static async Task<byte[]> ExchangeAsync(string path, byte[] message)
    {
        // Connect waits on a thread, as the bridge does; a test must not keep the test runner's thread for it.
        return await Task.Run(() =>
        {
            using var socket = BrowserNativeFrame.Connect(path);
            socket.Write(BrowserNativeFrame.Encode(message));
            return BrowserNativeFrame.Read(socket);
        }).WaitAsync(BrowsingTestSupport.Limit);
    }

    [Fact]
    public async Task TestOneRequestOneAnswerOverAPipeOnlyThisStartKnows()
    {
        var server = new BrowserNativeServer();
        Assert.Null(server.SocketPath);
        var path = await server.StartAsync();
        try
        {
            Assert.Matches(PipeName(), path);
            Assert.Equal(path, server.SocketPath);
            Assert.Equal(path, await server.StartAsync()); // a second start changes nothing

            // Locked: no handler.
            Assert.Equal(NotOk, await ExchangeAsync(path, "{\"action\":\"context\"}"u8.ToArray()));

            var seen = new List<string>();
            server.Handler = (request, _) =>
            {
                lock (seen) seen.Add(Encoding.UTF8.GetString(request));
                return Task.FromResult<byte[]>([.. "answer to "u8, .. request]);
            };
            Assert.Equal("answer to one", Encoding.UTF8.GetString(await ExchangeAsync(path, "one"u8.ToArray())));
            // The largest frame there is, in both directions.
            var largest = new byte[BrowserNativeFrame.MaximumBytes - 10];
            Random.Shared.NextBytes(largest);
            server.Handler = (request, _) => Task.FromResult<byte[]>([.. request, .. new byte[10]]);
            var answer = await ExchangeAsync(path, largest);
            Assert.Equal(BrowserNativeFrame.MaximumBytes, answer.Length);
            Assert.Equal(largest, answer[..^10]);
            // Several at once, each on its own connection.
            server.Handler = async (request, _) =>
            {
                await Task.Yield();
                return [.. request, .. request];
            };
            var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => ExchangeAsync(path, Encoding.UTF8.GetBytes("n" + index))));
            Assert.Equal(Enumerable.Range(0, 12).Select(index => "n" + index + "n" + index), answers.Select(Encoding.UTF8.GetString));
            lock (seen) Assert.Equal(["one"], seen);
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 0, BrowsingTestSupport.Limit));
        }
        finally { server.Stop(); }

        // Lock: the pipe is gone at once, and the next start has another name.
        Assert.Null(server.SocketPath);
        var asked = Stopwatch.StartNew();
        Assert.Equal(AssistError.Unavailable, await Assert.ThrowsAsync<AssistError>(() => ExchangeAsync(path, "x"u8.ToArray())));
        Assert.True(asked.Elapsed < TimeSpan.FromSeconds(BrowserNativeFrame.TransferTimeout - 1), "A locked Vault must be noticed at once, not after the timeout: " + asked.Elapsed);
        var again = await server.StartAsync();
        try
        {
            Assert.Matches(PipeName(), again);
            Assert.NotEqual(path, again);
            // The handler belongs to the server, not to one start of it.
            Assert.Equal("xx", Encoding.UTF8.GetString(await ExchangeAsync(again, "x"u8.ToArray())));
            server.Handler = null;
            Assert.Equal(NotOk, await ExchangeAsync(again, "x"u8.ToArray()));
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task TestBrokenFramesAndUnframeableAnswersCloseTheConnectionWithoutAWord()
    {
        var calls = 0;
        var server = new BrowserNativeServer
        {
            Handler = (request, cancellation) =>
            {
                _ = Interlocked.Increment(ref calls);
                // An empty answer and one that is too large cannot be framed.
                return Task.FromResult(request.Length == 1 ? [] : request.Length == 2 ? new byte[BrowserNativeFrame.MaximumBytes + 1] : request);
            },
        };
        var path = await server.StartAsync();
        try
        {
            byte[][] broken =
            [
                [0, 0, 0, 0], // no message
                [1, 0, 1, 0], // 65537 bytes announced
                [255, 255, 255, 255],
                [0, 0, 0, 128], // negative, read as a signed number
                [3, 0, 0, 0, (byte)'a', (byte)'b', (byte)'c', (byte)'d'], // one byte more than announced
            ];
            foreach (var bytes in broken)
            {
                await using var raw = await RawAsync(path);
                await raw.WriteAsync(bytes);
                Assert.Empty(await ReadToEndAsync(raw));
            }
            Assert.Equal(0, calls);
            // A peer that leaves in the middle of a frame.
            await using (var leaving = await RawAsync(path))
            {
                await leaving.WriteAsync(new byte[] { 9, 0, 0, 0, 1, 2 });
            }
            foreach (var length in new[] { 1, 2 })
            {
                await using var raw = await RawAsync(path);
                await raw.WriteAsync(BrowserNativeFrame.Encode(new byte[length]));
                Assert.Empty(await ReadToEndAsync(raw));
            }
            Assert.Equal(2, calls);
            // A frame that comes one byte at a time is one frame.
            await using (var slow = await RawAsync(path))
            {
                foreach (var one in BrowserNativeFrame.Encode("slow"u8))
                {
                    await slow.WriteAsync(new[] { one });
                    await slow.FlushAsync();
                }
                Assert.Equal(BrowserNativeFrame.Encode("slow"u8), await ReadToEndAsync(slow));
            }
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 0, BrowsingTestSupport.Limit));
            Assert.Equal("fine", Encoding.UTF8.GetString(await ExchangeAsync(path, "fine"u8.ToArray())));
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task TestAnswerIsNotLostWhenItsReaderComesAfterVaultAnswered()
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new BrowserNativeServer
        {
            Handler = (request, cancellation) =>
            {
                _ = answered.TrySetResult();
                return Task.FromResult(request);
            },
        };
        var path = await server.StartAsync();
        try
        {
            foreach (var size in new[] { 1, 2_000, 40_000 })
            {
                answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var message = new byte[size];
                Random.Shared.NextBytes(message);
                await using var raw = await RawAsync(path);
                await raw.WriteAsync(BrowserNativeFrame.Encode(message));
                // Vault has its answer and closes as soon as it is taken; the bridge starts to read only now.
                await answered.Task.WaitAsync(BrowsingTestSupport.Limit);
                Assert.Equal(BrowserNativeFrame.Encode(message), await ReadToEndAsync(raw));
                Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 0, BrowsingTestSupport.Limit));
            }
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task TestSilentPeersAreDroppedConnectionsAreLimitedAndLockClosesThemAll()
    {
        var server = new BrowserNativeServer { Handler = (request, _) => Task.FromResult(request) };
        var path = await server.StartAsync();
        List<NamedPipeClientStream> idle = [];
        try
        {
            var started = Stopwatch.StartNew();
            // One peer says nothing, one stops in the middle of a frame.
            await using var silent = await RawAsync(path);
            await using var half = await RawAsync(path);
            await half.WriteAsync(new byte[] { 200, 0, 0, 0, 1, 2, 3 });
            // And one asks properly but never takes its answer.
            await using var deaf = await RawAsync(path);
            await deaf.WriteAsync(BrowserNativeFrame.Encode("x"u8));
            for (var index = 3; index < BrowserNativeServer.MaximumConnections; index++) idle.Add(await RawAsync(path));
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == BrowserNativeServer.MaximumConnections, BrowsingTestSupport.Limit));
            // The seventeenth is closed at once, unanswered, even with a perfect frame.
            await using (var extra = await RawAsync(path))
            {
                try { await extra.WriteAsync(BrowserNativeFrame.Encode("x"u8)); }
                catch (IOException) { }
                Assert.Empty(await ReadToEndAsync(extra));
            }
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(BrowserNativeServer.ConnectionSeconds), "The test was too slow to tell a refusal from the five-second limit.");
            // Every connection is dropped five seconds after it was accepted, without an answer.
            Assert.Empty(await ReadToEndAsync(silent));
            Assert.Empty(await ReadToEndAsync(half));
            Assert.True(started.Elapsed >= TimeSpan.FromSeconds(BrowserNativeServer.ConnectionSeconds - 0.5), "Dropped after " + started.Elapsed);
            foreach (var client in idle) Assert.Empty(await ReadToEndAsync(client));
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 0, BrowsingTestSupport.Limit));
            // The answer nobody took went with its connection.
            Assert.Empty(await ReadToEndAsync(deaf));
            // And the pipe serves again.
            Assert.Equal("again", Encoding.UTF8.GetString(await ExchangeAsync(path, "again"u8.ToArray())));

            // Locking Vault closes what is open, at once.
            await using var open = await RawAsync(path);
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 1, BrowsingTestSupport.Limit));
            var locking = Stopwatch.StartNew();
            server.Stop();
            Assert.Empty(await ReadToEndAsync(open));
            Assert.True(locking.Elapsed < TimeSpan.FromSeconds(BrowserNativeServer.ConnectionSeconds - 1), "Closed only after " + locking.Elapsed);
            Assert.Equal(0, server.ConnectionCount);
        }
        finally
        {
            server.Stop();
            foreach (var client in idle) await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task TestAnswerOfAHandlerThatFinishesAfterLockIsNeverSent()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken given = default;
        var server = new BrowserNativeServer
        {
            Handler = async (_, cancellation) =>
            {
                given = cancellation;
                entered.SetResult();
                var answer = await release.Task;
                finished.SetResult();
                return answer;
            },
        };
        var path = await server.StartAsync();
        try
        {
            await using var raw = await RawAsync(path);
            await raw.WriteAsync(BrowserNativeFrame.Encode("x"u8));
            await entered.Task.WaitAsync(BrowsingTestSupport.Limit);
            server.Stop();
            // As in Swift, the request that is being answered runs to its end; only its answer is dropped.
            Assert.False(given.IsCancellationRequested);
            release.SetResult("secret"u8.ToArray());
            await finished.Task.WaitAsync(BrowsingTestSupport.Limit);
            Assert.Empty(await ReadToEndAsync(raw));
        }
        finally
        {
            _ = release.TrySetResult([]);
            server.Stop();
        }
    }

    [Fact]
    public async Task TestConnectRefusesWhatIsNotVaultsPipe()
    {
        foreach (var path in new[] { "", @"C:\Windows\win.ini", @"\\.\pipe\", @"\\.\pipe\a\b", @"\\.\pipe\a/b", @"\\server\pipe\vault-native-x", @"\\?\pipe\vault-native-x", "vault-native-x", @"\\.\PIPE\vault-native-x" })
        {
            Assert.True(AssistError.Denied == Assert.Throws<AssistError>(() => BrowserNativeFrame.Connect(path)), path);
        }
        // A well-formed name nobody listens on.
        Assert.Equal(AssistError.Unavailable, await Assert.ThrowsAsync<AssistError>(() => ExchangeAsync(@"\\.\pipe\vault-native-" + new string('0', 32), "x"u8.ToArray())));
    }

    [Fact]
    public async Task TestThePipeAdmitsItsOwnerAndNobodyWhoComesOverTheNetwork()
    {
        var server = new BrowserNativeServer { Handler = (request, _) => Task.FromResult(request) };
        var path = await server.StartAsync();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.Owner!;
            // A real client from another computer cannot be made on one machine (a \\127.0.0.1 path is opened
            // locally). What keeps it out is the access list, so that is what is read back: from the first
            // instance of the pipe and from the one that replaced it.
            for (var round = 0; round < 2; round++)
            {
                await using var raw = await RawAsync(path);
                var security = raw.GetAccessControl();
                Assert.Equal(owner, security.GetOwner(typeof(SecurityIdentifier)));
                var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>()
                    .Select(rule => (rule.IdentityReference.Value, rule.AccessControlType, rule.PipeAccessRights)).ToList();
                Assert.Equal([("S-1-5-2", AccessControlType.Deny, PipeAccessRights.FullControl), (owner.Value, AccessControlType.Allow, PipeAccessRights.FullControl)], rules);
            }
            Assert.Equal("local", Encoding.UTF8.GetString(await ExchangeAsync(path, "local"u8.ToArray())));
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task TestReadTakesExactlyOneFrameFromAStream()
    {
        var body = "{\"action\":\"context\"}"u8.ToArray();
        var frame = BrowserNativeFrame.Encode(body);
        Assert.Equal(body, BrowserNativeFrame.Read(new MemoryStream(frame)));
        Assert.Equal(body, await BrowserNativeFrame.ReadAsync(new MemoryStream(frame)));
        // What follows the frame is left in the stream.
        var two = new MemoryStream([.. frame, .. frame, 7]);
        Assert.Equal(body, BrowserNativeFrame.Read(two));
        Assert.Equal(body, await BrowserNativeFrame.ReadAsync(two));
        Assert.Equal(frame.Length * 2, two.Position);
        // A stream that gives one byte at a time.
        Assert.Equal(body, BrowserNativeFrame.Read(new Trickle(frame)));
        Assert.Equal(body, await BrowserNativeFrame.ReadAsync(new Trickle(frame)));
        var largest = new byte[BrowserNativeFrame.MaximumBytes];
        Random.Shared.NextBytes(largest);
        Assert.Equal(largest, BrowserNativeFrame.Read(new Trickle(BrowserNativeFrame.Encode(largest), 1000)));
        // The end before the frame is complete: nothing was sent, or the sender went away.
        for (var count = 0; count < frame.Length; count++)
        {
            var part = frame[..count];
            Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => BrowserNativeFrame.Read(new MemoryStream(part))));
            Assert.Equal(AssistError.Unavailable, await Assert.ThrowsAsync<AssistError>(() => BrowserNativeFrame.ReadAsync(new MemoryStream(part))));
        }
        // A length outside the limits is refused before a single byte of the message is read.
        foreach (var length in new byte[][] { [0, 0, 0, 0], [1, 0, 1, 0], [255, 255, 255, 255], [0, 0, 0, 128] })
        {
            var stream = new MemoryStream([.. length, .. new byte[100]]);
            Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Read(stream)));
            Assert.Equal(4, stream.Position);
            Assert.Equal(AssistError.Denied, await Assert.ThrowsAsync<AssistError>(() => BrowserNativeFrame.ReadAsync(new MemoryStream(length))));
        }
        Assert.Equal(BrowserNativeFrame.MaximumBytes, BrowserNativeFrame.Decode(BrowserNativeFrame.Encode(largest))!.Length);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Encode([])));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Decode(new byte[BrowserNativeFrame.MaximumBytes + 5])));
    }

    /// <summary>A stream that hands out at most <paramref name="step"/> bytes per read, as a pipe may.</summary>
    private sealed class Trickle(byte[] data, int step = 1) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, step));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, step)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, step)], cancellationToken);
    }

    [GeneratedRegex(@"^\\\\\.\\pipe\\vault-native-[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PipeName();
}
