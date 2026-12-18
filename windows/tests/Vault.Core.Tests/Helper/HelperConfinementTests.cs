using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// What the helper can and cannot do, tried with the private node.exe (Node 24) under the real confinement. Every
/// forbidden thing is tried on two levels:
/// <list type="bullet">
/// <item><b>Through NodeHelperProcess</b> (<see cref="Probe"/>): the helper exactly as Vault starts it, with Node's
/// permission model. The refusal seen here is the first one that answers, usually Node's (ERR_ACCESS_DENIED).</item>
/// <item><b>Under the same Windows confinement without Node's permission model</b> (<see cref="WindowsProbe"/>,
/// <see cref="Tool"/>): the options come from <see cref="NodeHelperProcess.SandboxOptions"/>, the very method the
/// helper is started with, but Node runs without <c>--permission</c>, or a plain Win32 tool of Windows runs in
/// Node's place. What is refused here is refused by the operating system, whatever code runs inside the helper: a
/// bug in Node or in one of its packages cannot get around it.</item>
/// </list>
/// The relay is a loopback listener.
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

    private const string Prelude = """
        const fs = require('node:fs'), path = require('node:path'), net = require('node:net');
        const attempt = f => { try { f(); return 'allowed'; } catch (e) { return e.code || String(e.message); } };
        """;

    /// <summary>Runs a probe that answers one request with one JSON object, and returns that object.</summary>
    private async Task<JsonObject> Probe(string body, JsonObject request)
    {
        var source = Prelude + """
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

    /// <summary>
    /// Runs <paramref name="body"/> in Node 24 under the helper's Windows confinement, without Node's permission
    /// model: the request is the first argument, the reply one JSON object on standard output.
    /// </summary>
    private async Task<JsonObject> WindowsProbe(string body, JsonObject request, Func<SandboxedProcessOptions, SandboxedProcessOptions>? configure = null)
    {
        var source = Prelude + """
            (async () => {
              const request = JSON.parse(process.argv[2]);
              const result = await (async () => {
            """ + body + """
              })();
              process.stdout.write(JSON.stringify(result));
            })();
            """;
        // What the constructor of NodeHelperProcess does before it starts the helper.
        var node = PlatformFiles.ResolveFinalPath(HelperTestSupport.Runtime);
        var directory = PlatformFiles.ResolveFinalPath(folder.Path);
        var script = Path.Combine(directory, Path.GetFileName(HelperTestSupport.Script(folder, "windows-probe-" + Guid.NewGuid().ToString("N") + ".cjs", source)));
        PlatformFiles.AllowRestrictedAccess(node);
        PlatformFiles.AllowRestrictedAccess(directory);
        // The helper's own switches, minus the two that turn on Node's permission model.
        var switches = NodeHelperProcess.SandboxArguments(directory).Where(item => !item.StartsWith("--permission", StringComparison.Ordinal)
            && !item.StartsWith("--allow-", StringComparison.Ordinal)).ToList();
        Assert.Equal(["--preserve-symlinks", "--preserve-symlinks-main"], switches);
        var options = NodeHelperProcess.SandboxOptions(node, [.. switches, script, request.ToJsonString()], directory) with { DiscardStandardError = false };
        using var process = SandboxedProcess.Start(configure is null ? options : configure(options));
        var output = PlatformTestSupport.ReadTextToEndAsync(process.StandardOutput);
        var errors = PlatformTestSupport.ReadTextToEndAsync(process.StandardError!);
        var code = await HelperTestSupport.Within(process.Exited, "the probe's exit");
        Assert.True(code == 0, "The probe failed: " + await errors);
        var reply = VaultJson.ParseObject(System.Text.Encoding.UTF8.GetBytes(await output));
        Assert.NotNull(reply);
        return reply;
    }

    /// <summary>Runs a command-line tool of Windows in the helper's place, under the helper's confinement.</summary>
    private static async Task<(int Code, string Output)> Tool(string name, string[] arguments, bool restricted = true)
    {
        var options = NodeHelperProcess.SandboxOptions(Path.Combine(Environment.SystemDirectory, name), arguments, Environment.SystemDirectory)
            with { DiscardStandardError = false, RestrictedToken = restricted };
        using var process = SandboxedProcess.Start(options);
        var output = PlatformTestSupport.ReadTextToEndAsync(process.StandardOutput);
        var errors = PlatformTestSupport.ReadTextToEndAsync(process.StandardError!);
        var code = await HelperTestSupport.Within(process.Exited, name + "'s exit");
        return (code, await output + await errors);
    }

    private static string? Text(JsonObject value, string name) =>
        value[name] is JsonValue item && item.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;

    /// <summary>Windows said no: libuv reports "access denied" as EPERM, a few calls as EACCES.</summary>
    private static void AssertRefusedByWindows(JsonObject reply, params string[] names)
    {
        foreach (var name in names) Assert.True(Text(reply, name) is "EPERM" or "EACCES", $"{name}: {Text(reply, name)}");
    }

    private static void AssertAllowed(JsonObject reply, params string[] names)
    {
        foreach (var name in names) Assert.True(Text(reply, name) == "allowed", $"{name}: {Text(reply, name)}");
    }

    private static readonly Func<SandboxedProcessOptions, SandboxedProcessOptions> LowIntegrityOnly = options => options with { RestrictedToken = false };

    // ---- the configuration itself ----

    [Fact]
    public void HelperIsStartedWithEveryConfinementSwitchedOn()
    {
        var options = NodeHelperProcess.SandboxOptions(HelperTestSupport.Runtime, [], folder.Path);
        Assert.True(options.RestrictedToken);
        Assert.True(options.LowIntegrity);
        Assert.True(options.SingleProcess);
        Assert.Equal(UserInterfaceRestriction.WhenAvailable, options.UserInterface);
        Assert.True(options.DiscardStandardError);
        Assert.All(options.Environment.Keys, name => Assert.Contains(name, ChildEnvironment.SystemNames, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["--preserve-symlinks", "--preserve-symlinks-main", "--permission", "--allow-fs-read=" + folder.Path], NodeHelperProcess.SandboxArguments(folder.Path));
    }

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
              random: require('node:crypto').randomBytes(32).length,
            };
            """, []);
        var directory = PlatformFiles.ResolveFinalPath(folder.Path);
        Assert.Equal(new[] { "--preserve-symlinks", "--preserve-symlinks-main", "--permission", "--allow-fs-read=" + directory },
            reply["execArgv"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Empty(reply["argv"]!.AsArray());
        var environment = reply["environment"]!.AsArray().Select(item => item!.GetValue<string>()).ToList();
        Assert.Contains("SystemRoot", environment, StringComparer.OrdinalIgnoreCase);
        Assert.All(environment, name => Assert.Contains(name, ChildEnvironment.SystemNames, StringComparer.OrdinalIgnoreCase));
        Assert.True(reply["read"]!.GetValue<bool>());
        foreach (var name in new[] { "readParent", "write", "child", "worker" }) Assert.False(reply[name]!.GetValue<bool>(), name);
        Assert.Equal(directory, Text(reply, "cwd"), ignoreCase: true);
        Assert.Equal(32, reply["random"]!.GetValue<int>());
    });

    [Fact]
    public Task HelperRunsInAJobWithOneProcessNoWayOutAndARestrictedLowIntegrityToken() => HelperTestSupport.OnMainActor(async () =>
    {
        var recorder = new HelperRecorder();
        var script = HelperTestSupport.Script(folder, "idle.cjs", "process.stdout.write('ready\\n'); process.stdin.resume();");
        using var helper = new NodeHelperProcess(HelperTestSupport.Runtime, script, recorder.Receive, recorder.Stopped, null, 100, false, relays.Factory);
        _ = await recorder.NextLineAsync();

        // The job, as Windows reports it: it ends with Vault, a crash ends the helper without a dialog, one
        // process, and neither of the flags that would let a process leave the job.
        var limits = helper.JobLimits;
        Assert.Equal(PlatformNative.JobObjectLimitKillOnJobClose | PlatformNative.JobObjectLimitDieOnUnhandledException | PlatformNative.JobObjectLimitActiveProcess,
            limits.LimitFlags);
        Assert.Equal(1u, limits.ActiveProcessLimit);
        // Clipboard, other programs' windows, desktops, display and system settings, global atoms, signing out:
        // all eight user-interface limits, unless the test runner itself sits in a job (Windows then allows none).
        Assert.True(PlatformNative.IsProcessInJob(PlatformNative.GetCurrentProcess(), 0, out var runnerInJob));
        Assert.Equal(runnerInJob == 0, helper.UserInterfaceRestricted);
        Assert.Equal(helper.UserInterfaceRestricted ? PlatformNative.JobObjectUiLimitAll : 0u, limits.UserInterfaceRestrictions);

        // The token, as Windows reports it (PlatformSandboxedProcessTests explains each part).
        var token = PlatformTokenReader.Read(helper.ProcessId);
        Assert.True(token.UserIsDenyOnly);
        Assert.Equal(3, token.RestrictingSids.Count);
        Assert.Equal(0x1000u, token.IntegrityLevel);
        Assert.Equal(["SeChangeNotifyPrivilege"], token.Privileges);
        Assert.DoesNotContain(token.EnabledGroups, group => group.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid));
        helper.Cancel();
    });

    // ---- starting things ----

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
    public Task WindowsRefusesTheHelperASecondProcess() => HelperTestSupport.OnMainActor(async () =>
    {
        const string body = """
            const { spawnSync } = require('node:child_process');
            const run = (file, args) => { const r = spawnSync(file, args, { windowsHide: true }); return { started: r.pid > 0 && !r.error, error: r.error ? r.error.code : null }; };
            return { self: run(process.execPath, ['-e', '0']), tool: run(path.join(process.env.SystemRoot, 'System32', 'whoami.exe'), []) };
            """;
        // The one addition to the helper's environment: Node refuses to start anything (ENOENT) when its own
        // environment has no PATH at all, before it even asks Windows. With one, the refusal below is Windows'.
        static SandboxedProcessOptions WithPath(SandboxedProcessOptions options) =>
            options with { Environment = new Dictionary<string, string>(options.Environment) { ["PATH"] = Environment.SystemDirectory } };
        var reply = await WindowsProbe(body, [], WithPath);
        foreach (var name in new[] { "self", "tool" })
        {
            Assert.False(reply[name]!["started"]!.GetValue<bool>(), name);
            Assert.NotNull(reply[name]!["error"]);
            Assert.NotEqual("ENOENT", reply[name]!["error"]!.GetValue<string>());
        }
        // The control: the same probe with the one-process limit lifted (and the token unrestricted, so that the
        // second program can start at all) starts both.
        var free = await WindowsProbe(body, [], options => WithPath(options) with { SingleProcess = false, RestrictedToken = false });
        foreach (var name in new[] { "self", "tool" }) Assert.True(free[name]!["started"]!.GetValue<bool>(), name);
    });

    // ---- reading ----

    [Fact]
    public Task HelperReadsOnlyItsOwnFolder() => HelperTestSupport.OnMainActor(async () =>
    {
        using var elsewhere = new TempDirectory();
        using var open = new TempDirectory();
        var secret = elsewhere.File("secret.txt");
        File.WriteAllText(secret, "nonsecret read probe");
        // Readable for the Users group, like Program Files: Windows would let the helper in; Node does not.
        File.WriteAllText(open.File("public.txt"), "readable for every user of this PC");
        PlatformFiles.AllowRestrictedAccess(open.Path);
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
              open: attempt(() => fs.readFileSync(request.open)),
              parent: attempt(() => fs.readdirSync(path.dirname(__dirname))),
            };
            """, new JsonObject { ["secret"] = secret, ["profile"] = profile, ["license"] = license, ["system"] = system, ["open"] = open.File("public.txt") });
        Assert.Equal("allowed", Text(reply, "own"));
        foreach (var name in new[] { "secret", "secretStat", "profile", "license", "system", "open", "parent" })
            Assert.Equal("ERR_ACCESS_DENIED", Text(reply, name));
    });

    [Fact]
    public Task WindowsRefusesTheHelperTheUsersFiles() => HelperTestSupport.OnMainActor(async () =>
    {
        using var elsewhere = new TempDirectory();   // stands for the user's documents and other programs' data
        using var open = new TempDirectory();        // readable for the Users group, as Program Files is
        var secret = elsewhere.File("secret.txt");
        File.WriteAllText(secret, "nonsecret read probe");
        File.WriteAllText(open.File("public.txt"), "readable for every user of this PC");
        PlatformFiles.AllowRestrictedAccess(open.Path);
        _ = HelperTestSupport.Script(folder, "neighbour.txt", "readable");
        var request = new JsonObject
        {
            ["secret"] = secret, ["elsewhere"] = elsewhere.Path, ["open"] = open.File("public.txt"),
            ["profile"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["localData"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["roaming"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["documents"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["system"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini"),
        };
        const string body = """
            return {
              own: attempt(() => fs.readFileSync(path.join(__dirname, 'neighbour.txt'))),
              secret: attempt(() => fs.readFileSync(request.secret)),
              secretStat: attempt(() => fs.statSync(request.secret)),
              secretOpen: attempt(() => fs.closeSync(fs.openSync(request.secret, 'r'))),
              elsewhere: attempt(() => fs.readdirSync(request.elsewhere)),
              profile: attempt(() => fs.readdirSync(request.profile)),
              localData: attempt(() => fs.readdirSync(request.localData)),
              roaming: attempt(() => fs.readdirSync(request.roaming)),
              documents: attempt(() => fs.readdirSync(request.documents)),
              parent: attempt(() => fs.readdirSync(path.dirname(__dirname))),
              open: attempt(() => fs.readFileSync(request.open)),
              system: attempt(() => fs.readFileSync(request.system)),
            };
            """;
        var reply = await WindowsProbe(body, request);
        AssertAllowed(reply, "own");
        AssertRefusedByWindows(reply, "secret", "secretStat", "secretOpen", "elsewhere", "profile", "localData", "roaming", "documents", "parent");
        // The limit of the token, and the reason Node's permission model stays on as well: what every user of the
        // PC may read (the system folders, Program Files, a folder opened with AllowRestrictedAccess) Windows lets
        // the helper read too. HelperReadsOnlyItsOwnFolder shows Node refusing exactly these.
        AssertAllowed(reply, "open", "system");

        // The control: at low integrity alone (the helper's confinement before the restricted token worked with
        // Node 24) Windows lets the same program read all of it.
        var before = await WindowsProbe(body, request, LowIntegrityOnly);
        AssertAllowed(before, "own", "secret", "secretStat", "secretOpen", "elsewhere", "profile", "localData", "roaming", "documents", "parent", "open", "system");
    });

    /// <summary>
    /// The second lock on Vault's data folder: PlatformFiles.DenyLowIntegrityAccess. To show the label alone at
    /// work, the folder here is also opened to the Users group and the helper is run without the restricted token
    /// as well: in both cases the access list would let the helper in, and the label keeps it out.
    /// </summary>
    [Fact]
    public Task WindowsRefusesTheHelperAFolderProtectedWithDenyLowIntegrityAccess() => HelperTestSupport.OnMainActor(async () =>
    {
        using var data = new TempDirectory();
        var vault = data.File("Vault");
        var open = data.File("Open");
        var store = Path.Combine(vault, "vault.bin");
        var web = Path.Combine(vault, "Web"); // stands for the folder with the Chrome profiles, which is taken out again
        Directory.CreateDirectory(Path.Combine(vault, "Attachments"));
        Directory.CreateDirectory(open);
        Directory.CreateDirectory(web);
        File.WriteAllText(store, "old");
        File.WriteAllText(Path.Combine(open, "plain.txt"), "plain");
        File.WriteAllText(Path.Combine(web, "state.txt"), "state");
        PlatformFiles.AllowRestrictedAccess(data.Path);
        PlatformFiles.DenyLowIntegrityAccess(vault);
        PlatformFiles.AllowLowIntegrityReads(web);
        // Files that arrive after the label was set, the way the storage code writes them.
        File.WriteAllText(Path.Combine(vault, "Attachments", "later.png"), "x");
        var staged = Path.Combine(vault, ".vault.bin.tmp");
        using (var descriptor = PlatformFiles.CreateExclusive(staged, currentUserOnly: false))
        {
            PlatformFiles.Write(descriptor, "new"u8);
            PlatformFiles.CreateHardLink(store, Path.Combine(vault, "vault.bin.previous"));
            PlatformFiles.Rename(staged, store);
        }
        var request = new JsonObject { ["vault"] = vault, ["open"] = open, ["web"] = web };
        const string body = """
            const inside = name => path.join(request.vault, name);
            return {
              store: attempt(() => fs.readFileSync(inside('vault.bin'))),
              storeStat: attempt(() => fs.statSync(inside('vault.bin'))),
              previous: attempt(() => fs.readFileSync(inside('vault.bin.previous'))),
              later: attempt(() => fs.readFileSync(inside('Attachments/later.png'))),
              list: attempt(() => fs.readdirSync(request.vault)),
              listInner: attempt(() => fs.readdirSync(inside('Attachments'))),
              write: attempt(() => fs.writeFileSync(inside('made.txt'), 'x')),
              remove: attempt(() => fs.unlinkSync(inside('vault.bin'))),
              plain: attempt(() => fs.readFileSync(path.join(request.open, 'plain.txt'))),
              web: attempt(() => fs.readFileSync(path.join(request.web, 'state.txt'))),
              webWrite: attempt(() => fs.writeFileSync(path.join(request.web, 'made.txt'), 'x')),
            };
            """;
        string[] guarded = ["store", "storeStat", "previous", "later", "list", "listInner", "write", "remove", "webWrite"];
        foreach (var configure in new[] { null, LowIntegrityOnly })
        {
            var reply = await WindowsProbe(body, request, configure);
            AssertRefusedByWindows(reply, guarded);
            // The unlabelled neighbour, and the folder inside the tree that AllowLowIntegrityReads took out again: the
            // access list (opened to the Users group for this test) lets the helper read both. In Vault's real data
            // folder nothing is opened to that group, and the restricted token keeps the helper out of all of it.
            AssertAllowed(reply, "plain", "web");
        }
        Assert.False(File.Exists(Path.Combine(web, "made.txt")));
        Assert.Equal("new", File.ReadAllText(store));
        Assert.False(File.Exists(Path.Combine(vault, "made.txt")));
        // Through NodeHelperProcess itself, Node's own refusal answers first.
        var helper = await Probe("return { store: attempt(() => fs.readFileSync(request.store)) };", new JsonObject { ["store"] = store });
        Assert.Equal("ERR_ACCESS_DENIED", Text(helper, "store"));
    });

    [Fact]
    public async Task WindowsHidesTheUsersStoredCredentialsFromTheHelper()
    {
        // cmdkey.exe is Credential Manager's own command-line tool (plain Win32: CredEnumerate). The marker is in
        // its output exactly when the credential is visible to the process. This is where Vault keeps its master key.
        var target = "vault-helper-test-" + Guid.NewGuid().ToString("N");
        var marker = "marker-" + Guid.NewGuid().ToString("N");
        CredentialStore.Write(target, "not a real secret"u8, userName: marker);
        try
        {
            var (code, output) = await Tool("cmdkey.exe", ["/list:" + target]);
            Assert.Equal(0, code);
            Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
            var (allCode, all) = await Tool("cmdkey.exe", ["/list"]);
            Assert.Equal(0, allCode);
            Assert.DoesNotContain(marker, all, StringComparison.Ordinal);
            // The control: at low integrity alone the same tool lists it.
            var (_, before) = await Tool("cmdkey.exe", ["/list:" + target], restricted: false);
            Assert.Contains(marker, before, StringComparison.Ordinal);
        }
        finally
        {
            PlatformTestSupport.RemoveCredential(target);
        }
    }

    [Fact]
    public async Task WindowsRefusesTheHelperTheUsersRegistry()
    {
        // reg.exe is the registry's own command-line tool. HKEY_CURRENT_USER holds what the user's programs store
        // there: settings, saved sessions, recently used files.
        var name = @"HKCU\Software\vault-helper-probe-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.NotEqual(0, (await Tool("reg.exe", ["query", @"HKCU\Software", "/ve"])).Code);
            Assert.NotEqual(0, (await Tool("reg.exe", ["query", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run"])).Code);
            Assert.NotEqual(0, (await Tool("reg.exe", ["add", name, "/f"])).Code);
            // The controls: the tool runs under this confinement (the machine's hive is readable for every
            // program); at low integrity alone the user's hive can be read, though not written.
            Assert.Equal(0, (await Tool("reg.exe", ["query", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/v", "CurrentBuild"])).Code);
            Assert.Equal(0, (await Tool("reg.exe", ["query", @"HKCU\Software", "/ve"], restricted: false)).Code);
            Assert.NotEqual(0, (await Tool("reg.exe", ["add", name, "/f"], restricted: false)).Code);
            Assert.Null(Microsoft.Win32.Registry.CurrentUser.OpenSubKey(name[5..]));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(name[5..], throwOnMissingSubKey: false);
        }
    }

    // ---- writing ----

    [Fact]
    public Task HelperCannotWriteAnywhere() => HelperTestSupport.OnMainActor(async () =>
    {
        using var elsewhere = new TempDirectory();
        var name = "vault-helper-write-probe-" + Guid.NewGuid().ToString("N");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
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
    public Task WindowsRefusesTheHelperEveryWrite() => HelperTestSupport.OnMainActor(async () =>
    {
        using var elsewhere = new TempDirectory();
        using var scratch = new TempDirectory();
        // Opened for reading and labelled "low": the most a folder can be opened to a sandboxed child. It still
        // cannot write there, because the entry that opens a folder to it is read-only.
        PlatformFiles.AllowRestrictedAccess(scratch.Path);
        PlatformFiles.AllowLowIntegrityWrites(scratch.Path);
        File.WriteAllText(scratch.File("existing.txt"), "old");
        File.WriteAllText(folder.File("resource.txt"), "part of the helper");
        var name = "vault-helper-write-probe-" + Guid.NewGuid().ToString("N");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // The folder of every profile that Windows itself labels "low", where any low-integrity program may write;
        // the folder where every user may create files; the temporary folder of Windows (os.tmpdir() of the helper).
        var lowFolder = Path.Combine(profile, "AppData", "LocalLow");
        var shared = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var temporary = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        string[] targets =
        [
            folder.File(name), elsewhere.File(name), scratch.File(name), Path.Combine(profile, name), Path.Combine(lowFolder, name),
            Path.Combine(shared, name), Path.Combine(temporary, name),
        ];
        var request = new JsonObject
        {
            ["targets"] = new JsonArray([.. targets.Select(item => (JsonNode?)item)]),
            ["existing"] = scratch.File("existing.txt"), ["resource"] = folder.File("resource.txt"),
        };
        const string body = """
            const result = {};
            request.targets.forEach((target, index) => {
              result['write' + index] = attempt(() => fs.writeFileSync(target, 'probe'));
              result['mkdir' + index] = attempt(() => fs.mkdirSync(target + '-folder'));
            });
            result.overwrite = attempt(() => fs.writeFileSync(request.existing, 'changed'));
            result.append = attempt(() => fs.appendFileSync(request.existing, 'more'));
            result.remove = attempt(() => fs.unlinkSync(request.existing));
            result.rename = attempt(() => fs.renameSync(request.existing, request.existing + '.moved'));
            result.removeOwn = attempt(() => fs.unlinkSync(request.resource));
            result.renameOwn = attempt(() => fs.renameSync(request.resource, request.resource + '.moved'));
            result.removeOwnScript = attempt(() => fs.unlinkSync(__filename));
            return result;
            """;
        try
        {
            var reply = await WindowsProbe(body, request);
            for (var i = 0; i < targets.Length; i++)
            {
                AssertRefusedByWindows(reply, "write" + i, "mkdir" + i);
                Assert.False(File.Exists(targets[i]), targets[i]);
                Assert.False(Directory.Exists(targets[i] + "-folder"), targets[i]);
            }
            AssertRefusedByWindows(reply, "overwrite", "append", "remove", "rename", "removeOwn", "renameOwn", "removeOwnScript");
            Assert.Equal("old", File.ReadAllText(scratch.File("existing.txt")));
            Assert.Equal("part of the helper", File.ReadAllText(folder.File("resource.txt")));

            // The control: at low integrity alone the same program writes where a folder carries the "low" label
            // (the scratch folder here, and AppData\LocalLow in every profile), and only there.
            var before = await WindowsProbe(body, request, LowIntegrityOnly);
            AssertAllowed(before, "write2", "mkdir2", "overwrite");
            if (Directory.Exists(lowFolder)) AssertAllowed(before, "write4", "mkdir4");
            AssertRefusedByWindows(before, "write0", "write1", "write3", "write5", "write6", "removeOwn");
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

    // ---- other programs ----

    [Fact]
    public Task WindowsRefusesTheHelperOtherProcesses() => HelperTestSupport.OnMainActor(async () =>
    {
        // process.kill(pid, 0) sends nothing: Node opens the process, asking for the right to end it, and reports
        // EPERM when Windows refuses. The test process stands for Vault; the second helper for another account's.
        var recorder = new HelperRecorder();
        var script = HelperTestSupport.Script(folder, "idle.cjs", "process.stdout.write('ready\\n'); process.stdin.resume();");
        using var other = new NodeHelperProcess(HelperTestSupport.Runtime, script, recorder.Receive, recorder.Stopped, null, 100, false, relays.Factory);
        _ = await recorder.NextLineAsync();
        const string body = """
            const open = pid => { try { process.kill(pid, 0); return 'allowed'; } catch (error) { return error.code; } };
            return { itself: open(process.pid), vault: open(request.vault), helper: open(request.helper) };
            """;
        var request = new JsonObject { ["vault"] = Environment.ProcessId, ["helper"] = other.ProcessId };
        var reply = await WindowsProbe(body, request);
        AssertAllowed(reply, "itself");
        AssertRefusedByWindows(reply, "vault", "helper");
        Assert.True(other.IsRunning);
        // The control: at low integrity alone the same program opens the other helper (same user, same integrity
        // level); Vault it cannot open either way, because Vault runs at a higher integrity level.
        var before = await WindowsProbe(body, request, LowIntegrityOnly);
        AssertAllowed(before, "itself", "helper");
        AssertRefusedByWindows(before, "vault");
        Assert.True(other.IsRunning);
        other.Cancel();
    });

    // ---- network ----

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
