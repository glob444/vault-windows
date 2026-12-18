using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// What the helper can and cannot do, run through NodeHelperProcess with the private node.exe and the real
/// confinement (job, low integrity, Node's permission model). The relay is a loopback listener.
/// </summary>
[Collection(HelperCollection.Name)]
public sealed class HelperConfinementTests : IAsyncLifetime
{
    private readonly TempDirectory folder = new();
    private readonly HelperRelays relays = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await HelperTestSupport.AssertNoHelperLeftAsync();
        folder.Dispose();
    }

    /// <summary>Runs a probe that answers one request with one JSON object, and returns that object.</summary>
    private async Task<JsonObject> Probe(string body, JsonObject request)
    {
        var source = """
            const fs = require('node:fs'), path = require('node:path'), net = require('node:net');
            const attempt = f => { try { f(); return 'allowed'; } catch (e) { return e.code || String(e.message); } };
            require('node:readline').createInterface({input: process.stdin}).once('line', async line => {
              const request = JSON.parse(line);
              const result = await (async () => {
            """ + body + """
              })();
              process.stdout.write(JSON.stringify(result) + '\n', () => process.exit(0));
            });
            """;
        var recorder = new HelperRecorder();
        using var helper = new NodeHelperProcess(HelperTestSupport.Runtime, HelperTestSupport.Script(folder, "probe.cjs", source),
            recorder.Receive, recorder.Stopped, null, 100, false, relays.Factory);
        helper.Send(request);
        var reply = VaultJson.ParseObject(await recorder.NextLineAsync());
        Assert.NotNull(reply);
        await recorder.WaitStoppedAsync();
        return reply;
    }

    private static string? Text(JsonObject value, string name) =>
        value[name] is JsonValue item && item.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;

    [Fact]
    public Task HelperCannotStartAnyProcessOrThread() => HelperTestSupport.OnMainActor(async () =>
    {
        var reply = await Probe("""
            const child = require('node:child_process');
            return {
              spawnNode: attempt(() => child.spawnSync(process.execPath, ['-e', '1'])),
              execCmd: attempt(() => child.execFileSync(path.join(process.env.SystemRoot, 'System32', 'cmd.exe'), ['/c', 'exit'])),
              fork: attempt(() => child.fork(__filename)),
              worker: attempt(() => new (require('node:worker_threads').Worker)('1', {eval: true})),
              addon: attempt(() => process.dlopen({exports: {}}, path.join(process.env.SystemRoot, 'System32', 'kernel32.dll'))),
              wasi: attempt(() => new (require('node:wasi').WASI)({version: 'preview1'})),
              inspector: attempt(() => require('node:inspector').open(0)),
            };
            """, []);
        foreach (var name in new[] { "spawnNode", "execCmd", "fork", "worker", "wasi", "inspector" })
            Assert.Equal("ERR_ACCESS_DENIED", Text(reply, name));
        // Native addons are refused before any file is opened when --allow-addons is not given.
        Assert.Equal("ERR_DLOPEN_DISABLED", Text(reply, "addon"));
    });

    [Fact]
    public Task HelperReadsOnlyItsOwnFolder() => HelperTestSupport.OnMainActor(async () =>
    {
        using var elsewhere = new TempDirectory();
        var secret = elsewhere.File("secret.txt");
        File.WriteAllText(secret, "nonsecret read probe");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var license = Path.Combine(Path.GetDirectoryName(HelperTestSupport.Runtime)!, "NODE-LICENSE");
        var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini");
        _ = HelperTestSupport.Script(folder, "neighbour.txt", "readable");
        var reply = await Probe("""
            return {
              own: attempt(() => fs.readFileSync(path.join(__dirname, 'neighbour.txt'))),
              secret: attempt(() => fs.readFileSync(request.secret)),
              secretStat: attempt(() => fs.statSync(request.secret)),
              profile: attempt(() => fs.readdirSync(request.profile)),
              license: attempt(() => fs.readFileSync(request.license)),
              system: attempt(() => fs.readFileSync(request.system)),
              parent: attempt(() => fs.readdirSync(path.dirname(__dirname))),
            };
            """, new JsonObject { ["secret"] = secret, ["profile"] = profile, ["license"] = license, ["system"] = system });
        Assert.Equal("allowed", Text(reply, "own"));
        foreach (var name in new[] { "secret", "secretStat", "profile", "license", "system", "parent" })
            Assert.Equal("ERR_ACCESS_DENIED", Text(reply, name));
    });

    [Fact]
    public Task HelperCannotWriteAnywhere() => HelperTestSupport.OnMainActor(async () =>
    {
        using var elsewhere = new TempDirectory();
        var name = "vault-helper-write-probe-" + Guid.NewGuid().ToString("N");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // A low-integrity process may write here as far as Windows is concerned; Node's permission model refuses.
        var lowFolder = Path.Combine(profile, "AppData", "LocalLow");
        string[] targets = [folder.File(name), elsewhere.File(name), Path.Combine(profile, name), Path.Combine(lowFolder, name)];
        try
        {
            var reply = await Probe("""
                const result = {};
                request.targets.forEach((target, index) => {
                  result['write' + index] = attempt(() => fs.writeFileSync(target, 'probe'));
                  result['mkdir' + index] = attempt(() => fs.mkdirSync(target + '-folder'));
                });
                result.removeOwnScript = attempt(() => fs.unlinkSync(__filename));
                result.tmpdir = attempt(() => fs.mkdtempSync(path.join(require('node:os').tmpdir(), 'x')));
                return result;
                """, new JsonObject { ["targets"] = new JsonArray([.. targets.Select(item => (JsonNode?)item)]) });
            for (var i = 0; i < targets.Length; i++)
            {
                Assert.Equal("ERR_ACCESS_DENIED", Text(reply, "write" + i));
                Assert.Equal("ERR_ACCESS_DENIED", Text(reply, "mkdir" + i));
                Assert.False(File.Exists(targets[i]));
                Assert.False(Directory.Exists(targets[i] + "-folder"));
            }
            Assert.Equal("ERR_ACCESS_DENIED", Text(reply, "removeOwnScript"));
            Assert.Equal("ERR_ACCESS_DENIED", Text(reply, "tmpdir"));
            Assert.True(File.Exists(folder.File("probe.cjs")));
        }
        finally
        {
            foreach (var target in targets)
            {
                File.Delete(target);
                if (Directory.Exists(target + "-folder")) Directory.Delete(target + "-folder");
            }
        }
    });

    [Fact]
    public Task HelperRunsWithTheNodePermissionsAndEnvironmentItWasGiven() => HelperTestSupport.OnMainActor(async () =>
    {
        var reply = await Probe("""
            return {
              execArgv: process.execArgv,
              argv: process.argv.slice(2),
              environment: Object.keys(process.env),
              read: process.permission.has('fs.read', __dirname),
              readParent: process.permission.has('fs.read', path.dirname(__dirname)),
              write: process.permission.has('fs.write', __dirname),
              child: process.permission.has('child'),
              worker: process.permission.has('worker'),
              cwd: process.cwd(),
            };
            """, []);
        var directory = PlatformFiles.ResolveFinalPath(folder.Path);
        Assert.Equal(new[] { "--permission", "--allow-fs-read=" + directory }, reply["execArgv"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Empty(reply["argv"]!.AsArray());
        var environment = reply["environment"]!.AsArray().Select(item => item!.GetValue<string>()).ToList();
        Assert.Contains("SystemRoot", environment, StringComparer.OrdinalIgnoreCase);
        Assert.All(environment, name => Assert.Contains(name, ChildEnvironment.SystemNames, StringComparer.OrdinalIgnoreCase));
        Assert.True(reply["read"]!.GetValue<bool>());
        foreach (var name in new[] { "readParent", "write", "child", "worker" }) Assert.False(reply[name]!.GetValue<bool>(), name);
        Assert.Equal(directory, Text(reply, "cwd"), ignoreCase: true);
    });

    /// <summary>
    /// Not a protection but a documented limit: Windows offers no per-process network confinement without
    /// administrator rights, so the helper can reach loopback ports other than the relay's (and, by the same token,
    /// the internet). The macOS profile allowed only the relay. This test fails if that ever changes, so that the
    /// comment in NodeHelperProcess is revisited.
    /// </summary>
    [Fact]
    public Task HelperNetworkIsNotConfinedToTheRelayOnWindows() => HelperTestSupport.OnMainActor(async () =>
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var accepted = other.AcceptTcpClientAsync();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        var reply = await Probe("""
            const connect = port => new Promise(resolve => {
              const socket = net.connect({host: '127.0.0.1', port});
              socket.once('connect', () => { socket.destroy(); resolve(true); });
              socket.once('error', () => resolve(false));
            });
            return {relay: await connect(request.relayPort), other: await connect(request.other)};
            """, new JsonObject { ["other"] = port });
        Assert.True(reply["relay"]!.GetValue<bool>());
        Assert.True(reply["other"]!.GetValue<bool>());
        using var client = await HelperTestSupport.Within(accepted, "the other connection");
    });
}
