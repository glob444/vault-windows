using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Vault.Core;
using static Vault.Core.Tests.PlatformTestSupport;

namespace Vault.Core.Tests;

public sealed class PlatformSandboxedProcessTests
{
    private const string StayAlive = "process.stdout.write('ready\\n'); setInterval(() => {}, 1000);";

    [Fact]
    public async Task ChildGetsExactlyTheArgumentsEnvironmentAndFolderGiven()
    {
        using var folder = new TempDirectory();
        string[] arguments = ["two words", "", "quote\"inside", "trailing\\", "ünï 日本 😀"];
        var environment = SystemEnvironment();
        environment["VAULT_TEST_VALUE"] = "é=1; \"quoted\"";
        using var process = StartNode(folder,
            "process.stdout.write(JSON.stringify({argv: process.argv.slice(2), env: process.env, cwd: process.cwd(), pid: process.pid}));",
            arguments, options => options with { Environment = environment });
        var output = ReadTextToEndAsync(process.StandardOutput);
        var errors = ReadTextToEndAsync(process.StandardError!);
        Assert.True(await ExitCodeAsync(process) == 0, await errors);
        Assert.False(process.IsRunning);

        using var json = JsonDocument.Parse(await output);
        Assert.Equal(arguments, json.RootElement.GetProperty("argv").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(process.ProcessId, json.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal(PlatformFiles.ResolveFinalPath(folder.Path), PlatformFiles.ResolveFinalPath(json.RootElement.GetProperty("cwd").GetString()!), ignoreCase: true);
        // Nothing of the test's own environment arrived: no PATH, no USERPROFILE, no TEMP.
        var seen = json.RootElement.GetProperty("env").EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(environment.Keys.Order(StringComparer.OrdinalIgnoreCase), seen.Keys.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        Assert.Equal("é=1; \"quoted\"", seen["VAULT_TEST_VALUE"]);
        Assert.NotNull(Environment.GetEnvironmentVariable("PATH"));
    }

    [Fact]
    public async Task ChildRunsWithAnEmptyEnvironment()
    {
        // The witness is cmd.exe: "set" prints its whole environment, which is then only what cmd defines for itself.
        using (var shell = SandboxedProcess.Start(new SandboxedProcessOptions
        {
            Executable = Cmd,
            Arguments = ["/d", "/c", "set"],
            WorkingDirectory = Environment.SystemDirectory,
            Environment = new Dictionary<string, string>(),
            RestrictedToken = false,
        }))
        {
            var output = ReadTextToEndAsync(shell.StandardOutput);
            Assert.Equal(0, await ExitCodeAsync(shell));
            var names = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split('=')[0]).ToList();
            Assert.NotEmpty(names);
            Assert.All(names, name => Assert.Contains(name, new[] { "COMSPEC", "PATHEXT", "PROMPT" }, StringComparer.OrdinalIgnoreCase));
        }

        // Node 24 is not a possible witness, and this is why the helper is given ChildEnvironment.SystemNames:
        // without SystemRoot its OpenSSL finds no random source and Node aborts before running anything
        // ("Assertion failed: ncrypto::CSPRNG(nullptr, 0)", whatever the token). With SystemRoot alone it runs.
        using var folder = new TempDirectory();
        using (var bare = StartNode(folder, "process.stdout.write('ran');", null, options => options with { Environment = new Dictionary<string, string>() }))
        {
            var output = ReadTextToEndAsync(bare.StandardOutput);
            var errors = ReadTextToEndAsync(bare.StandardError!);
            Assert.NotEqual(0, await ExitCodeAsync(bare));
            Assert.Equal("", await output);
            Assert.Contains("CSPRNG", await errors, StringComparison.Ordinal);
        }
        var root = new Dictionary<string, string> { ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
        using (var rooted = StartNode(folder, "process.stdout.write(JSON.stringify(Object.keys(process.env)));", null, options => options with { Environment = root }))
        {
            var output = ReadTextToEndAsync(rooted.StandardOutput);
            Assert.Equal(0, await ExitCodeAsync(rooted));
            Assert.Equal("[\"SystemRoot\"]", await output);
        }
    }

    [Fact]
    public async Task LowIntegrityChildCanWriteOnlyWhereALowLabelAllowsIt()
    {
        using var folder = new TempDirectory();
        var scratch = folder.File("scratch");
        var ordinary = folder.File("ordinary");
        Directory.CreateDirectory(scratch);
        Directory.CreateDirectory(ordinary);
        File.WriteAllText(Path.Combine(ordinary, "existing.txt"), "original");
        PlatformFiles.AllowLowIntegrityWrites(scratch);
        // Somewhere in the real profile as well, where the helper must never be able to write.
        var profileProbe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".vault-platform-probe-" + Guid.NewGuid().ToString("N"));
        const string script = """
            const fs = require('node:fs'), path = require('node:path');
            const attempt = action => { try { action(); return true; } catch { return false; } };
            const [scratch, ordinary, profileProbe] = process.argv.slice(2);
            process.stdout.write(JSON.stringify({
              scratchCreate: attempt(() => fs.writeFileSync(path.join(scratch, 'made.txt'), 'by the helper')),
              scratchFolder: attempt(() => fs.mkdirSync(path.join(scratch, 'sub'))),
              scratchNested: attempt(() => fs.writeFileSync(path.join(scratch, 'sub', 'deep.txt'), 'deep')),
              ordinaryCreate: attempt(() => fs.writeFileSync(path.join(ordinary, 'made.txt'), 'x')),
              ordinaryOverwrite: attempt(() => fs.writeFileSync(path.join(ordinary, 'existing.txt'), 'changed')),
              ordinaryAppend: attempt(() => fs.appendFileSync(path.join(ordinary, 'existing.txt'), 'more')),
              ordinaryDelete: attempt(() => fs.unlinkSync(path.join(ordinary, 'existing.txt'))),
              ordinaryRename: attempt(() => fs.renameSync(path.join(ordinary, 'existing.txt'), path.join(ordinary, 'moved.txt'))),
              ordinaryFolder: attempt(() => fs.mkdirSync(path.join(ordinary, 'sub'))),
              profileCreate: attempt(() => fs.writeFileSync(profileProbe, 'x')),
              ordinaryRead: attempt(() => { if (fs.readFileSync(path.join(ordinary, 'existing.txt'), 'utf8') !== 'original') throw new Error('changed'); }),
            }));
            """;
        try
        {
            // Without the restricted token, so that what stops each write here is the integrity level alone.
            using var process = StartNode(folder, script, [scratch, ordinary, profileProbe], options => options with { RestrictedToken = false });
            var output = ReadTextToEndAsync(process.StandardOutput);
            var errors = ReadTextToEndAsync(process.StandardError!);
            Assert.True(await ExitCodeAsync(process) == 0, await errors);
            var result = JsonSerializer.Deserialize<Dictionary<string, bool>>(await output)!;

            foreach (var allowed in new[] { "scratchCreate", "scratchFolder", "scratchNested" }) Assert.True(result[allowed], allowed);
            foreach (var denied in new[] { "ordinaryCreate", "ordinaryOverwrite", "ordinaryAppend", "ordinaryDelete", "ordinaryRename", "ordinaryFolder", "profileCreate" })
                Assert.False(result[denied], denied);
            // Reading is NOT stopped by low integrity. This assertion documents the limit.
            Assert.True(result["ordinaryRead"]);

            Assert.Equal("by the helper", File.ReadAllText(Path.Combine(scratch, "made.txt")));
            Assert.Equal("deep", File.ReadAllText(Path.Combine(scratch, "sub", "deep.txt")));
            Assert.Equal("original", File.ReadAllText(Path.Combine(ordinary, "existing.txt")));
            Assert.Equal(["existing.txt"], Directory.GetFileSystemEntries(ordinary).Select(Path.GetFileName));
            Assert.False(File.Exists(profileProbe));
        }
        finally
        {
            File.Delete(profileProbe);
        }
    }

    /// <summary>
    /// The folder with the Chrome profiles lies inside Vault's protected data folder and is taken out of the
    /// protection with AllowLowIntegrityReads. A real low-integrity process then reads there, in both orders of the
    /// two calls, still cannot write there, and is still kept out of everything else in the tree.
    /// </summary>
    [Fact]
    public async Task LowIntegrityChildReadsAFolderTakenOutOfAProtectedTreeAndNothingElseInIt()
    {
        using var folder = new TempDirectory();
        const string script = """
            const fs = require('node:fs'), path = require('node:path');
            const attempt = action => { try { action(); return true; } catch { return false; } };
            const [vault, web] = process.argv.slice(2);
            process.stdout.write(JSON.stringify({
              readVault: attempt(() => fs.readFileSync(path.join(vault, 'vault.bin'))),
              listVault: attempt(() => fs.readdirSync(vault)),
              readOld: attempt(() => fs.readFileSync(path.join(web, 'Account', 'old.txt'))),
              readNew: attempt(() => fs.readFileSync(path.join(web, 'Account', 'new.txt'))),
              listWeb: attempt(() => fs.readdirSync(web)),
              writeWeb: attempt(() => fs.writeFileSync(path.join(web, 'made.txt'), 'x')),
              changeWeb: attempt(() => fs.writeFileSync(path.join(web, 'Account', 'old.txt'), 'changed')),
            }));
            """;
        foreach (var exemptFirst in new[] { false, true })
        {
            var vault = folder.File(exemptFirst ? "second" : "first");
            var web = Path.Combine(vault, "Web");
            Directory.CreateDirectory(Path.Combine(web, "Account"));
            File.WriteAllText(Path.Combine(vault, "vault.bin"), "secret");
            File.WriteAllText(Path.Combine(web, "Account", "old.txt"), "old");
            if (exemptFirst) PlatformFiles.AllowLowIntegrityReads(web);
            PlatformFiles.DenyLowIntegrityAccess(vault);
            if (!exemptFirst) PlatformFiles.AllowLowIntegrityReads(web);
            File.WriteAllText(Path.Combine(web, "Account", "new.txt"), "new");

            using var process = StartNode(folder, script, [vault, web], options => options with { RestrictedToken = false });
            var output = ReadTextToEndAsync(process.StandardOutput);
            var errors = ReadTextToEndAsync(process.StandardError!);
            Assert.True(await ExitCodeAsync(process) == 0, await errors);
            var result = JsonSerializer.Deserialize<Dictionary<string, bool>>(await output)!;
            foreach (var allowed in new[] { "readOld", "readNew", "listWeb" }) Assert.True(result[allowed], $"{allowed} (taken out first: {exemptFirst})");
            foreach (var denied in new[] { "readVault", "listVault", "writeWeb", "changeWeb" }) Assert.False(result[denied], $"{denied} (taken out first: {exemptFirst})");
            Assert.Equal("old", File.ReadAllText(Path.Combine(web, "Account", "old.txt")));
            Assert.False(File.Exists(Path.Combine(web, "made.txt")));
        }
    }

    [Fact]
    public async Task LowIntegrityChildIsKeptOutOfAFolderThatDeniesLowIntegrityAccess()
    {
        using var folder = new TempDirectory();
        var guarded = folder.File("guarded");
        var open = folder.File("open");
        Directory.CreateDirectory(Path.Combine(guarded, "inner"));
        Directory.CreateDirectory(open);
        File.WriteAllText(Path.Combine(guarded, "before.txt"), "secret");
        File.WriteAllText(Path.Combine(guarded, "inner", "deep.txt"), "secret");
        File.WriteAllText(Path.Combine(open, "plain.txt"), "plain");
        PlatformFiles.DenyLowIntegrityAccess(guarded);
        File.WriteAllText(Path.Combine(guarded, "after.txt"), "secret"); // created later: the label is inherited
        // Replaced the way AtomicFileWriter does it: a staged file with its own access list, renamed over the old one.
        File.WriteAllText(Path.Combine(guarded, "replaced.txt"), "old secret");
        using (var staged = PlatformFiles.CreateExclusive(Path.Combine(guarded, ".replaced.tmp"), currentUserOnly: true))
        {
            PlatformFiles.Write(staged, "secret"u8);
            PlatformFiles.CreateHardLink(Path.Combine(guarded, "replaced.txt"), Path.Combine(guarded, "replaced.previous"));
            PlatformFiles.Rename(Path.Combine(guarded, ".replaced.tmp"), Path.Combine(guarded, "replaced.txt"));
        }
        const string script = """
            const fs = require('node:fs'), path = require('node:path');
            const attempt = action => { try { action(); return true; } catch { return false; } };
            const [guarded, open] = process.argv.slice(2);
            process.stdout.write(JSON.stringify({
              readBefore: attempt(() => fs.readFileSync(path.join(guarded, 'before.txt'))),
              readDeep: attempt(() => fs.readFileSync(path.join(guarded, 'inner', 'deep.txt'))),
              readAfter: attempt(() => fs.readFileSync(path.join(guarded, 'after.txt'))),
              readReplaced: attempt(() => fs.readFileSync(path.join(guarded, 'replaced.txt'))),
              readPrevious: attempt(() => fs.readFileSync(path.join(guarded, 'replaced.previous'))),
              stat: attempt(() => fs.statSync(path.join(guarded, 'before.txt'))),
              list: attempt(() => fs.readdirSync(guarded)),
              write: attempt(() => fs.writeFileSync(path.join(guarded, 'made.txt'), 'x')),
              remove: attempt(() => fs.unlinkSync(path.join(guarded, 'before.txt'))),
              readPlain: attempt(() => fs.readFileSync(path.join(open, 'plain.txt'))),
            }));
            """;
        async Task<Dictionary<string, bool>> RunAsync(bool lowIntegrity)
        {
            using var process = StartNode(folder, script, [guarded, open], options => options with { LowIntegrity = lowIntegrity, RestrictedToken = false });
            var output = ReadTextToEndAsync(process.StandardOutput);
            var errors = ReadTextToEndAsync(process.StandardError!);
            Assert.True(await ExitCodeAsync(process) == 0, await errors);
            return JsonSerializer.Deserialize<Dictionary<string, bool>>(await output)!;
        }

        var confined = await RunAsync(lowIntegrity: true);
        foreach (var denied in new[] { "readBefore", "readDeep", "readAfter", "readReplaced", "readPrevious", "stat", "list", "write", "remove" })
            Assert.False(confined[denied], denied);
        Assert.True(confined["readPlain"]); // elsewhere a low-integrity process reads freely: that is the limit this label answers
        Assert.Equal(["after.txt", "before.txt", "inner", "replaced.previous", "replaced.txt"],
            Directory.GetFileSystemEntries(guarded).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // The user's ordinary programs, this test among them, are not affected at all.
        Assert.Equal("secret", File.ReadAllText(Path.Combine(guarded, "before.txt")));
        File.WriteAllText(Path.Combine(guarded, "before.txt"), "changed");
        var ordinary = await RunAsync(lowIntegrity: false);
        foreach (var allowed in new[] { "readBefore", "readDeep", "readAfter", "readReplaced", "readPrevious", "stat", "list", "write", "remove", "readPlain" })
            Assert.True(ordinary[allowed], allowed);
    }

    [Fact]
    public async Task ConfinedChildCanStillReachAServerOnThisComputer()
    {
        // The helper talks to Vault's relay on 127.0.0.1. Windows sockets need SystemRoot in the
        // environment; ChildEnvironment.SystemNames provides it. Nothing leaves this computer.
        using var folder = new TempDirectory();
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        const string script = """
            const socket = require('node:net').connect(Number(process.argv[2]), '127.0.0.1');
            socket.on('connect', () => socket.end('hello from the helper\n'));
            socket.on('close', () => process.stdout.write('sent\n'));
            socket.on('error', error => { process.stdout.write('failed ' + error.code + '\n'); });
            """;
        using var process = StartNode(folder, script, [port.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var errors = ReadTextToEndAsync(process.StandardError!);
        var accepting = listener.AcceptTcpClientAsync();
        // Either the connection arrives or the child says why not; whichever happens ends the wait.
        var outcome = ReadLineAsync(process.StandardOutput);
        var first = await Task.WhenAny(accepting, outcome).WaitAsync(Limit);
        Assert.True(first == accepting, "The child could not connect: " + (first == outcome ? await outcome : "") + (first == outcome ? await errors : ""));
        using (var client = await accepting)
        using (var reader = new StreamReader(client.GetStream()))
        {
            Assert.Equal("hello from the helper", await reader.ReadLineAsync().WaitAsync(Limit));
        }
        Assert.Equal("sent", await outcome);
        Assert.Equal(0, await ExitCodeAsync(process));
    }

    [Fact]
    public async Task RestrictedChildReachesOnlyWhatWasOpenedToIt()
    {
        using var folder = new TempDirectory();   // opened for reading by StartNode, like the helper's own folder
        using var users = new TempDirectory();    // stands for everything else the user has
        var scratch = users.File("scratch");
        var world = users.File("world");
        Directory.CreateDirectory(scratch);
        Directory.CreateDirectory(world);
        File.WriteAllText(users.File("document.txt"), "the user's own");
        File.WriteAllText(folder.File("resource.txt"), "part of the helper");
        File.WriteAllText(Path.Combine(scratch, "existing.txt"), "old");
        File.WriteAllText(Path.Combine(world, "notice.txt"), "for everyone");
        // Opened for reading, and labelled so that a low-integrity process may write: a restricted child
        // still cannot write there, because the entry that opens a folder to it is read-only.
        PlatformFiles.AllowRestrictedAccess(scratch);
        PlatformFiles.AllowLowIntegrityWrites(scratch);
        // Granted to Everyone (as a shared folder is), not to the Users group: Everyone is not among the
        // identities a restricted child is checked against.
        var shared = new DirectoryInfo(world).GetAccessControl();
        shared.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(world).SetAccessControl(shared);
        const string script = """
            const fs = require('node:fs'), path = require('node:path');
            const attempt = action => { try { action(); return true; } catch { return false; } };
            const [own, users, scratch, world, profile, lowProbe] = process.argv.slice(2);
            process.stdout.write(JSON.stringify({
              ownRead: attempt(() => fs.readFileSync(path.join(own, 'resource.txt'))),
              ownList: attempt(() => fs.readdirSync(own)),
              ownWrite: attempt(() => fs.writeFileSync(path.join(own, 'made.txt'), 'x')),
              ownDelete: attempt(() => fs.unlinkSync(path.join(own, 'resource.txt'))),
              usersRead: attempt(() => fs.readFileSync(path.join(users, 'document.txt'))),
              usersStat: attempt(() => fs.statSync(path.join(users, 'document.txt'))),
              usersList: attempt(() => fs.readdirSync(users)),
              usersWrite: attempt(() => fs.writeFileSync(path.join(users, 'made.txt'), 'x')),
              profileList: attempt(() => fs.readdirSync(profile)),
              worldRead: attempt(() => fs.readFileSync(path.join(world, 'notice.txt'))),
              scratchRead: attempt(() => fs.readFileSync(path.join(scratch, 'existing.txt'))),
              scratchWrite: attempt(() => fs.writeFileSync(path.join(scratch, 'made.txt'), 'by the helper')),
              scratchDelete: attempt(() => fs.unlinkSync(path.join(scratch, 'existing.txt'))),
              systemRead: attempt(() => fs.readdirSync(process.env.SystemRoot)),
              lowProbe: lowProbe !== '-' && attempt(() => fs.writeFileSync(lowProbe, 'x')),
              random: require('node:crypto').randomBytes(16).length,
            }));
            """;
        // The one folder of every profile that Windows itself labels "low": any low-integrity
        // process may write there, unless its token is restricted as well.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localLow = Path.Combine(profile, "AppData", "LocalLow");
        var lowProbe = Directory.Exists(localLow) ? Path.Combine(localLow, "vault-platform-probe-" + Guid.NewGuid().ToString("N") + ".tmp") : "-";
        string[] arguments = [folder.Path, users.Path, scratch, world, profile, lowProbe];
        try
        {
            await CheckAsync();
        }
        finally
        {
            if (lowProbe != "-") File.Delete(lowProbe);
        }
        return;

        async Task<Dictionary<string, JsonElement>> RunAsync(bool restricted, bool lowIntegrity)
        {
            using var process = StartNode(folder, script, arguments, options => options with { RestrictedToken = restricted, LowIntegrity = lowIntegrity });
            var output = ReadTextToEndAsync(process.StandardOutput);
            var errors = ReadTextToEndAsync(process.StandardError!);
            Assert.True(await ExitCodeAsync(process) == 0, await errors);
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await output)!;
        }

        async Task CheckAsync()
        {
            string[] allowed = ["ownRead", "ownList", "scratchRead", "systemRead"];
            string[] denied = ["ownWrite", "ownDelete", "usersRead", "usersStat", "usersList", "usersWrite", "profileList", "worldRead", "scratchWrite", "scratchDelete", "lowProbe"];
            foreach (var lowIntegrity in new[] { true, false })
            {
                var result = await RunAsync(restricted: true, lowIntegrity);
                foreach (var name in allowed) Assert.True(result[name].GetBoolean(), name + " low=" + lowIntegrity);
                foreach (var name in denied) Assert.False(result[name].GetBoolean(), name + " low=" + lowIntegrity);
                // Node 24 seeds its random numbers through CryptAcquireContext; that it runs at all shows the token lets it.
                Assert.Equal(16, result["random"].GetInt32());
                Assert.Equal(["existing.txt"], Directory.GetFileSystemEntries(scratch).Select(Path.GetFileName));
                Assert.Equal("old", File.ReadAllText(Path.Combine(scratch, "existing.txt")));
                Assert.Equal("part of the helper", File.ReadAllText(folder.File("resource.txt")));
                Assert.Equal(["document.txt", "scratch", "world"], Directory.GetFileSystemEntries(users.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
                Assert.False(File.Exists(lowProbe));
            }

            // The control: at low integrity alone the same child reads all of it, and writes where
            // Windows labels a folder "low", but nowhere else.
            var unrestricted = await RunAsync(restricted: false, lowIntegrity: true);
            foreach (var name in new[] { "ownRead", "ownList", "usersRead", "usersStat", "usersList", "profileList", "worldRead", "scratchRead", "scratchWrite", "scratchDelete", "systemRead" })
                Assert.True(unrestricted[name].GetBoolean(), name);
            foreach (var name in new[] { "ownWrite", "ownDelete", "usersWrite" }) Assert.False(unrestricted[name].GetBoolean(), name);
            if (lowProbe != "-") Assert.True(unrestricted["lowProbe"].GetBoolean());
        }
    }

    [Fact]
    public async Task RestrictedChildCannotReadTheUsersRegistryHive()
    {
        // reg.exe is the registry's own command-line tool: plain Win32, no Node in between. HKEY_CURRENT_USER
        // is where the user's programs keep their settings, saved sessions and recent files. Nothing is changed.
        async Task<int> QueryAsync(string key, bool restricted)
        {
            using var process = SandboxedProcess.Start(new SandboxedProcessOptions
            {
                Executable = Path.Combine(Environment.SystemDirectory, "reg.exe"),
                Arguments = ["query", key, "/ve"],
                WorkingDirectory = Environment.SystemDirectory,
                Environment = SystemEnvironment(),
                RestrictedToken = restricted,
            });
            var output = ReadTextToEndAsync(process.StandardOutput);
            var errors = ReadTextToEndAsync(process.StandardError!);
            var code = await ExitCodeAsync(process);
            _ = await output;
            _ = await errors;
            return code;
        }

        Assert.NotEqual(0, await QueryAsync(@"HKCU\Software", restricted: true));
        Assert.NotEqual(0, await QueryAsync(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", restricted: true));
        // The controls: the tool works under this token (the machine's hive is readable for every program),
        // and at low integrity alone the user's hive is wide open.
        Assert.Equal(0, await QueryAsync(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", restricted: true));
        Assert.Equal(0, await QueryAsync(@"HKCU\Software", restricted: false));
    }

    [Fact]
    public async Task RestrictedChildHasTheTokenTheReadmeDescribes()
    {
        using var folder = new TempDirectory();
        using var first = StartNode(folder, StayAlive);
        using var second = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(first.StandardOutput));
        Assert.Equal("ready", await ReadLineAsync(second.StandardOutput));
        var token = PlatformTokenReader.Read(first.ProcessId);
        var other = PlatformTokenReader.Read(second.ProcessId);
        using var identity = WindowsIdentity.GetCurrent();
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var restrictedCode = new SecurityIdentifier(WellKnownSidType.RestrictedCodeSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        // Check 1: the user's own identity only denies; Administrators, when the user has it at all, likewise.
        Assert.Equal(identity.User, token.User);
        Assert.True(token.UserIsDenyOnly);
        Assert.DoesNotContain(administrators, token.EnabledGroups);
        Assert.Contains(users, token.EnabledGroups);
        // Check 2: the Users group, RESTRICTED and an identity of this child alone. Not Everyone, not the logon session.
        Assert.Equal(3, token.RestrictingSids.Count);
        Assert.Contains(users, token.RestrictingSids);
        Assert.Contains(restrictedCode, token.RestrictingSids);
        var own = Assert.Single(token.RestrictingSids, sid => sid.Value.StartsWith("S-1-0-", StringComparison.Ordinal));
        var othersOwn = Assert.Single(other.RestrictingSids, sid => sid.Value.StartsWith("S-1-0-", StringComparison.Ordinal));
        Assert.NotEqual(own, othersOwn);
        // The default access list: the logon session (it passes check 1), SYSTEM and the child's own identity
        // (it passes check 2). This is what lets the child open its own token, which Node 24 needs.
        Assert.NotNull(token.LogonSession);
        Assert.Contains(token.LogonSession, token.EnabledGroups);
        Assert.Equal(new[] { token.LogonSession, system, own }.Select(sid => sid.Value).Order(StringComparer.Ordinal),
            token.DefaultAccessList.Select(sid => sid.Value).Order(StringComparer.Ordinal));
        Assert.Equal(0x1000u, token.IntegrityLevel);
        // Every privilege is gone but the one each program needs to walk folders.
        Assert.Equal(["SeChangeNotifyPrivilege"], token.Privileges);

        // Low integrity alone: the user stays enabled, nothing restricts, but Administrators and the privileges are gone too.
        using var low = StartNode(folder, StayAlive, null, options => options with { RestrictedToken = false });
        Assert.Equal("ready", await ReadLineAsync(low.StandardOutput));
        var lowToken = PlatformTokenReader.Read(low.ProcessId);
        Assert.False(lowToken.UserIsDenyOnly);
        Assert.Empty(lowToken.RestrictingSids);
        Assert.DoesNotContain(administrators, lowToken.EnabledGroups);
        Assert.Equal(0x1000u, lowToken.IntegrityLevel);
        Assert.Equal(["SeChangeNotifyPrivilege"], lowToken.Privileges);
    }

    [Fact]
    public async Task OneRestrictedChildCannotOpenAnotherNorTheProgramThatStartedIt()
    {
        // process.kill(pid, 0) sends nothing: Node opens the process (with the right to end it) and reports
        // EPERM when Windows refuses that. A helper holds one account's secrets; another helper must not reach it.
        using var folder = new TempDirectory();
        const string script = """
            const attempt = pid => { try { process.kill(pid, 0); return 'opened'; } catch (error) { return error.code; } };
            process.stdout.write('ready\n');
            require('node:readline').createInterface({input: process.stdin}).on('line', line =>
              process.stdout.write(JSON.stringify(line.split(' ').map(Number).map(attempt)) + '\n'));
            """;
        async Task<string[]> AskAsync(SandboxedProcess process, params int[] targets)
        {
            Assert.True(process.TryWriteStandardInput(Encoding.UTF8.GetBytes(string.Join(' ', targets) + "\n")));
            return JsonSerializer.Deserialize<string[]>((await ReadLineAsync(process.StandardOutput))!)!;
        }

        using var first = StartNode(folder, script);
        using var second = StartNode(folder, script);
        Assert.Equal("ready", await ReadLineAsync(first.StandardOutput));
        Assert.Equal("ready", await ReadLineAsync(second.StandardOutput));
        Assert.Equal(["opened", "EPERM", "EPERM"], await AskAsync(first, first.ProcessId, second.ProcessId, Environment.ProcessId));
        Assert.Equal(["EPERM", "opened", "EPERM"], await AskAsync(second, first.ProcessId, second.ProcessId, Environment.ProcessId));
        Assert.True(first.IsRunning);
        Assert.True(second.IsRunning);

        // The control: two children at low integrity alone open each other (same user, same level).
        using var third = StartNode(folder, script, null, options => options with { RestrictedToken = false });
        using var fourth = StartNode(folder, script, null, options => options with { RestrictedToken = false });
        Assert.Equal("ready", await ReadLineAsync(third.StandardOutput));
        Assert.Equal("ready", await ReadLineAsync(fourth.StandardOutput));
        Assert.Equal(["opened", "opened"], await AskAsync(third, third.ProcessId, fourth.ProcessId));
        // Such a child, like any ordinary program of the user, can also open a restricted one: the token
        // confines what a restricted child reaches, it does not hide the child from the user's other programs.
        Assert.Equal(["opened"], await AskAsync(third, first.ProcessId));
    }

    [Fact]
    public async Task RestrictedChildCannotSeeTheUsersStoredCredentials()
    {
        // cmdkey.exe is the Credential Manager's own command-line tool. The marker is found in
        // its output exactly when the credential is visible to the process (texts around it are
        // translated, the user name is not).
        using var folder = new TempDirectory();
        var target = "vault-platform-test-" + Guid.NewGuid().ToString("N");
        var marker = "marker-" + Guid.NewGuid().ToString("N");
        async Task<string> ListAsync(bool restricted)
        {
            using var process = SandboxedProcess.Start(new SandboxedProcessOptions
            {
                Executable = Path.Combine(Environment.SystemDirectory, "cmdkey.exe"),
                Arguments = ["/list:" + target],
                WorkingDirectory = Environment.SystemDirectory,
                Environment = SystemEnvironment(),
                RestrictedToken = restricted,
            });
            var output = ReadTextToEndAsync(process.StandardOutput);
            var errors = ReadTextToEndAsync(process.StandardError!);
            Assert.True(await ExitCodeAsync(process) == 0, await errors);
            return await output;
        }

        CredentialStore.Write(target, "not a real secret"u8, userName: marker);
        try
        {
            Assert.DoesNotContain(marker, await ListAsync(restricted: true), StringComparison.Ordinal);
            // The control, and the reason the restricted token exists: low integrity alone hides nothing here.
            Assert.Contains(marker, await ListAsync(restricted: false), StringComparison.Ordinal);
        }
        finally
        {
            RemoveCredential(target);
        }
    }

    [Fact]
    public async Task WithAnUnchangedTokenTheSameChildCanWrite()
    {
        // The control for the tests above: it is the token, not Node or the job, that stops the writes.
        using var folder = new TempDirectory();
        var target = folder.File("made.txt");
        using var process = StartNode(folder, "require('node:fs').writeFileSync(process.argv[2], 'written');", [target],
            options => options with { LowIntegrity = false, RestrictedToken = false });
        Assert.Equal(0, await ExitCodeAsync(process));
        Assert.Equal("written", File.ReadAllText(target));
    }

    [Fact]
    public async Task SingleProcessChildCannotStartAnotherProcess()
    {
        using var folder = new TempDirectory();
        const string script = """
            const { spawnSync } = require('node:child_process');
            const cmd = process.env.SystemRoot + '\\System32\\cmd.exe';
            const run = (file, args) => { const r = spawnSync(file, args, { windowsHide: true }); return { started: r.pid > 0 && !r.error, status: r.status, error: r.error ? r.error.code : null }; };
            process.stdout.write(JSON.stringify({ self: run(process.execPath, ['-e', '0']), shell: run(cmd, ['/d', '/c', 'exit 0']) }));
            """;
        // Node refuses to start anything (ENOENT) when its own environment has no PATH at all.
        // With one, a failure here is Windows refusing, which is what this test is about.
        var environment = SystemEnvironment();
        environment["PATH"] = Environment.SystemDirectory;
        // The restricted token is off in both runs: it would stop the second program for a reason
        // of its own (no console), and this test is about the limit of the job.
        using (var confined = StartNode(folder, script, null, options => options with { Environment = environment, RestrictedToken = false }))
        {
            var output = ReadTextToEndAsync(confined.StandardOutput);
            var errors = ReadTextToEndAsync(confined.StandardError!);
            Assert.True(await ExitCodeAsync(confined) == 0, await errors);
            using var json = JsonDocument.Parse(await output);
            foreach (var attempt in new[] { "self", "shell" })
            {
                Assert.False(json.RootElement.GetProperty(attempt).GetProperty("started").GetBoolean(), attempt + ": " + await output);
                var error = json.RootElement.GetProperty(attempt).GetProperty("error").GetString();
                Assert.NotNull(error);
                Assert.NotEqual("ENOENT", error); // the program was found; starting it was refused
            }
        }
        // The control: with the limit switched off the very same script starts both.
        using (var free = StartNode(folder, script, null, options => options with { SingleProcess = false, Environment = environment, RestrictedToken = false }))
        {
            var output = ReadTextToEndAsync(free.StandardOutput);
            var errors = ReadTextToEndAsync(free.StandardError!);
            Assert.True(await ExitCodeAsync(free) == 0, await errors);
            using var json = JsonDocument.Parse(await output);
            foreach (var attempt in new[] { "self", "shell" })
            {
                Assert.True(json.RootElement.GetProperty(attempt).GetProperty("started").GetBoolean(), attempt + ": " + await output);
                Assert.Equal(0, json.RootElement.GetProperty(attempt).GetProperty("status").GetInt32());
            }
        }
    }

    [Fact]
    public async Task ChildIsInsideAJobAtLowIntegrity()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        using var handle = PlatformNative.OpenProcess(PlatformNative.ProcessQueryLimitedInformation, false, (uint)process.ProcessId);
        Assert.False(handle.IsInvalid);
        Assert.True(PlatformNative.IsProcessInJob(handle, 0, out var inJob));
        Assert.NotEqual(0, inJob);
        Assert.Equal(0x1000u, IntegrityLevel(handle)); // SECURITY_MANDATORY_LOW_RID
        // What Windows reports about the job, not what was asked for: it dies with its last handle, a crash
        // ends the child without a dialog, one process, and no flag that would let a process leave the job.
        var limits = process.QueryJobLimits();
        Assert.Equal(PlatformNative.JobObjectLimitKillOnJobClose | PlatformNative.JobObjectLimitDieOnUnhandledException | PlatformNative.JobObjectLimitActiveProcess,
            limits.LimitFlags);
        Assert.Equal(0u, limits.LimitFlags & (PlatformNative.JobObjectLimitBreakawayOk | PlatformNative.JobObjectLimitSilentBreakawayOk));
        Assert.Equal(1u, limits.ActiveProcessLimit);
        Assert.Equal(process.UserInterfaceRestricted ? PlatformNative.JobObjectUiLimitAll : 0u, limits.UserInterfaceRestrictions);
        Assert.True(process.IsRunning);
        Assert.False(process.Exited.IsCompleted);
        Assert.Equal(process.ProcessId, process.Identity.ProcessId);
        Assert.Equal(ProcessCatalog.Identify(process.ProcessId), process.Identity);

        using var ordinary = StartNode(folder, StayAlive, null, options => options with { LowIntegrity = false });
        Assert.Equal("ready", await ReadLineAsync(ordinary.StandardOutput));
        using var ordinaryHandle = PlatformNative.OpenProcess(PlatformNative.ProcessQueryLimitedInformation, false, (uint)ordinary.ProcessId);
        using var own = PlatformNative.OpenProcess(PlatformNative.ProcessQueryLimitedInformation, false, (uint)Environment.ProcessId);
        Assert.Equal(IntegrityLevel(own), IntegrityLevel(ordinaryHandle));
        Assert.True(IntegrityLevel(own) > 0x1000u);
    }

    [Fact]
    public async Task KillStopsTheChildAndReportsTheKilledExitCode()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        Assert.True(process.IsRunning);
        process.Kill();
        Assert.Equal(SandboxedProcess.KilledExitCode, await ExitCodeAsync(process));
        Assert.False(process.IsRunning);
        Assert.False(ProcessCatalog.IsRunning(process.Identity));
        // The streams end instead of failing.
        Assert.Equal(0, await process.StandardOutput.ReadAsync(new byte[16]).AsTask().WaitAsync(Limit));
        Assert.Equal(0, await process.StandardError!.ReadAsync(new byte[16]).AsTask().WaitAsync(Limit));
        Assert.False(process.TryWriteStandardInput("late\n"u8));
        process.Kill(); // harmless when repeated
        Assert.Equal(SandboxedProcess.KilledExitCode, await process.Exited);
    }

    [Fact]
    public async Task DisposeKillsTheChildAndTheExitIsStillReported()
    {
        using var folder = new TempDirectory();
        var process = StartNode(folder, StayAlive);
        Task<int> pendingRead;
        try
        {
            Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
            pendingRead = process.StandardOutput.ReadAsync(new byte[16]).AsTask(); // waiting when Dispose arrives
        }
        catch
        {
            process.Dispose();
            throw;
        }
        process.Dispose();
        Assert.Equal(SandboxedProcess.KilledExitCode, await process.Exited.WaitAsync(Limit));
        Assert.Equal(0, await pendingRead.WaitAsync(Limit));
        Assert.False(process.IsRunning);
        Assert.False(ProcessCatalog.IsRunning(process.Identity));
        // Everything is safe to call afterwards.
        process.Kill();
        process.Dispose();
        process.CloseStandardInput();
        Assert.False(process.TryWriteStandardInput("x"u8));
        Assert.Equal(0, await process.StandardOutput.ReadAsync(new byte[16]).AsTask().WaitAsync(Limit));
    }

    [Fact]
    public async Task ClosingTheJobHandleAloneKillsTheChild()
    {
        // This is what happens when Vault itself ends, cleanly or not: Windows closes the handle.
        using var folder = new TempDirectory();
        var process = StartNode(folder, StayAlive);
        SafeHandle Field(string name) => (SafeHandle)typeof(SandboxedProcess).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(process)!;
        try
        {
            Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
            Field("job").Dispose(); // nothing else: no Kill, no Dispose
            _ = await ExitCodeAsync(process);
            Assert.False(process.IsRunning);
            Assert.False(ProcessCatalog.IsRunning(process.Identity));
            Assert.Equal(0, await process.StandardOutput.ReadAsync(new byte[16]).AsTask().WaitAsync(Limit));
        }
        finally
        {
            // The object's own Dispose would use the job handle this test closed behind its back,
            // so its remaining parts are released one by one. (Closing the job is harmless twice.)
            Field("job").Dispose();
            Field("process").Dispose();
            process.StandardInput.Dispose();
            process.StandardOutput.Dispose();
            process.StandardError!.Dispose();
        }
    }

    [Fact]
    public async Task ChildThatExitsByItselfReportsItsOwnExitCode()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, "process.exitCode = 37;");
        Assert.Equal(37, await ExitCodeAsync(process));
        process.Kill();
        Assert.Equal(37, await process.Exited); // a later Kill does not rewrite history
        Assert.False(process.IsRunning);
    }

    [Fact]
    public async Task LargeOutputOnBothStreamsAtOnceDoesNotDeadlock()
    {
        using var folder = new TempDirectory();
        const int megabytes = 12;
        const string script = """
            const total = Number(process.argv[2]) * 1024 * 1024, chunk = 256 * 1024;
            const write = (stream, byte) => new Promise(resolve => {
              let sent = 0;
              const pump = () => {
                while (sent < total) {
                  const size = Math.min(chunk, total - sent);
                  sent += size;
                  if (!stream.write(Buffer.alloc(size, byte + (sent / chunk) % 20))) { stream.once('drain', pump); return; }
                }
                resolve();
              };
              pump();
            });
            Promise.all([write(process.stdout, 65), write(process.stderr, 97)]).then(() => { process.exitCode = 0; });
            """;
        using var process = StartNode(folder, script, [megabytes.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var output = ReadToEndAsync(process.StandardOutput);
        var errors = ReadToEndAsync(process.StandardError!);
        Assert.Equal(0, await ExitCodeAsync(process));
        var stdout = await output;
        var stderr = await errors;
        Assert.Equal(megabytes * 1024 * 1024, stdout.Length);
        Assert.Equal(megabytes * 1024 * 1024, stderr.Length);
        Assert.All(stdout, value => Assert.InRange(value, (byte)65, (byte)85));
        Assert.All(stderr, value => Assert.InRange(value, (byte)97, (byte)117));
    }

    [Fact]
    public async Task UnreadStandardErrorCanBeDiscarded()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder,
            "process.stderr.write(Buffer.alloc(4 * 1024 * 1024, 120), () => process.stdout.write('done\\n'));", null,
            options => options with { DiscardStandardError = true });
        Assert.Null(process.StandardError);
        Assert.Equal("done", await ReadLineAsync(process.StandardOutput));
        Assert.Equal(0, await ExitCodeAsync(process));
    }

    [Fact]
    public async Task ChildSeesTheEndOfInputAfterEveryByteWritten()
    {
        using var folder = new TempDirectory();
        const string script = """
            const hash = require('node:crypto').createHash('sha256');
            let length = 0;
            process.stdin.on('data', chunk => { length += chunk.length; hash.update(chunk); });
            process.stdin.on('end', () => process.stdout.write(JSON.stringify({ length, hash: hash.digest('hex') })));
            """;
        using var process = StartNode(folder, script);
        var data = RandomNumberGenerator.GetBytes(700_000); // many times the pipe's buffer
        var output = ReadTextToEndAsync(process.StandardOutput);
        await process.StandardInput.WriteAsync(data).AsTask().WaitAsync(Limit);
        process.CloseStandardInput(); // immediately: bytes still in the pipe must not be lost
        Assert.Equal(0, await ExitCodeAsync(process));
        using var json = JsonDocument.Parse(await output);
        Assert.Equal(data.Length, json.RootElement.GetProperty("length").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), json.RootElement.GetProperty("hash").GetString());
    }

    [Fact]
    public async Task ReplyArrivesWhileTheChildKeepsItsInputOpen()
    {
        // The Swift test of the same name: a read must return what is there, not wait to fill its buffer.
        using var folder = new TempDirectory();
        using var process = StartNode(folder, "process.stdin.once('data', () => process.stdout.write('ready\\n')); setInterval(() => {}, 1000);");
        Assert.True(process.TryWriteStandardInput("{\"operation\":\"fixture\"}\n"u8));
        var buffer = new byte[4096];
        var read = await process.StandardOutput.ReadAsync(buffer).AsTask().WaitAsync(Limit);
        Assert.Equal("ready\n", Encoding.UTF8.GetString(buffer, 0, read));
        Assert.True(process.IsRunning);
    }

    [Fact]
    public async Task TryWriteNeverWaitsForAChildThatDoesNotRead()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive); // never touches its standard input
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        Assert.True(process.TryWriteStandardInput([]));
        var message = new byte[40_000];
        Array.Fill(message, (byte)'x');
        Assert.True(process.TryWriteStandardInput(message)); // fits in the 65536-byte pipe
        Assert.False(process.TryWriteStandardInput(message)); // does not fit any more: refused, not waited for
        Assert.False(process.TryWriteStandardInput(message));
        Assert.True(process.IsRunning);
        process.CloseStandardInput();
        Assert.False(process.TryWriteStandardInput("x"u8));
        await Assert.ThrowsAnyAsync<Exception>(async () => await process.StandardInput.WriteAsync(new byte[1]));
    }

    [Fact]
    public async Task TryWriteDeliversLinesToAChildThatReads()
    {
        using var folder = new TempDirectory();
        const string script = """
            const lines = require('node:readline').createInterface({ input: process.stdin });
            lines.on('line', line => process.stdout.write('echo:' + line + '\n'));
            lines.on('close', () => process.stdout.write('closed\n'));
            """;
        using var process = StartNode(folder, script);
        for (var i = 0; i < 200; i++)
        {
            var line = "line " + i + " " + new string('p', 500);
            Assert.True(process.TryWriteStandardInput(Encoding.UTF8.GetBytes(line + "\n")));
            Assert.Equal("echo:" + line, await ReadLineAsync(process.StandardOutput));
        }
        process.CloseStandardInput();
        Assert.Equal("closed", await ReadLineAsync(process.StandardOutput));
        Assert.Equal(0, await ExitCodeAsync(process));
        Assert.False(process.TryWriteStandardInput("x"u8));
    }

    [Fact]
    public async Task WritingToAChildThatHasExitedFailsInsteadOfHanging()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, "");
        Assert.Equal(0, await ExitCodeAsync(process));
        Assert.Null(await ReadLineAsync(process.StandardOutput));
        Assert.False(process.TryWriteStandardInput("anyone there\n"u8));
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            // The first write may still land in the pipe's buffer; a broken pipe shows at the latest on a later one.
            for (var i = 0; i < 64; i++) await process.StandardInput.WriteAsync(new byte[65536]).AsTask().WaitAsync(Limit);
        });
    }

    [Fact]
    public async Task UserInterfaceRestrictionCutsTheChildOffFromTheClipboard()
    {
        Assert.True(PlatformNative.IsProcessInJob(PlatformNative.GetCurrentProcess(), 0, out var testRunnerInJob));
        using var folder = new TempDirectory();
        // Opening the clipboard for reading changes nothing in it. A window handle of another
        // program is refused inside a restricted job too.
        const string script = """
            Add-Type -Namespace Probe -Name Native -MemberDefinition '
              [DllImport("user32.dll")] public static extern bool OpenClipboard(IntPtr owner);
              [DllImport("user32.dll")] public static extern IntPtr GetClipboardData(uint format);
              [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);
              [DllImport("user32.dll")] public static extern bool CloseClipboard();
              [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
              [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);'
            $opened = [Probe.Native]::OpenClipboard([IntPtr]::Zero)
            $hasText = $opened -and [Probe.Native]::IsClipboardFormatAvailable(13)
            $data = if ($hasText) { [Probe.Native]::GetClipboardData(13) } else { [IntPtr]::Zero }
            if ($opened) { [void][Probe.Native]::CloseClipboard() }
            $shell = [Probe.Native]::GetShellWindow()
            $usable = ($shell -ne [IntPtr]::Zero) -and [Probe.Native]::IsWindow($shell)
            "RESULT hasText=$hasText read=$($data -ne [IntPtr]::Zero) shell=$usable"
            """;
        if (testRunnerInJob != 0)
        {
            // Windows cannot apply the restriction below another job. The contract then is: say so.
            var refused = Assert.Throws<PlatformException>(() => StartPowerShell(folder, script, null,
                options => options with { UserInterface = UserInterfaceRestriction.Required }));
            Assert.Equal(PlatformNative.ErrorNotSupported, refused.NativeErrorCode);
            using var unrestricted = StartPowerShell(folder, script, null, options => options with { UserInterface = UserInterfaceRestriction.WhenAvailable });
            Assert.False(unrestricted.UserInterfaceRestricted);
            _ = await ReadUntilAsync(unrestricted.StandardOutput, "RESULT ");
            return;
        }

        using var free = StartPowerShell(folder, script);
        Assert.False(free.UserInterfaceRestricted);
        var freeErrors = ReadTextToEndAsync(free.StandardError!);
        var open = await ReadUntilAsync(free.StandardOutput, "RESULT ");

        using var confined = StartPowerShell(folder, script, null, options => options with { UserInterface = UserInterfaceRestriction.Required });
        Assert.True(confined.UserInterfaceRestricted);
        var blocked = await ReadUntilAsync(confined.StandardOutput, "RESULT ");

        // Other programs' windows are out of reach inside the restricted job, and within it only.
        // (Comparable only when the desktop shell is running, as it is in any normal session.)
        if (open.Contains("shell=True", StringComparison.Ordinal)) Assert.Contains("shell=False", blocked, StringComparison.Ordinal);
        // The clipboard can only be compared when it holds text right now; never is anything read from it here.
        if (open.Contains("hasText=True", StringComparison.Ordinal))
        {
            Assert.Contains("read=True", open, StringComparison.Ordinal);
            Assert.Contains("read=False", blocked, StringComparison.Ordinal);
        }
        _ = await ExitCodeAsync(free);
        _ = await freeErrors;
    }

    [Fact]
    public void DefaultOptionsAreTheStrictestOnes()
    {
        var options = new SandboxedProcessOptions { Executable = Node, WorkingDirectory = Path.GetTempPath(), Environment = new Dictionary<string, string>() };
        Assert.True(options.LowIntegrity);
        Assert.True(options.RestrictedToken);
        Assert.True(options.SingleProcess);
        Assert.Equal(UserInterfaceRestriction.WhenAvailable, options.UserInterface);
        Assert.False(options.DiscardStandardError);
        Assert.Empty(options.Arguments);
    }

    [Fact]
    public void BadInputIsRejectedBeforeAnythingStarts()
    {
        var good = new SandboxedProcessOptions { Executable = Node, WorkingDirectory = Path.GetTempPath(), Environment = SystemEnvironment() };
        Assert.Throws<ArgumentNullException>(() => SandboxedProcess.Start(null!));
        Assert.Throws<ArgumentException>(() => SandboxedProcess.Start(good with { Executable = "node.exe" }));
        Assert.Throws<ArgumentException>(() => SandboxedProcess.Start(good with { WorkingDirectory = "relative" }));
        Assert.Throws<ArgumentException>(() => SandboxedProcess.Start(good with { Arguments = ["nul\0"] }));
        Assert.Throws<ArgumentException>(() => SandboxedProcess.Start(good with { Environment = new Dictionary<string, string> { ["A=B"] = "x" } }));

        var missing = Assert.Throws<PlatformException>(() => SandboxedProcess.Start(good with { Executable = Path.Combine(Path.GetTempPath(), "vault-no-such-program.exe") }));
        Assert.True(missing.IsNotFound);
        Assert.Equal("CreateProcessAsUser", missing.Operation);
        var noFolder = Assert.Throws<PlatformException>(() => SandboxedProcess.Start(good with
        {
            WorkingDirectory = Path.Combine(Path.GetTempPath(), "vault-no-such-folder-" + Guid.NewGuid().ToString("N")),
            LowIntegrity = false,
            RestrictedToken = false,
        }));
        Assert.Equal("CreateProcess", noFolder.Operation);
    }

    [Fact]
    public void NativeStructuresHaveTheSizesWindowsExpects()
    {
        Assert.Equal(8, IntPtr.Size); // x64 and arm64 share these layouts
        Assert.Equal(144, Marshal.SizeOf<PlatformNative.JobObjectExtendedLimitInformationData>());
        Assert.Equal(104, Marshal.SizeOf<PlatformNative.StartupInfo>());
        Assert.Equal(112, Marshal.SizeOf<PlatformNative.StartupInfoEx>());
        Assert.Equal(24, Marshal.SizeOf<PlatformNative.ProcessInformation>());
        Assert.Equal(568, Marshal.SizeOf<PlatformNative.ProcessEntry32>());
        Assert.Equal(48, Marshal.SizeOf<PlatformNative.ProcessBasicInformation>());
        Assert.Equal(80, Marshal.SizeOf<PlatformNative.Credential>());
        Assert.Equal(36, Marshal.SizeOf<PlatformNative.FileAttributeDataRaw>());
        Assert.Equal(52, Marshal.SizeOf<PlatformNative.ByHandleFileInformation>());
        Assert.Equal(24, Marshal.SizeOf<PlatformNative.SecurityAttributes>());
    }

    /// <summary>The last sub-authority of the integrity SID of a process's token: 0x1000 low, 0x2000 medium, 0x3000 high.</summary>
    private static unsafe uint IntegrityLevel(SafeHandle process)
    {
        Assert.True(PlatformNative.OpenProcessToken(process, PlatformNative.TokenQuery, out var token));
        using (token)
        {
            var buffer = stackalloc byte[128];
            Assert.True(PlatformNative.GetTokenInformation(token, PlatformNative.TokenIntegrityLevel, buffer, 128, out _));
            var sid = (byte*)((PlatformNative.SidAndAttributes*)buffer)->Sid;
            var count = sid[1];
            return *(uint*)(sid + 8 + 4 * (count - 1));
        }
    }
}

/// <summary>Handle counts are a property of the whole test process, so these run alone.</summary>
[Collection(PlatformSerialCollection.Name)]
public sealed class PlatformHandleLeakTests
{
    private static int Handles()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.HandleCount;
    }

    [Fact]
    public async Task StartingAndDisposingChildrenLeaksNoHandle()
    {
        using var folder = new TempDirectory();
        async Task RunOnce()
        {
            using var process = StartNode(folder, "process.stdout.write('x');");
            _ = await ReadToEndAsync(process.StandardOutput);
            _ = await ExitCodeAsync(process);
        }
        for (var i = 0; i < 3; i++) await RunOnce(); // let the thread pool and the pipes' machinery settle
        var before = Handles();
        const int rounds = 25;
        for (var i = 0; i < rounds; i++) await RunOnce();
        var after = Handles();
        // Each child involves a dozen handles. One leaked per child would show as 25 or more.
        Assert.True(after - before < rounds, "Handles grew from " + before + " to " + after);
    }

    [Fact]
    public async Task KilledChildrenLeakNoHandle()
    {
        using var folder = new TempDirectory();
        async Task RunOnce()
        {
            var process = StartNode(folder, "process.stdout.write('ready\\n'); setInterval(() => {}, 1000);");
            try { Assert.Equal("ready", await ReadLineAsync(process.StandardOutput)); }
            finally { process.Dispose(); }
            _ = await process.Exited.WaitAsync(Limit);
        }
        for (var i = 0; i < 3; i++) await RunOnce();
        var before = Handles();
        const int rounds = 25;
        for (var i = 0; i < rounds; i++) await RunOnce();
        var after = Handles();
        Assert.True(after - before < rounds, "Handles grew from " + before + " to " + after);
    }

    [Fact]
    public void FailedStartsLeakNoHandle()
    {
        var options = new SandboxedProcessOptions
        {
            Executable = Path.Combine(Path.GetTempPath(), "vault-no-such-program.exe"),
            WorkingDirectory = Path.GetTempPath(),
            Environment = SystemEnvironment(),
        };
        void FailOnce()
        {
            // Fails at the last step, after the pipes, the job and the token exist.
            Assert.Throws<PlatformException>(() => SandboxedProcess.Start(options));
            Assert.Throws<PlatformException>(() => SandboxedProcess.Start(options with { LowIntegrity = false, RestrictedToken = false, DiscardStandardError = true }));
            Assert.Throws<PlatformException>(() => SandboxedProcess.Start(options with { LowIntegrity = false }));
            Assert.Throws<PlatformException>(() => DetachedProcess.Launch(options.Executable, [], options.Environment));
        }
        for (var i = 0; i < 5; i++) FailOnce();
        var before = Handles();
        const int rounds = 100;
        for (var i = 0; i < rounds; i++) FailOnce();
        var after = Handles();
        Assert.True(after - before < rounds / 4, "Handles grew from " + before + " to " + after);
    }
}
