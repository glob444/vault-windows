using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/NodeHelperProcessTests.swift.
// - These tests use the real relay (BrowserProxy over the managed transport engine), as the Swift tests do.
// - Swift skips them without the bundled Node; here a missing runtime fails them (HelperTestSupport.Runtime).
// - testSandboxDeniesWritesReadsAndOutsideNetworkButAllowsRelay becomes TestSandboxDeniesWritesAndReadsButAllowsRelay:
//   Windows cannot confine outbound network access without administrator rights (NodeHelperProcess.SandboxArguments),
//   so the probe of 1.1.1.1 and its assertion are gone; HelperConfinementTests shows the limitation explicitly. The
//   environment holds the Windows system variables instead of nothing (Swift ignored __CF_USER_TEXT_ENCODING), and
//   the unreadable file sits in a second private temporary folder instead of next to the first.
// - Assertions inside callbacks are collected (HelperFailures) and rethrown in the test; expectations are fulfilled
//   even when an assertion fails, as XCTest's non-throwing XCTAssert lets the closure go on.
[Collection(HelperCollection.Name)]
public sealed class NodeHelperProcessTests : IAsyncLifetime
{
    private static string Runtime => HelperTestSupport.Runtime;

    private static TempDirectory Fixture(string source)
    {
        _ = Runtime;
        var root = new TempDirectory();
        _ = HelperTestSupport.Script(root, "test.cjs", source);
        return root;
    }

    private static bool? Bool(JsonObject? value, string name) =>
        value?[name] is JsonValue item && item.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? item.GetValue<bool>() : null;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => HelperTestSupport.AssertNoHelperLeftAsync();

    [Fact]
    public Task TestSandboxDeniesWritesAndReadsButAllowsRelay() => HelperTestSupport.OnMainActor(async () =>
    {
        const string source = """
            const fs = require('node:fs'), net = require('node:net');
            const rl = require('node:readline').createInterface({input:process.stdin});
            const connect = (host,port) => new Promise(resolve => {
              const socket = net.connect({host,port});
              let done = false;
              const finish = ok => {if(done)return;done=true;socket.destroy();resolve(ok);};
              socket.once('connect',()=>finish(true)); socket.once('error',()=>finish(false));
              socket.setTimeout(500,()=>finish(false));
            });
            rl.once('line',async line=>{
              const value=JSON.parse(line);
              let wrote=false,read=false;
              try {fs.writeFileSync(value.writePath,'probe');wrote=true;} catch {}
              try {fs.readFileSync(value.readPath);read=true;} catch {}
              const relay=await connect('127.0.0.1',value.relayPort);
              process.stdout.write(JSON.stringify({wrote,read,relay,environment:Object.keys(process.env),
                argv:process.argv.slice(2), matches:value.password==='test-pipe-secret'})+'\n',()=>process.exit(0));
            });
            """;
        using var root = Fixture(source);
        using var elsewhere = new TempDirectory();
        var outside = elsewhere.File("helper-unreadable-" + Guid.NewGuid().ToString("N"));
        var writePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".vault-helper-probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(outside, "nonsecret read probe"u8.ToArray());
        try
        {
            var failures = new HelperFailures();
            var received = new HelperExpectation("Sandbox result");
            var stopped = new HelperExpectation("Helper stopped");
            using var helper = new NodeHelperProcess(Runtime, root.File("test.cjs"), receive: data =>
            {
                var bytes = data.ToArray();
                failures.Run(() =>
                {
                    var value = VaultJson.ParseObject(bytes);
                    foreach (var name in new[] { "wrote", "read" }) Assert.True(Bool(value, name) == false, name);
                    foreach (var name in new[] { "relay", "matches" }) Assert.True(Bool(value, name) == true, name);
                    // Nothing of the caller's environment is inherited: only what a Windows program needs.
                    var environment = (value?["environment"] as JsonArray)?.Select(item => item!.GetValue<string>()).ToList();
                    Assert.NotNull(environment);
                    Assert.Contains("SystemRoot", environment, StringComparer.OrdinalIgnoreCase);
                    Assert.All(environment, name => Assert.Contains(name, ChildEnvironment.SystemNames, StringComparer.OrdinalIgnoreCase));
                    var argv = (value?["argv"] as JsonArray)?.Select(item => item!.GetValue<string>()).ToList();
                    Assert.NotNull(argv);
                    Assert.Empty(argv);
                });
                received.Fulfill();
            }, stopped: stopped.Fulfill);
            helper.Send(new JsonObject { ["password"] = "test-pipe-secret", ["writePath"] = writePath, ["readPath"] = outside });
            await HelperTestSupport.Fulfillment([received, stopped], 8);
            failures.ThrowIfAny();
            helper.Cancel();
            Assert.False(File.Exists(writePath));
        }
        finally
        {
            File.Delete(writePath);
        }
    });

    [Fact]
    public Task TestReplyArrivesWhileHelperKeepsItsInputOpen() => HelperTestSupport.OnMainActor(async () =>
    {
        using var root = Fixture("process.stdin.once('data',()=>process.stdout.write('ready\\n'));setInterval(()=>{},1000);");
        var failures = new HelperFailures();
        var received = new HelperExpectation("Reply before helper exit");
        using var helper = new NodeHelperProcess(Runtime, root.File("test.cjs"),
            receive: data =>
            {
                var bytes = data.ToArray();
                failures.Run(() => Assert.Equal("ready"u8.ToArray(), bytes));
                received.Fulfill();
            }, stopped: () => { });
        try
        {
            helper.Send(new JsonObject { ["operation"] = "fixture" });
            await HelperTestSupport.Fulfillment([received], 3);
            failures.ThrowIfAny();
            Assert.True(helper.IsRunning);
        }
        finally { helper.Cancel(); }
    });

    [Fact]
    public Task TestDeadlineStopsSilentHelperAndNotifiesOnce() => HelperTestSupport.OnMainActor(async () =>
    {
        using var root = Fixture("setInterval(()=>{},1000);");
        var startedAt = Stopwatch.GetTimestamp();
        var failures = new HelperFailures();
        var stopped = new HelperExpectation("Deadline");
        using var helper = new NodeHelperProcess(Runtime, root.File("test.cjs"),
            receive: _ => failures.Run(() => Assert.Fail("Silent helper produced output")),
            stopped: stopped.Fulfill, timeout: 0.3);
        await HelperTestSupport.Fulfillment([stopped], 4);
        Assert.True(Stopwatch.GetElapsedTime(startedAt).TotalSeconds >= 0.25);
        Assert.Equal(NodeHelperProcess.Failure.Closed, Assert.Throws<NodeHelperProcess.Failure>(() => helper.Send(new JsonObject { ["operation"] = "later" })));
        helper.Cancel();
        failures.ThrowIfAny();
        stopped.AssertNotOverFulfilled();
    });

    [Fact]
    public Task TestOversizedInputRejectedBeforePipeWrite() => HelperTestSupport.OnMainActor(() =>
    {
        using var root = Fixture("process.stdin.resume();");
        using var helper = new NodeHelperProcess(Runtime, root.File("test.cjs"), receive: _ => { }, stopped: () => { });
        try
        {
            Assert.Equal(NodeHelperProcess.Failure.InvalidRequest,
                Assert.Throws<NodeHelperProcess.Failure>(() => helper.Send(new JsonObject { ["value"] = new string('x', 32768) })));
        }
        finally { helper.Cancel(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task TestOversizedOutputStopsHelperWithoutDeliveringIt() => HelperTestSupport.OnMainActor(async () =>
    {
        using var root = Fixture("process.stdout.write('ready\\n');process.stdout.write('x'.repeat(70000));setInterval(()=>{},1000);");
        var failures = new HelperFailures();
        var started = new HelperExpectation("Helper actually started");
        var stopped = new HelperExpectation("Output cap");
        using var helper = new NodeHelperProcess(Runtime, root.File("test.cjs"),
            receive: data =>
            {
                var text = System.Text.Encoding.UTF8.GetString(data);
                failures.Run(() => Assert.Equal("ready", text));
                started.Fulfill();
            },
            stopped: stopped.Fulfill);
        await HelperTestSupport.Fulfillment([started, stopped], 5);
        helper.Cancel();
        failures.ThrowIfAny();
    });

    [Fact]
    public Task TestHelperUsesAccountProxyAndRejectsBlockedDestination() => HelperTestSupport.OnMainActor(async () =>
    {
        const string source = """
            const net = require('node:net');
            require('node:readline').createInterface({input:process.stdin}).once('line', value=>{
              const request=JSON.parse(value), s=net.connect(request.relayPort,'127.0.0.1');
              let pending=Buffer.alloc(0), greeted=false;
              s.on('connect',()=>s.write(Buffer.from([5,1,0])));
              s.on('data',chunk=>{
                pending=Buffer.concat([pending,chunk]);
                if(!greeted && pending.length>=2){
                  greeted=true;pending=pending.subarray(2);
                  const host=Buffer.from(request.host);
                  s.write(Buffer.concat([Buffer.from([5,1,0,3,host.length]),host,Buffer.from([1,187])]));
                }
                if(greeted && pending.length>=10){
                  process.stdout.write(JSON.stringify({status:pending[1]})+'\n',()=>{s.destroy();process.exit(0);});
                }
              });
            });
            """;
        using var root = Fixture(source);
        using var upstream = new ProxyFixture();
        foreach (var (host, status) in new[] { ("api.steampowered.com", 0), ("example.com", 2) })
        {
            var failures = new HelperFailures();
            var response = new HelperExpectation(host);
            var stopped = new HelperExpectation("Stopped");
            using var helper = new NodeHelperProcess(Runtime, root.File("test.cjs"),
                receive: data =>
                {
                    var bytes = data.ToArray();
                    failures.Run(() => Assert.Equal(status, VaultJson.ParseObject(bytes)?.Number("status")));
                    response.Fulfill();
                },
                stopped: stopped.Fulfill, proxyEndpoint: upstream.Endpoint("socks_auth"), auditDestinations: true);
            helper.Send(new JsonObject { ["host"] = host });
            await HelperTestSupport.Fulfillment([response, stopped], 5);
            failures.ThrowIfAny();
            string[] audit = status == 0 ? [host] : [];
            Assert.Equal(audit, helper.DestinationAudit);
            helper.Cancel();
        }
        var routed = upstream.Events.Where(item => item.Is("socks")).ToList();
        Assert.Single(routed);
        Assert.Equal("api.steampowered.com", routed[0].Text("host"));
    });

    [Fact]
    public Task TestBundledBackpackHelperLoadsInsideSandboxAndRejectsInvalidRequest() => HelperTestSupport.OnMainActor(async () =>
    {
        var script = HelperTestSupport.UtilityScript("worker.cjs");
        var failures = new HelperFailures();
        var received = new HelperExpectation("Bundled helper rejected request");
        var stopped = new HelperExpectation("Bundled helper exited");
        using var helper = new NodeHelperProcess(Runtime, script,
            receive: data =>
            {
                var bytes = data.ToArray();
                failures.Run(() =>
                {
                    var value = VaultJson.Decode<BackpackWorkerEvent>(bytes);
                    Assert.Equal("error", value.Event);
                    Assert.Equal("INVALID_REQUEST", value.Code);
                });
                received.Fulfill();
            },
            stopped: stopped.Fulfill);
        helper.Send(new JsonObject { ["operation"] = "invalid" });
        await HelperTestSupport.Fulfillment([received, stopped], 5);
        failures.ThrowIfAny();
        helper.Cancel();
    });
}
