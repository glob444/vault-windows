using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// The native messaging host itself: the real VaultBrowserBridge.exe, started the way Chrome starts it (by a
/// process that carries <c>--user-data-dir</c>, directly or through cmd.exe), with crafted bytes on its standard
/// input, against a real BrowserNativeServer. Whatever goes wrong, Chrome must get the same single frame, exit
/// code 0, and not one byte more on any stream.
/// </summary>
[Collection(BrowsingProcessCollection.Name)]
public sealed class BrowsingBridgeTests : IAsyncLifetime
{
    private const string Origin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";
    private const string Token = "bridge-test-token-0123456789";
    private static readonly byte[] Refusal = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Unlock Vault and reopen this account’s browser from Vault to connect.\"}");
    private static readonly byte[] Context = "{\"action\":\"context\"}"u8.ToArray();

    private readonly TempDirectory folder = new();
    private readonly BrowsingTestSupport.RegistryRoot registry = new();
    private readonly BrowserNativeServer server = new();
    private readonly List<byte[]> envelopes = [];
    private byte[] answer = "{\"ok\":true}"u8.ToArray();
    private string pipe = "";
    private string profile = "";

    public async Task InitializeAsync()
    {
        pipe = await server.StartAsync();
        server.Handler = (request, _) =>
        {
            lock (envelopes) envelopes.Add(request);
            return Task.FromResult(answer);
        };
        if (BrowsingTestSupport.Bridge is not null) profile = NewProfile("Profile");
    }

    public Task DisposeAsync()
    {
        server.Stop();
        registry.Dispose();
        folder.Dispose();
        return Task.CompletedTask;
    }

    private int Calls
    {
        get { lock (envelopes) return envelopes.Count; }
    }

    /// <summary>A profile folder bound to this test's pipe, as Vault binds one before it starts the browser.</summary>
    private string NewProfile(string name, string? origin = null, string? socketPath = null)
    {
        var created = Directory.CreateDirectory(folder.File(name)).FullName;
        BrowserNativeInstallation.Install(created, BrowsingTestSupport.Bridge!,
            new BrowserNativeConfiguration { SocketPath = socketPath ?? pipe, Token = Token, ExtensionOrigin = origin ?? Origin },
            folder.File("Vault Data"), folder.Path, registry.Key, BrowserNativeInstallation.RegistryBases);
        return created;
    }

    /// <summary>Replaces what the configuration file says. The file itself, its owner and its access list stay.</summary>
    private static void Rewrite(string ofProfile, byte[] content)
    {
        var path = BrowserNativeInstallation.ConfigurationPath(ofProfile);
        File.WriteAllBytes(path, content);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(path));
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(path));
    }

    private static byte[] Binding(string? socketPath, object? token, string? origin)
    {
        var json = new JsonObject();
        if (socketPath is not null) json["socketPath"] = socketPath;
        if (token is not null) json["token"] = token is string text ? text : JsonValue.Create((int)token);
        if (origin is not null) json["extensionOrigin"] = origin;
        return VaultJson.Serialize(json);
    }

    private sealed record Outcome(int ExitCode, byte[] Output, string Error);

    /// <summary>
    /// Runs the bridge once below a stand-in for Chrome and returns everything it produced.
    /// <paramref name="switches"/> is the stand-in's "Chrome" command line; by default it names <paramref name="ofProfile"/>.
    /// </summary>
    private async Task<Outcome> RunAsync(byte[] input, string? arguments = null, bool shell = true, string? ofProfile = null, IReadOnlyList<string>? switches = null,
        bool hold = false, string? interpreter = null, string? comSpec = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var (inputFile, outputFile, errorFile) = (folder.File("input-" + id), folder.File("output-" + id), folder.File("error-" + id));
        await File.WriteAllBytesAsync(inputFile, input);
        Dictionary<string, string> environment = new()
        {
            ["VAULT_STANDIN_BRIDGE"] = BrowsingTestSupport.Bridge!,
            ["VAULT_STANDIN_SHELL"] = shell ? "1" : "0",
            ["VAULT_STANDIN_INPUT"] = inputFile,
            ["VAULT_STANDIN_HOLD"] = hold ? "1" : "0",
            ["VAULT_STANDIN_OUTPUT"] = outputFile,
            ["VAULT_STANDIN_ERROR"] = errorFile,
        };
        // What Chrome passes: the calling extension's origin, then the window the call came from.
        arguments ??= Origin + "/ --parent-window=0";
        if (arguments.Length > 0) environment["VAULT_STANDIN_ARGUMENTS"] = arguments;
        if (interpreter is not null) environment["VAULT_STANDIN_INTERPRETER"] = interpreter;
        // What Chrome's own environment says the command interpreter is; the host inherits it.
        environment["ComSpec"] = comSpec ?? BrowsingTestSupport.Cmd;
        await using var standIn = await BrowsingStandIn.StartAsync(folder, BrowsingStandIn.HostStarterScript, ofProfile ?? profile, environment, switches);
        var exit = await standIn.ReadNumberAsync("EXIT");
        return new Outcome(exit, await File.ReadAllBytesAsync(outputFile), await File.ReadAllTextAsync(errorFile));
    }

    /// <summary>The one thing Chrome is told when anything at all is wrong: no reason, no secret, nothing else.</summary>
    private static void AssertRefused(Outcome outcome, string what)
    {
        Assert.True(outcome.ExitCode == 0, what + ": exit code " + outcome.ExitCode);
        Assert.True(outcome.Output.AsSpan().SequenceEqual(BrowserNativeFrame.Encode(Refusal)), what + ": " + Encoding.UTF8.GetString(outcome.Output));
        Assert.True(outcome.Error.Length == 0, what + ": " + outcome.Error);
    }

    private static void AssertRelayed(Outcome outcome, byte[] expected, string what)
    {
        Assert.True(outcome.ExitCode == 0, what + ": exit code " + outcome.ExitCode);
        Assert.True(outcome.Output.AsSpan().SequenceEqual(BrowserNativeFrame.Encode(expected)), what + ": " + Encoding.UTF8.GetString(outcome.Output));
        Assert.True(outcome.Error.Length == 0, what + ": " + outcome.Error);
    }

    private async Task AssertAllRefusedAsync(IEnumerable<(string What, Func<Task<Outcome>> Run)> cases)
    {
        var before = Calls;
        var outcomes = await Task.WhenAll(cases.Select(async one => (one.What, Outcome: await one.Run())));
        foreach (var (what, outcome) in outcomes) AssertRefused(outcome, what);
        Assert.Equal(before, Calls);
    }

    [BrowsingBridgeFact]
    public async Task TestRelaysOneRequestWithTheProfilesTokenAndGivesBackExactlyTheAnswer()
    {
        var request = Encoding.UTF8.GetBytes("{\"action\":\"login\",\r\n \"page\":\"https://store.steampowered.com/login/?a=1&b=é\",\"nested\":{\"n\":[1,2.5,true,null]}}");
        foreach (var shell in new[] { true, false })
        {
            lock (envelopes) envelopes.Clear();
            // Bytes a text-mode stream would change: line ends, the end-of-file mark, zero, a byte-order mark, invalid UTF-8.
            answer = [0x0D, 0x0A, 0x0A, 0x0D, 0x1A, 0x00, 0xEF, 0xBB, 0xBF, 0xFF, 0xFE, .. Encoding.UTF8.GetBytes("{\"ok\":true,\"password\":\"p\\u00e4ss\"}")];
            AssertRelayed(await RunAsync(BrowserNativeFrame.Encode(request), shell: shell), answer, "shell " + shell);
            byte[] envelope;
            lock (envelopes) envelope = Assert.Single(envelopes);
            var sent = VaultJson.ParseObject(envelope);
            Assert.NotNull(sent);
            Assert.Equal(["request", "token"], sent.Select(pair => pair.Key).Order(StringComparer.Ordinal));
            Assert.Equal(Token, SteamJSONBridge.AsString(sent["token"]));
            Assert.True(JsonNode.DeepEquals(VaultJson.Parse(request), sent["request"]), Encoding.UTF8.GetString(envelope));
        }

        // The largest answer there is passes whole.
        answer = new byte[BrowserNativeFrame.MaximumBytes];
        Random.Shared.NextBytes(answer);
        AssertRelayed(await RunAsync(BrowserNativeFrame.Encode(Context)), answer, "largest answer");
        // Every action of the extension, and nothing after the first frame is read.
        answer = "{\"ok\":true}"u8.ToArray();
        string[] actions =
        [
            "context", "overlayPoll", "overlayResult", "captureReceipts", "login", "guardCode", "prepareLogin", "autoLogin",
            "prepareSignup", "signupContext", "signupCapture", "signupComplete",
        ];
        lock (envelopes) envelopes.Clear();
        var outcomes = await Task.WhenAll(actions.Select(action =>
            RunAsync([.. BrowserNativeFrame.Encode(Encoding.UTF8.GetBytes("{\"action\":\"" + action + "\"}")), .. BrowserNativeFrame.Encode("{\"action\":\"other\"}"u8)])));
        foreach (var outcome in outcomes) AssertRelayed(outcome, answer, "action");
        lock (envelopes)
        {
            Assert.Equal(actions.Order(StringComparer.Ordinal),
                envelopes.Select(envelope => SteamJSONBridge.AsString(VaultJson.ParseObject(envelope)!["request"]!["action"])).Order(StringComparer.Ordinal));
        }
        // The bridge left nothing behind next to the configuration.
        Assert.Equal(new[] { "binding.json" }, Directory.GetFileSystemEntries(Path.Combine(profile, "NativeMessagingHosts")).Select(entry => Path.GetFileName(entry)!).ToArray());
    }

    [BrowsingBridgeFact]
    public async Task TestRefusesEveryCallerButTheBoundExtension()
    {
        var frame = BrowserNativeFrame.Encode(Context);
        await AssertAllRefusedAsync(
        [
            ("no argument", () => RunAsync(frame, arguments: "")),
            ("no argument, started directly", () => RunAsync(frame, arguments: "", shell: false)),
            ("another extension", () => RunAsync(frame, arguments: "chrome-extension://" + new string('b', 32) + "/ --parent-window=0")),
            ("no slash", () => RunAsync(frame, arguments: Origin)),
            ("a path", () => RunAsync(frame, arguments: Origin + "/x")),
            ("upper case", () => RunAsync(frame, arguments: Origin.ToUpperInvariant() + "/")),
            ("the origin second", () => RunAsync(frame, arguments: "--parent-window=0 " + Origin + "/")),
            ("a web page", () => RunAsync(frame, arguments: "https://store.steampowered.com/")),
        ]);
    }

    [BrowsingBridgeFact]
    public async Task TestRefusesRequestsThatAreNotOneAllowedActionInOneSmallObject()
    {
        static byte[] Padded(int size)
        {
            var text = "{\"action\":\"context\",\"pad\":\"\"}";
            return Encoding.UTF8.GetBytes(text.Insert(text.Length - 2, new string('a', size - text.Length)));
        }
        Assert.Equal(8192, Padded(8192).Length);
        var before = Calls;
        AssertRelayed(await RunAsync(BrowserNativeFrame.Encode(Padded(8192))), answer, "8192 bytes");
        Assert.Equal(before + 1, Calls);

        await AssertAllRefusedAsync(new (string What, byte[] Message)[]
        {
            ("8193 bytes", Padded(8193)),
            ("the largest frame", Padded(BrowserNativeFrame.MaximumBytes)),
            ("unknown action", "{\"action\":\"exportVault\"}"u8.ToArray()),
            ("action in another case", "{\"action\":\"Context\"}"u8.ToArray()),
            ("action with a space", "{\"action\":\"context \"}"u8.ToArray()),
            ("no action", "{\"request\":{\"action\":\"context\"}}"u8.ToArray()),
            ("action is a number", "{\"action\":1}"u8.ToArray()),
            ("action is a list", "{\"action\":[\"context\"]}"u8.ToArray()),
            ("action is null", "{\"action\":null}"u8.ToArray()),
            ("a list", "[{\"action\":\"context\"}]"u8.ToArray()),
            ("a string", "\"context\""u8.ToArray()),
            ("not JSON", "action=context"u8.ToArray()),
            ("cut JSON", "{\"action\":\"context\""u8.ToArray()),
            ("two values", "{\"action\":\"context\"}{}"u8.ToArray()),
            ("invalid UTF-8", [.. "{\"action\":\"context\",\"x\":\""u8, 0xFF, .. "\"}"u8]),
        }.Select(one => (one.What, (Func<Task<Outcome>>)(() => RunAsync(BrowserNativeFrame.Encode(one.Message))))));
    }

    [BrowsingBridgeFact]
    public async Task TestRefusesInputThatIsNotOneWholeFrame()
    {
        var frame = BrowserNativeFrame.Encode(Context);
        await AssertAllRefusedAsync(new (string What, byte[] Input)[]
        {
            ("nothing: Chrome closed the input at once", []),
            ("half a length", [20, 0]),
            ("length zero", [0, 0, 0, 0]),
            ("length 65537", [1, 0, 1, 0]),
            ("length 4 GB", [255, 255, 255, 255]),
            ("negative length", [0, 0, 0, 128]),
            ("length in the other byte order", [0, 0, 0, 20, .. Context]),
            ("cut message", frame[..^1]),
            ("a byte-order mark first", [0xEF, 0xBB, 0xBF, .. frame]),
            ("text", "{\"action\":\"context\"}\r\n"u8.ToArray()),
        }.Select(one => (one.What, (Func<Task<Outcome>>)(() => RunAsync(one.Input)))));
    }

    [BrowsingBridgeFact]
    public async Task TestRefusesAConfigurationItCannotTrust()
    {
        var frame = BrowserNativeFrame.Encode(Context);
        var valid = Binding(pipe, Token, Origin);

        // Size: under 4096 bytes, as on the Mac.
        var sized = NewProfile("Sized");
        Rewrite(sized, [.. valid, .. Enumerable.Repeat((byte)' ', 4095 - valid.Length)]);
        AssertRelayed(await RunAsync(frame, ofProfile: sized), answer, "4095 bytes");
        Rewrite(sized, [.. valid, .. Enumerable.Repeat((byte)' ', 4096 - valid.Length)]);

        // Access: nobody but the user. One more reader is one too many.
        var shared = NewProfile("Shared");
        AssertRelayed(await RunAsync(frame, ofProfile: shared), answer, "before sharing");
        var binding = new FileInfo(BrowserNativeInstallation.ConfigurationPath(shared));
        var security = binding.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
        binding.SetAccessControl(security);
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(binding.FullName));

        // Links: neither the profile nor the folder in it may lead somewhere else, even to a good configuration.
        var real = NewProfile("Real");
        AssertRelayed(await RunAsync(frame, ofProfile: real), answer, "the real profile");
        var linkedProfile = folder.File("Linked Profile");
        using var profileLink = await BrowsingTestSupport.CreateJunctionAsync(linkedProfile, real);
        var linkedFolder = Directory.CreateDirectory(folder.File("Linked Folder")).FullName;
        using var folderLink = await BrowsingTestSupport.CreateJunctionAsync(Path.Combine(linkedFolder, "NativeMessagingHosts"), Path.Combine(real, "NativeMessagingHosts"));
        Assert.True(File.Exists(BrowserNativeInstallation.ConfigurationPath(linkedProfile)));
        Assert.True(File.Exists(BrowserNativeInstallation.ConfigurationPath(linkedFolder)));

        // Not a file, or not there.
        var folderInstead = NewProfile("Folder Instead");
        File.Delete(BrowserNativeInstallation.ConfigurationPath(folderInstead));
        _ = Directory.CreateDirectory(BrowserNativeInstallation.ConfigurationPath(folderInstead));
        var missing = NewProfile("Missing");
        File.Delete(BrowserNativeInstallation.ConfigurationPath(missing));
        var never = Directory.CreateDirectory(folder.File("Never Bound")).FullName;

        // Content: three strings, an extension's origin, and Vault's own kind of pipe.
        var other = "chrome-extension://" + new string('c', 32);
        (string What, byte[] Content, string Argument)[] contents =
        [
            ("empty", [], Origin + "/"),
            ("not JSON", "socketPath=x"u8.ToArray(), Origin + "/"),
            ("a list", [.. "["u8, .. valid, .. "]"u8], Origin + "/"),
            ("no token", Binding(pipe, null, Origin), Origin + "/"),
            ("token is a number", Binding(pipe, 7, Origin), Origin + "/"),
            ("no pipe", Binding(null, Token, Origin), Origin + "/"),
            ("no origin", Binding(pipe, Token, null), Origin + "/"),
            ("origin of another extension", Binding(pipe, Token, other), Origin + "/"),
            ("origin in upper case", Binding(pipe, Token, Origin.ToUpperInvariant()), Origin.ToUpperInvariant() + "/"),
            ("origin too short", Binding(pipe, Token, Origin[..^1]), Origin[..^1] + "/"),
            ("origin with a letter after p", Binding(pipe, Token, Origin[..^1] + "q"), Origin[..^1] + "q/"),
            ("origin with a line end", Binding(pipe, Token, Origin + "\n"), Origin + "/"),
            ("a web origin", Binding(pipe, Token, "https://store.steampowered.com"), "https://store.steampowered.com/"),
            ("a pipe with another name", Binding(@"\\.\pipe\other-" + pipe[^32..], Token, Origin), Origin + "/"),
            ("a pipe on another computer", Binding(@"\\server\pipe\" + pipe[BrowserNativeFrame.PipePrefix.Length..], Token, Origin), Origin + "/"),
            ("a pipe name in upper case", Binding(BrowserNativeFrame.PipePrefix + pipe[BrowserNativeFrame.PipePrefix.Length..].ToUpperInvariant(), Token, Origin), Origin + "/"),
            ("a pipe name with more behind it", Binding(pipe + @"\x", Token, Origin), Origin + "/"),
            ("a pipe name with a line end", Binding(pipe + "\n", Token, Origin), Origin + "/"),
            ("a file", Binding(folder.File("bridge.sock"), Token, Origin), Origin + "/"),
        ];
        List<(string What, Func<Task<Outcome>> Run)> cases =
        [
            ("4096 bytes", () => RunAsync(frame, ofProfile: sized)),
            ("readable by others", () => RunAsync(frame, ofProfile: shared)),
            ("profile is a link", () => RunAsync(frame, ofProfile: linkedProfile)),
            ("folder is a link", () => RunAsync(frame, ofProfile: linkedFolder)),
            ("a folder instead of the file", () => RunAsync(frame, ofProfile: folderInstead)),
            ("file missing", () => RunAsync(frame, ofProfile: missing)),
            ("never bound", () => RunAsync(frame, ofProfile: never)),
        ];
        foreach (var (what, content, argument) in contents)
        {
            var changed = NewProfile("Content " + cases.Count);
            Rewrite(changed, content);
            cases.Add((what, () => RunAsync(frame, arguments: argument, ofProfile: changed)));
        }
        await AssertAllRefusedAsync(cases);
    }

    [BrowsingBridgeFact]
    public async Task TestFindsItsProfileOnlyOnTheCommandLineOfTheBrowserThatStartedIt()
    {
        var frame = BrowserNativeFrame.Encode(Context);
        // A second profile, bound to a pipe nobody listens on: reading the wrong one shows.
        var decoy = NewProfile("Decoy", socketPath: @"\\.\pipe\vault-native-" + new string('0', 32));
        var flag = "--user-data-dir=";

        var before = Calls;
        // The path as somebody else might write it.
        AssertRelayed(await RunAsync(frame, switches: [flag + profile.ToUpperInvariant() + @"\"]), answer, "upper case and a trailing separator");
        AssertRelayed(await RunAsync(frame, switches: [flag + profile.Replace('\\', '/')]), answer, "forward slashes");
        // Given twice, Chrome uses the last; so does the bridge.
        AssertRelayed(await RunAsync(frame, switches: ["--no-first-run", flag + decoy, "--lang=de", flag + profile]), answer, "the last of two");
        AssertRelayed(await RunAsync(frame, shell: false, switches: [flag + decoy, flag + profile]), answer, "the last of two, started directly");
        // Chrome starts a host through the program %ComSpec% names. A copy of cmd.exe under another name stands
        // for a user's own command interpreter.
        var interpreter = folder.File("other-shell.exe");
        File.Copy(BrowsingTestSupport.Cmd, interpreter);
        AssertRelayed(await RunAsync(frame, interpreter: interpreter, comSpec: interpreter), answer, "another interpreter, named by ComSpec");
        AssertRelayed(await RunAsync(frame, interpreter: interpreter, comSpec: "\"" + interpreter.ToUpperInvariant() + "\""), answer, "the same, quoted and in upper case");
        AssertRelayed(await RunAsync(frame, comSpec: interpreter), answer, "cmd.exe although ComSpec names another");
        Assert.Equal(before + 7, Calls);

        await AssertAllRefusedAsync(
        [
            ("a parent that is neither a browser nor the interpreter ComSpec names", () => RunAsync(frame, interpreter: interpreter)),
            ("the last of two is the decoy", () => RunAsync(frame, switches: [flag + profile, flag + decoy])),
            ("no profile switch", () => RunAsync(frame, switches: ["--no-first-run"])),
            ("an empty profile switch", () => RunAsync(frame, switches: [flag])),
            ("the switch without a value", () => RunAsync(frame, switches: ["--user-data-dir", profile])),
            ("a relative profile", () => RunAsync(frame, switches: [flag + Path.GetFileName(profile)])),
            ("behind the end of the switches", () => RunAsync(frame, switches: ["--", flag + profile])),
            ("a helper process of Chrome", () => RunAsync(frame, switches: ["--type=renderer", flag + profile])),
            ("a helper process of Chrome, type last", () => RunAsync(frame, switches: [flag + profile, "--type=utility"])),
            ("a helper process of Chrome, started directly", () => RunAsync(frame, shell: false, switches: ["--type=gpu-process", flag + profile])),
        ]);

        // Started by something that is no browser at all: this test.
        using var process = Process.Start(new ProcessStartInfo(BrowsingTestSupport.Bridge!)
        {
            ArgumentList = { Origin + "/", flag + profile },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["DOTNET_ROOT"] = BrowsingTestSupport.DotnetRoot },
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = new MemoryStream();
        var copying = process.StandardOutput.BaseStream.CopyToAsync(output);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(frame);
            process.StandardInput.Close();
        }
        catch (IOException) { }
        await process.WaitForExitAsync().WaitAsync(BrowsingTestSupport.Limit);
        await copying.WaitAsync(BrowsingTestSupport.Limit);
        AssertRefused(new Outcome(process.ExitCode, output.ToArray(), await errors), "started by the test");
        Assert.Equal(before + 7, Calls);
    }

    [BrowsingBridgeFact]
    public async Task TestGivesTheSameAnswerWhenVaultIsLockedAndVaultsOwnWhenItHasNoHandler()
    {
        var frame = BrowserNativeFrame.Encode(Context);
        // Unlocked but nothing set up to answer: Vault's own refusal comes through as it is.
        server.Handler = null;
        AssertRelayed(await RunAsync(frame), "{\"ok\":false}"u8.ToArray(), "no handler");
        // An answer Vault cannot frame: the connection just closes.
        server.Handler = (_, _) => Task.FromResult<byte[]>([]);
        AssertRefused(await RunAsync(frame), "an empty answer");
        // Locked: the pipe is gone, and the bridge says so at once instead of waiting for it.
        server.Stop();
        var asked = Stopwatch.StartNew();
        AssertRefused(await RunAsync(frame), "locked");
        Assert.True(asked.Elapsed < TimeSpan.FromSeconds(6), "A locked Vault was only noticed after " + asked.Elapsed);
    }

    [BrowsingBridgeFact]
    public async Task TestGivesUpAfterEightSecondsWithoutAWord()
    {
        // Chrome keeps the input open and never finishes its message.
        var asked = Stopwatch.StartNew();
        var outcome = await RunAsync([20, 0], shell: false, hold: true);
        Assert.Equal(142, outcome.ExitCode);
        Assert.Empty(outcome.Output);
        Assert.Equal("", outcome.Error);
        Assert.True(asked.Elapsed >= TimeSpan.FromSeconds(7.5), "Gave up after " + asked.Elapsed);
        Assert.Equal(0, Calls);
    }
}
