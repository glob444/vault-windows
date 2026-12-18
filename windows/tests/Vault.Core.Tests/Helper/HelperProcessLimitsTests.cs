using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Vault.Core.Tests;

/// <summary>Records what a helper delivers, for the tests in this folder.</summary>
internal sealed class HelperRecorder
{
    private readonly Channel<byte[]> lines = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock gate = new();
    private readonly List<byte[]> all = [];
    private int stoppedCount;

    /// <summary>Optional extra work in the callback, for example cancelling the helper from inside it.</summary>
    public Action<byte[]>? OnLine { get; set; }

    public void Receive(ReadOnlySpan<byte> line)
    {
        var copy = line.ToArray();
        lock (gate) all.Add(copy);
        _ = lines.Writer.TryWrite(copy);
        OnLine?.Invoke(copy);
    }

    public void Stopped()
    {
        _ = Interlocked.Increment(ref stoppedCount);
        _ = stopped.TrySetResult();
    }

    public int StoppedCount => Volatile.Read(ref stoppedCount);

    public Task StoppedTask => stopped.Task;

    public IReadOnlyList<byte[]> Lines
    {
        get { lock (gate) return [.. all]; }
    }

    public async Task<byte[]> NextLineAsync()
    {
        using var timeout = new CancellationTokenSource(HelperTestSupport.Limit);
        try { return await lines.Reader.ReadAsync(timeout.Token); }
        catch (OperationCanceledException) { Assert.Fail("The helper delivered no line in time."); throw; }
    }

    public Task WaitStoppedAsync() => HelperTestSupport.Within(stopped.Task, "stopped");
}

/// <summary>
/// The limits and failure paths of NodeHelperProcess, checked with small scripts run by the private node.exe under the
/// real confinement. The relay is a loopback listener (HelperFakeRelay), so these tests do not need the transport engine.
/// </summary>
[Collection(HelperCollection.Name)]
public sealed class HelperProcessLimitsTests : IAsyncLifetime
{
    private readonly TempDirectory folder = new();
    private readonly HelperRelays relays = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await HelperTestSupport.AssertNoHelperLeftAsync();
        folder.Dispose();
    }

    private NodeHelperProcess Start(string source, HelperRecorder recorder, double timeout = 100) =>
        new(HelperTestSupport.Runtime, HelperTestSupport.Script(folder, "helper-" + Guid.NewGuid().ToString("N") + ".cjs", source),
            recorder.Receive, recorder.Stopped, proxyEndpoint: null, timeout, auditDestinations: false, relays.Factory);

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary>Replies with the hexadecimal form of every byte it read up to and including the first line feed.</summary>
    private const string EchoRawInput = """
        let got = Buffer.alloc(0);
        process.stdin.on('data', chunk => {
          got = Buffer.concat([got, chunk]);
          const end = got.indexOf(10);
          if (end >= 0) process.stdout.write(got.subarray(0, end + 1).toString('hex') + '\n');
        });
        setInterval(() => {}, 1000);
        """;

    private static JsonObject Request(bool withCallerRelayPort)
    {
        var request = new JsonObject();
        if (withCallerRelayPort) request["relayPort"] = 1;
        request["password"] = "pä/ss\"\\\n\u0001\u007f😀\t";
        request["count"] = 5;
        request["ratio"] = 1.5;
        request["list"] = new JsonArray("a", 2, false);
        request["nested"] = new JsonObject { ["flag"] = true, ["none"] = null };
        return request;
    }

    [Fact]
    public Task HelperRequestIsOneUtf8LineWithoutByteOrderMarkInSwiftFormat() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start(EchoRawInput, recorder);
        var sent = Request(withCallerRelayPort: true);
        helper.Send(sent);
        var raw = Convert.FromHexString(Text(await recorder.NextLineAsync()));
        // JSONSerialization's bytes (VaultJson writes the same), with relayPort replaced by the relay's port, then "\n".
        var expected = Request(withCallerRelayPort: false);
        expected["relayPort"] = helper.RelayPort;
        byte[] want = [.. VaultJson.Serialize(expected), (byte)'\n'];
        Assert.Equal(want, raw);
        Assert.False(raw.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.DoesNotContain((byte)'\r', raw);
        Assert.Equal(relays.Last.Port, helper.RelayPort);
        // The caller's object is not changed (Swift's dictionary is a value).
        Assert.Equal(1, sent["relayPort"]!.GetValue<int>());
        helper.Cancel();
    });

    [Fact]
    public Task HelperRequestOfMaximumSizeIsSentAndOneByteMoreIsRefused() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        // The hexadecimal echo of a 32768-byte line would itself exceed the output limit, so this script replies with
        // the length of the first line it read and whether that line ended with exactly one line feed.
        using var helper = Start("""
            let got = Buffer.alloc(0);
            process.stdin.on('data', chunk => {
              got = Buffer.concat([got, chunk]);
              const end = got.indexOf(10);
              if (end >= 0) process.stdout.write(JSON.stringify({length: end + 1, lineFeeds: got.subarray(0, end + 1).filter(byte => byte === 10).length}) + '\n');
            });
            setInterval(() => {}, 1000);
            """, recorder);
        // {"v":"...","relayPort":NNNNN} must stay below 32768 bytes before the line feed.
        var overhead = Encoding.UTF8.GetByteCount("{\"v\":\"\",\"relayPort\":" + helper.RelayPort + "}");
        var largest = new JsonObject { ["v"] = new string('x', 32767 - overhead) };
        Assert.Equal(NodeHelperProcess.Failure.InvalidRequest,
            Assert.Throws<NodeHelperProcess.Failure>(() => helper.Send(new JsonObject { ["v"] = new string('x', 32768 - overhead) })));
        // A refused request does not stop the helper (Swift throws invalidRequest without cancelling).
        Assert.True(helper.IsRunning);
        helper.Send(largest);
        var reply = VaultJson.ParseObject(await recorder.NextLineAsync())!;
        Assert.Equal(32768, reply["length"]!.GetValue<int>());
        Assert.Equal(1, reply["lineFeeds"]!.GetValue<int>());
        helper.Cancel();
    });

    [Fact]
    public Task HelperOutputIsSplitOnLineFeedOnlyAndDeliveredAsRawBytes() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start("""
            process.stdout.write('one\r\ntwo\n\nthr');
            setTimeout(() => process.stdout.write(Buffer.concat([Buffer.from('ee\n'), Buffer.from([0xff, 0xfe, 0x00, 0x0a]), Buffer.from('{"not json\n')])), 100);
            setInterval(() => {}, 1000);
            """, recorder);
        Assert.Equal("one\r"u8.ToArray(), await recorder.NextLineAsync());
        Assert.Equal("two"u8.ToArray(), await recorder.NextLineAsync());
        Assert.Empty(await recorder.NextLineAsync());
        Assert.Equal("three"u8.ToArray(), await recorder.NextLineAsync());
        Assert.Equal(new byte[] { 0xff, 0xfe, 0x00 }, await recorder.NextLineAsync());
        Assert.Equal("{\"not json"u8.ToArray(), await recorder.NextLineAsync());
        Assert.Equal(0, recorder.StoppedCount);
        helper.Cancel();
    });

    [Fact]
    public Task HelperLineOf65535BytesIsDeliveredAndOneByteMoreStopsTheHelper() => HelperTestSupport.OnMainActor(async () =>
    {
        var delivered = new HelperRecorder();
        using (var helper = Start("process.stdout.write('y'.repeat(65535) + '\\n'); setInterval(() => {}, 1000);", delivered))
        {
            Assert.Equal(65535, (await delivered.NextLineAsync()).Length);
            Assert.True(helper.IsRunning);
            Assert.Equal(0, delivered.StoppedCount);
            helper.Cancel();
        }
        var refused = new HelperRecorder();
        using (var helper = Start("process.stdout.write('y'.repeat(65536) + '\\n'); setInterval(() => {}, 1000);", refused))
        {
            await refused.WaitStoppedAsync();
            Assert.Empty(refused.Lines);
            Assert.Equal(1, refused.StoppedCount);
            await HelperTestSupport.Within(helper.Exited, "exit");
        }
    });

    [Fact]
    public Task HelperStandardErrorIsDiscardedAndNeverBlocks() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start("process.stderr.write('e'.repeat(1 << 20)); process.stdout.write('after\\n'); setInterval(() => {}, 1000);", recorder);
        Assert.Equal("after"u8.ToArray(), await recorder.NextLineAsync());
        Assert.Single(recorder.Lines);
        helper.Cancel();
    });

    [Fact]
    public Task HelperNonZeroExitDeliversItsOutputThenReportsStoppedOnce() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start("process.stdout.write('bye\\n', () => process.exit(3));", recorder);
        await recorder.WaitStoppedAsync();
        Assert.Equal(new[] { "bye" }, recorder.Lines.Select(Text));
        Assert.Equal(3, await HelperTestSupport.Within(helper.Exited, "exit"));
        Assert.Equal(1, recorder.StoppedCount);
        Assert.Equal(NodeHelperProcess.Failure.Closed, Assert.Throws<NodeHelperProcess.Failure>(() => helper.Send(new JsonObject())));
        Assert.True(relays.Last.IsCancelled);
    });

    [Fact]
    public Task HelperEarlyExitOrBrokenScriptReportsStoppedOnceWithoutOutput() => HelperTestSupport.OnMainActor(async () =>
    {
        foreach (var source in new[] { "process.exit(0);", "this is not javascript", "" })
        {
            var recorder = new HelperRecorder();
            using var helper = Start(source, recorder);
            await recorder.WaitStoppedAsync();
            await HelperTestSupport.Within(helper.Exited, "exit");
            Assert.Empty(recorder.Lines);
            Assert.Equal(1, recorder.StoppedCount);
        }
    });

    [Fact]
    public Task HelperOutputAfterCancelIsNeverDelivered() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        NodeHelperProcess? helper = null;
        recorder.OnLine = _ => helper!.Cancel();
        helper = Start("process.stdout.write('first\\nsecond\\n'); setInterval(() => process.stdout.write('more\\n'), 5);", recorder);
        using (helper)
        {
            await HelperTestSupport.Within(helper.Exited, "exit");
            Assert.Equal(new[] { "first" }, recorder.Lines.Select(Text));
            Assert.Equal(0, recorder.StoppedCount);
        }
    });

    [Fact]
    public Task HelperCancelClosesInputAndTheRealWorkerEndsItselfWhileASilentScriptIsKilled() => HelperTestSupport.OnMainActor(async () =>
    {
        // The worker answers the end of its input by cancelling and exiting with 1 within about 150 ms: the Windows
        // counterpart of its SIGTERM handler. It is cancelled while it signs in (it has reached the relay, which never
        // answers), as when the user cancels a check.
        var worker = new HelperRecorder();
        using (var helper = new NodeHelperProcess(HelperTestSupport.Runtime, HelperTestSupport.UtilityScript("worker.cjs"), worker.Receive, worker.Stopped,
            proxyEndpoint: null, timeout: 100, auditDestinations: false, relays.Factory))
        {
            helper.Send(new JsonObject
            {
                ["operation"] = "inspect", ["login"] = "testaccount", ["password"] = "synthetic-password", ["steamID"] = "76561198000000000",
            });
            Assert.Equal("{\"event\":\"progress\",\"phase\":\"login\"}", Text(await worker.NextLineAsync()));
            await HelperTestSupport.Within(relays.Last.Connected, "the worker's connection to the relay");
            helper.Cancel();
            Assert.Equal(1, await HelperTestSupport.Within(helper.Exited, "worker exit"));
            // Its "CANCELLED" reply comes after Cancel and is not delivered.
            Assert.Single(worker.Lines);
            Assert.Equal(0, worker.StoppedCount);
        }
        // A script that ignores its input is ended a second later, like Swift's SIGKILL after SIGTERM.
        var silent = new HelperRecorder();
        using (var helper = Start("setInterval(() => {}, 1000);", silent))
        {
            var cancelledAt = Stopwatch.GetTimestamp();
            helper.Cancel();
            Assert.False(helper.Exited.IsCompleted);
            Assert.Equal(SandboxedProcess.KilledExitCode, await HelperTestSupport.Within(helper.Exited, "kill"));
            Assert.True(Stopwatch.GetElapsedTime(cancelledAt).TotalSeconds >= 0.9);
            Assert.False(helper.IsRunning);
        }
    });

    [Fact]
    public Task HelperTimeoutOutsideTheLimitsIsRefusedBeforeAnythingStarts() => HelperTestSupport.OnMainActor(async () =>
    {
        var script = HelperTestSupport.Script(folder, "idle.cjs", "setInterval(() => {}, 1000);");
        foreach (var timeout in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity, NodeHelperProcess.MaxTimeout + 0.001 })
        {
            Assert.Equal(NodeHelperProcess.Failure.Unavailable, Assert.Throws<NodeHelperProcess.Failure>(() =>
                new NodeHelperProcess(HelperTestSupport.Runtime, script, _ => { }, () => { }, null, timeout, false, relays.Factory)));
        }
        Assert.Empty(relays.Created);
        var recorder = new HelperRecorder();
        using var helper = new NodeHelperProcess(HelperTestSupport.Runtime, script, recorder.Receive, recorder.Stopped, null, NodeHelperProcess.MaxTimeout, false, relays.Factory);
        Assert.True(helper.IsRunning);
        helper.Cancel();
        await HelperTestSupport.Within(helper.Exited, "exit");
    });

    [Fact]
    public Task HelperMissingRuntimeOrScriptIsUnavailableAndStopsTheRelay() => HelperTestSupport.OnMainActor(() =>
    {
        var script = HelperTestSupport.Script(folder, "idle.cjs", "setInterval(() => {}, 1000);");
        Assert.Equal(NodeHelperProcess.Failure.Unavailable, Assert.Throws<NodeHelperProcess.Failure>(() =>
            new NodeHelperProcess(folder.File("missing-node.exe"), script, _ => { }, () => { }, null, 100, false, relays.Factory)));
        Assert.True(relays.Last.IsCancelled);
        Assert.Equal(NodeHelperProcess.Failure.Unavailable, Assert.Throws<NodeHelperProcess.Failure>(() =>
            new NodeHelperProcess(HelperTestSupport.Runtime, folder.File("missing.cjs"), _ => { }, () => { }, null, 100, false, relays.Factory)));
        Assert.True(relays.Last.IsCancelled);
        // Not a program: Windows refuses to start it.
        Assert.Equal(NodeHelperProcess.Failure.Unavailable, Assert.Throws<NodeHelperProcess.Failure>(() =>
            new NodeHelperProcess(script, script, _ => { }, () => { }, null, 100, false, relays.Factory)));
        Assert.Equal(3, relays.Created.Count);
        Assert.All(relays.Created, relay => Assert.True(relay.IsCancelled));
        return Task.CompletedTask;
    });

    [Fact]
    public Task HelperThatStopsReadingMakesSendFailWithoutBlocking() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        // Node never reads its input unless a script asks for it.
        using var helper = Start("setInterval(() => {}, 1000);", recorder);
        var request = new JsonObject { ["v"] = new string('x', 30000) };
        var started = Stopwatch.GetTimestamp();
        NodeHelperProcess.Failure? failure = null;
        for (var i = 0; i < 10 && failure is null; i++)
        {
            try { helper.Send(request); }
            catch (NodeHelperProcess.Failure error) { failure = error; }
        }
        Assert.Equal(NodeHelperProcess.Failure.Closed, failure);
        Assert.True(Stopwatch.GetElapsedTime(started).TotalSeconds < 5);
        // Swift: a failed write cancels the helper, without reporting it as stopped.
        Assert.Equal(SandboxedProcess.KilledExitCode, await HelperTestSupport.Within(helper.Exited, "exit"));
        Assert.Equal(0, recorder.StoppedCount);
        Assert.True(relays.Last.IsCancelled);
    });

    [Fact]
    public Task HelperCallbacksRunOnTheCallersContextAndTheRelayIsTheSteamRelay() => HelperTestSupport.OnMainActor(async () =>
    {
        var context = SynchronizationContext.Current;
        var failures = new HelperFailures();
        var received = new HelperExpectation("line");
        var stopped = new HelperExpectation("stopped");
        using var helper = new NodeHelperProcess(HelperTestSupport.Runtime,
            HelperTestSupport.Script(folder, "once.cjs", "process.stdout.write('x\\n', () => process.exit(0));"),
            _ => { failures.Run(() => Assert.Same(context, SynchronizationContext.Current)); received.Fulfill(); },
            () => { failures.Run(() => Assert.Same(context, SynchronizationContext.Current)); stopped.Fulfill(); },
            null, 100, false, relays.Factory);
        await HelperTestSupport.Fulfillment([received, stopped], 10);
        failures.ThrowIfAny();
        Assert.Equal(string.Join("\n", BrowserProxy.SteamAllowedHosts), relays.Last.AllowedHosts);
    });

    [Fact]
    public Task HelperDeadlineFiresOnceEvenWhenTheHelperAlsoExits() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start("setTimeout(() => process.exit(0), 300);", recorder, timeout: 0.3);
        await recorder.WaitStoppedAsync();
        await HelperTestSupport.Within(helper.Exited, "exit");
        // Whichever came first, `stopped` is reported exactly once.
        await Task.Delay(500);
        Assert.Equal(1, recorder.StoppedCount);
    });
}
