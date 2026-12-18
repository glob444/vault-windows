using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// Several helpers at once, cancellation and disposal at each phase, and the guarantee that no node.exe outlives
/// its owner. The relay is a loopback listener, so these tests do not need the transport engine.
/// </summary>
[Collection(HelperCollection.Name)]
public sealed class HelperLifecycleTests : IAsyncLifetime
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

    private const string Echo = """
        require('node:readline').createInterface({input: process.stdin}).on('line', line => {
          const request = JSON.parse(line);
          process.stdout.write(JSON.stringify({id: request.id, relayPort: request.relayPort}) + '\n');
        });
        """;

    [Fact]
    public Task SeveralHelpersRunAtOnceEachWithItsOwnPipeAndRelay() => HelperTestSupport.OnMainActor(async () =>
    {
        const int count = 6;
        var recorders = Enumerable.Range(0, count).Select(_ => new HelperRecorder()).ToArray();
        var helpers = recorders.Select(recorder => Start(Echo, recorder)).ToArray();
        try
        {
            for (var i = 0; i < count; i++) helpers[i].Send(new JsonObject { ["id"] = i });
            for (var i = 0; i < count; i++)
            {
                var reply = VaultJson.ParseObject(await recorders[i].NextLineAsync())!;
                Assert.Equal(i, reply["id"]!.GetValue<int>());
                Assert.Equal(helpers[i].RelayPort, reply["relayPort"]!.GetValue<int>());
            }
            Assert.Equal(count, helpers.Select(helper => helper.RelayPort).Distinct().Count());
            Assert.Equal(count, helpers.Select(helper => helper.ProcessId).Distinct().Count());
        }
        finally
        {
            foreach (var helper in helpers) helper.Dispose();
        }
        foreach (var helper in helpers) await HelperTestSupport.Within(helper.Exited, "exit");
        Assert.All(recorders, recorder => Assert.Equal(0, recorder.StoppedCount));
        Assert.All(relays.Created, relay => Assert.True(relay.IsCancelled));
    });

    [Fact]
    public Task HelperCancelledBeforeAnyOutputEndsWithoutCallbacks() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start(Echo, recorder);
        helper.Cancel();
        helper.Cancel();
        await HelperTestSupport.Within(helper.Exited, "exit");
        Assert.False(helper.IsRunning);
        Assert.Empty(recorder.Lines);
        Assert.Equal(0, recorder.StoppedCount);
        Assert.Equal(NodeHelperProcess.Failure.Closed, Assert.Throws<NodeHelperProcess.Failure>(() => helper.Send(new JsonObject { ["id"] = 1 })));
    });

    [Fact]
    public Task HelperDisposedWhileOutputIsPendingDeliversNothingMore() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        var helper = Start("""
            const line = 'z'.repeat(1000) + '\n';
            const flood = () => { while (process.stdout.write(line)) {} process.stdout.once('drain', flood); };
            flood();
            """, recorder);
        _ = await recorder.NextLineAsync();
        helper.Dispose();
        var delivered = recorder.Lines.Count;
        await HelperTestSupport.Within(helper.Exited, "exit");
        // Give anything already queued for the context a chance to run: it must not reach `receive`.
        await Task.Yield();
        await HelperTestSupport.OnMainActor(() => Task.CompletedTask);
        Assert.Equal(delivered, recorder.Lines.Count);
        Assert.Equal(0, recorder.StoppedCount);
        Assert.True(relays.Last.IsCancelled);
        Assert.Equal(NodeHelperProcess.Failure.Closed, Assert.Throws<NodeHelperProcess.Failure>(() => helper.Send(new JsonObject())));
        helper.Dispose();
    });

    [Fact]
    public Task HelperDisposedInsideItsOwnCallbackStopsCleanly() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        NodeHelperProcess? helper = null;
        recorder.OnLine = _ => helper!.Dispose();
        helper = Start("setInterval(() => process.stdout.write('tick\\n'), 5);", recorder);
        await HelperTestSupport.Within(helper.Exited, "exit");
        Assert.Single(recorder.Lines);
        Assert.Equal(0, recorder.StoppedCount);
    });

    [Fact]
    public Task HelperStoppedByDeadlineWhileWaitingForInputLeavesNoProcess() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorders = Enumerable.Range(0, 4).Select(_ => new HelperRecorder()).ToArray();
        var helpers = recorders.Select(recorder => Start(Echo, recorder, timeout: 0.5)).ToArray();
        foreach (var recorder in recorders) await recorder.WaitStoppedAsync();
        foreach (var helper in helpers)
        {
            await HelperTestSupport.Within(helper.Exited, "exit");
            helper.Dispose();
        }
        Assert.All(recorders, recorder => Assert.Equal(1, recorder.StoppedCount));
    });

    [Fact]
    public Task BackpackWorkerWrapsTheHelper() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var worker = new BackpackWorker(HelperTestSupport.Runtime, HelperTestSupport.Script(folder, "worker.cjs", Echo),
            recorder.Receive, recorder.Stopped, null, BackpackWorker.Timeout(0), relays.Factory);
        Assert.True(worker.IsRunning);
        worker.Send(new JsonObject { ["id"] = 7 });
        Assert.Equal(7, VaultJson.ParseObject(await recorder.NextLineAsync())!["id"]!.GetValue<int>());
        worker.Cancel();
        await HelperTestSupport.Within(worker.Exited, "exit");
        Assert.False(worker.IsRunning);
        Assert.Equal(NodeHelperProcess.Failure.Closed, Assert.Throws<NodeHelperProcess.Failure>(() => worker.Send(new JsonObject())));
        Assert.Equal(0, recorder.StoppedCount);
        Assert.Equal(NodeHelperProcess.Failure.Unavailable, Assert.Throws<NodeHelperProcess.Failure>(() =>
            new BackpackWorker(HelperTestSupport.Runtime, folder.File("worker.cjs"), _ => { }, () => { }, null, BackpackWorker.Timeout(44), relays.Factory)));
    });

    [Fact]
    public Task HelperRequestBytesNeverAppearInItsCommandLineOrEnvironment() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        using var helper = Start(Echo, recorder);
        const string secret = "synthetic-pipe-secret-7f3a";
        helper.Send(new JsonObject { ["id"] = 1, ["password"] = secret });
        _ = await recorder.NextLineAsync();
        var commandLine = ProcessCatalog.CommandLine(helper.ProcessId);
        Assert.NotNull(commandLine);
        Assert.DoesNotContain(secret, commandLine, StringComparison.Ordinal);
        Assert.Contains("--permission", commandLine, StringComparison.Ordinal);
        helper.Cancel();
    });
}

/// <summary>
/// SteamClientLogin against small scripts: the same checks as SteamClientLoginTests where they need no real relay,
/// plus cancellation at each phase, concurrent sign-ins and replies that come after the first.
/// </summary>
[Collection(HelperCollection.Name)]
public sealed class HelperSteamClientLoginTests : IAsyncLifetime
{
    private const string SteamID = "76561198000000000";
    private readonly TempDirectory folder = new();
    private readonly HelperRelays relays = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await HelperTestSupport.AssertNoHelperLeftAsync();
        folder.Dispose();
    }

    private string Script(string source) => HelperTestSupport.Script(folder, "login-" + Guid.NewGuid().ToString("N") + ".cjs", source);

    private SteamClientLogin Login(string script, double timeout = 10, Action<IReadOnlyList<string>?>? audit = null) =>
        new(HelperTestSupport.Runtime, script, SteamID, proxyEndpoint: null, timeout, audit, relays.Factory);

    private static string Reply(string json) => $$"""process.stdin.once('data', () => process.stdout.write({{VaultJson.SerializeToString(new JsonArray(json))}}[0] + '\n'));""";

    /// <summary>Reads the request like login.cjs and connects to the relay, then waits.</summary>
    private const string ConnectsThenWaits = """
        require('node:readline').createInterface({input: process.stdin}).once('line', line => {
          require('node:net').connect(JSON.parse(line).relayPort, '127.0.0.1');
        });
        process.stdin.on('end', () => process.exit(1));
        """;

    [Fact]
    public Task HelperLoginSendsExactlyTheSwiftRequestAndAcceptsAToken() => HelperTestSupport.OnMainActor(async () =>
    {
        var canned = SteamClientLoginTests.Token();
        var script = Script($$"""
            let got = Buffer.alloc(0);
            process.stdin.on('data', chunk => {
              got = Buffer.concat([got, chunk]);
              if (got.indexOf(10) < 0) return;
              const r = JSON.parse(got.toString('utf8'));
              const keys = Object.keys(r).sort().join(',');
              const ok = keys === 'code,login,operation,password,relayPort,steamID' && r.operation === 'login' && r.login === 'testaccount'
                && r.password === 'pässword/"\\' && r.code === 'BCDFG' && r.steamID === '{{SteamID}}' && got[got.length - 1] === 10 && got.indexOf(13) < 0;
              process.stdout.write(JSON.stringify(ok ? {event: 'result', refreshToken: '{{canned}}'} : {event: 'error', code: 'INVALID_REQUEST'}) + '\n');
            });
            """);
        IReadOnlyList<string>? audit = ["unset"];
        using var token = await Login(script, audit: value => audit = value).SignInAsync("testaccount", "pässword/\"\\", "BCDFG");
        Assert.Equal(SteamID, token.SteamID);
        Assert.True(token.WithBytes(bytes => bytes.SequenceEqual(Encoding.UTF8.GetBytes(canned))));
        // The audit is read before the helper is stopped; the fake relay's audit is empty.
        Assert.NotNull(audit);
        Assert.Empty(audit);
        Assert.True(relays.Last.IsCancelled);
    });

    [Fact]
    public Task HelperLoginClaimsAndRepliesAreValidated() => HelperTestSupport.OnMainActor(async () =>
    {
        var valid = SteamClientLoginTests.Token();
        var cases = new (string Reply, SteamClientLogin.Failure Expected)[]
        {
            ($$"""{"event":"result","refreshToken":"{{SteamClientLoginTests.Token(subject: "76561198000000001")}}"}""", SteamClientLogin.Failure.AccountMismatch),
            ($$"""{"event":"result","refreshToken":"{{SteamClientLoginTests.Token(audience: ["web"])}}"}""", SteamClientLogin.Failure.InvalidToken),
            ("""{"event":"result","refreshToken":"malformed"}""", SteamClientLogin.Failure.InvalidToken),
            ("""{"event":"result","refreshToken":"synthetic-secret","refreshToken":"another"}""", SteamClientLogin.Failure.InvalidResponse),
            ("""{"event":"result","refreshToken":null}""", SteamClientLogin.Failure.InvalidResponse),
            ("synthetic-secret", SteamClientLogin.Failure.InvalidResponse),
            ($$"""{"event":"result","refreshToken":"{{valid}}","code":"X"}""", SteamClientLogin.Failure.InvalidResponse),
            ($$"""{"event":"result","refreshToken":"{{valid}}","other":"X"}""", SteamClientLogin.Failure.InvalidResponse),
            ("{\"event\":\"result\",\"refreshToken\":\"a\\u0062c\"}", SteamClientLogin.Failure.InvalidResponse),
            ("""{"event":"result","refreshToken":"tökén"}""", SteamClientLogin.Failure.InvalidResponse),
            ("""{"event":"result","refreshToken":"x"},""", SteamClientLogin.Failure.InvalidResponse),
            ("""{"event":"result",}""", SteamClientLogin.Failure.InvalidResponse),
            ("""{}""", SteamClientLogin.Failure.InvalidResponse),
            ("""{"event":"progress"}""", SteamClientLogin.Failure.InvalidResponse),
            ("""{"event":"error"}""", SteamClientLogin.Failure.InvalidResponse),
            ("""{"code":"TIMEOUT","event":"error"}""", SteamClientLogin.Failure.TimedOut),
            (" \t{ \"event\" : \"error\" , \"code\" : \"RATE_LIMITED\" } \r", SteamClientLogin.Failure.RateLimited),
            ("""{"event":"error","code":"BAD_PASSWORD"}""", SteamClientLogin.Failure.BadPassword),
            ("""{"event":"error","code":"SIGNED_IN_ELSEWHERE"}""", SteamClientLogin.Failure.SignedInElsewhere),
            ("""{"event":"error","code":"INVALID_REQUEST"}""", SteamClientLogin.Failure.InvalidRequest),
            ("""{"event":"error","code":"CANCELLED"}""", SteamClientLogin.Failure.Cancelled),
            ("""{"event":"error","code":"USE_UNCERTAIN"}""", SteamClientLogin.Failure.ConnectionFailed),
            ("{\"event\":\"error\",\"code\":\"" + new string('A', 40000) + "\"}", SteamClientLogin.Failure.InvalidResponse),
        };
        foreach (var (reply, expected) in cases)
        {
            var error = await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(Script(Reply(reply))).SignInAsync("testaccount", "synthetic-password", "BCDFG"));
            Assert.True(expected == error, $"{reply[..Math.Min(80, reply.Length)]}: expected {expected.Kind}, got {error.Kind}");
        }
    });

    [Fact]
    public Task HelperLoginIgnoresEverythingAfterTheFirstReply() => HelperTestSupport.OnMainActor(async () =>
    {
        var canned = SteamClientLoginTests.Token();
        var script = Script($$"""
            process.stdin.once('data', () => {
              process.stdout.write(JSON.stringify({event: 'result', refreshToken: '{{canned}}'}) + '\n');
              process.stdout.write('{"event":"error","code":"BAD_PASSWORD"}\ngarbage\n');
              setInterval(() => process.stdout.write('more\n'), 5);
            });
            """);
        using var token = await Login(script).SignInAsync("testaccount", "synthetic-password", "BCDFG");
        Assert.Equal(SteamID, token.SteamID);
    });

    [Fact]
    public Task HelperLoginExitWithoutReplyIsAConnectionFailure() => HelperTestSupport.OnMainActor(async () =>
    {
        foreach (var source in new[] { "process.exit(0);", "process.stdin.once('data', () => process.exit(4));", "syntax error here" })
        {
            Assert.Equal(SteamClientLogin.Failure.ConnectionFailed,
                await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(Script(source)).SignInAsync("testaccount", "synthetic-password", "BCDFG")));
        }
    });

    [Fact]
    public Task HelperLoginRefusesBadTimeoutsAndOversizedRequestsBeforeStarting() => HelperTestSupport.OnMainActor(async () =>
    {
        var script = Script(ConnectsThenWaits);
        foreach (var timeout in new[] { 0, -1, 100.001, double.NaN, double.PositiveInfinity })
        {
            Assert.Equal(SteamClientLogin.Failure.InvalidRequest,
                await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(script, timeout).SignInAsync("testaccount", "synthetic-password", "BCDFG")));
        }
        Assert.Empty(relays.Created);
        Assert.Equal(SteamClientLogin.Failure.InvalidRequest,
            await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(script).SignInAsync("testaccount", new string('p', 40000), "BCDFG")));
        Assert.Equal(SteamClientLogin.Failure.Unavailable,
            await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(folder.File("missing.cjs")).SignInAsync("testaccount", "synthetic-password", "BCDFG")));
    });

    [Fact]
    public Task HelperLoginCancelledAtEachPhaseReturnsCancelledAndLeavesNoProcess() => HelperTestSupport.OnMainActor(async () =>
    {
        var script = Script(ConnectsThenWaits);

        // Before the call: nothing starts.
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Assert.Equal(SteamClientLogin.Failure.Cancelled,
                await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(script).SignInAsync("testaccount", "synthetic-password", "BCDFG", cancelled.Token)));
            Assert.Empty(relays.Created);
        }

        // Right after the call, before the helper has started.
        using (var cancellation = new CancellationTokenSource())
        {
            var task = Login(script).SignInAsync("testaccount", "synthetic-password", "BCDFG", cancellation.Token);
            await cancellation.CancelAsync();
            Assert.Equal(SteamClientLogin.Failure.Cancelled, await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => task));
            await HelperTestSupport.AssertNoHelperLeftAsync();
        }

        // After the helper has read the request and is talking to the relay.
        using (var cancellation = new CancellationTokenSource())
        {
            var count = relays.Created.Count;
            var task = Login(script).SignInAsync("testaccount", "synthetic-password", "BCDFG", cancellation.Token);
            while (relays.Created.Count == count) await Task.Yield();
            await HelperTestSupport.Within(relays.Last.Connected, "the helper's connection to the relay");
            await cancellation.CancelAsync();
            Assert.Equal(SteamClientLogin.Failure.Cancelled, await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => task));
            Assert.True(relays.Last.IsCancelled);
            await HelperTestSupport.AssertNoHelperLeftAsync();
        }

        // After the result: cancelling changes nothing.
        using (var cancellation = new CancellationTokenSource())
        {
            var canned = SteamClientLoginTests.Token();
            var done = Script($$"""process.stdin.once('data', () => process.stdout.write(JSON.stringify({event: 'result', refreshToken: '{{canned}}'}) + '\n'));""");
            using var token = await Login(done).SignInAsync("testaccount", "synthetic-password", "BCDFG", cancellation.Token);
            await cancellation.CancelAsync();
            Assert.Equal(SteamID, token.SteamID);
        }
    });

    [Fact]
    public Task HelperLoginTimesOutAndStopsItsHelper() => HelperTestSupport.OnMainActor(async () =>
    {
        var script = Script(ConnectsThenWaits);
        Assert.Equal(SteamClientLogin.Failure.TimedOut,
            await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => Login(script, timeout: 0.5).SignInAsync("testaccount", "synthetic-password", "BCDFG")));
        Assert.True(relays.Last.IsCancelled);
    });

    [Fact]
    public Task HelperLoginsRunConcurrentlyAndEachGetsItsOwnToken() => HelperTestSupport.OnMainActor(async () =>
    {
        var ids = Enumerable.Range(1, 4).Select(index => "7656119800000000" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var tasks = ids.Select(id =>
        {
            var canned = SteamClientLoginTests.Token(subject: id);
            var script = Script($$"""process.stdin.once('data', () => setTimeout(() => process.stdout.write(JSON.stringify({event: 'result', refreshToken: '{{canned}}'}) + '\n'), 200));""");
            return new SteamClientLogin(HelperTestSupport.Runtime, script, id, null, 10, null, relays.Factory).SignInAsync("testaccount", "synthetic-password", "BCDFG");
        }).ToArray();
        var tokens = await Task.WhenAll(tasks);
        try
        {
            Assert.Equal(ids, tokens.Select(token => token.SteamID));
        }
        finally
        {
            foreach (var token in tokens) token.Dispose();
        }
    });

    [Fact]
    public void HelperRefreshTokenIsRedactedAndErasable()
    {
        var canned = SteamClientLoginTests.Token();
        var token = new RefreshToken(Encoding.UTF8.GetBytes(canned), SteamID);
        Assert.Equal("RefreshToken(redacted)", token.ToString());
        Assert.Equal(["client", "web"], token.Audiences);
        Assert.Equal(SwiftDate.FromUnixSeconds(2_000_000_000), token.ExpiresAt);
        token.Dispose();
        Assert.True(token.WithBytes(bytes => bytes.IsEmpty));
        Assert.Equal(SteamClientLogin.Failure.InvalidToken, Assert.Throws<SteamClientLogin.Failure>(() => new RefreshToken("a.b.c"u8, SteamID)));
        Assert.Equal("Steam returned an invalid client session.", SteamClientLogin.Failure.InvalidToken.Message);
        Assert.Equal("Steam sign-in was cancelled.", SteamClientLogin.Failure.Cancelled.Message);
    }
}
