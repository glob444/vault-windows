using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>What the browser tests share: the native message round trip and reading its JSON answer as Swift's <c>as?</c> does.</summary>
internal static class BrowserTestSupport
{
    /// <summary>A path no test machine has: the service finds "a Chrome" without looking at the PC it runs on.</summary>
    internal const string AbsentChrome = @"C:\vault-test-no-such-folder\Google\Chrome for Testing\chrome.exe";

    /// <summary>
    /// A model as the Swift fixtures make it: a saved store in a new folder, the accounts folder next to it.
    /// The browser service never looks for the Chrome of this PC. <paramref name="key"/> is the test's own
    /// copy of the key, which stays usable after the model has locked.
    /// </summary>
    internal static VaultModel Model(TempDirectory root, VaultDocument document, out SymmetricKey key)
    {
        var store = new VaultStore(root.Path);
        var modelKey = SymmetricKey.Generate();
        key = new SymmetricKey(modelKey.Span);
        store.Save(document, modelKey);
        var model = new VaultModel(store, modelKey, document, Path.Combine(root.Path, "inbox"), pasteboard: new Vault.App.Platform.MemoryPasteboard());
        model.Browser.LocateChrome = () => AbsentChrome;
        return model;
    }

    /// <summary>Swift's <c>send</c>: one request through the service's native message handler.</summary>
    internal static async Task<JsonObject> Send(VaultModel model, string token, JsonObject request)
    {
        var data = VaultJson.Serialize(new JsonObject { ["token"] = token, ["request"] = request.DeepClone() });
        return VaultJson.ParseObject(await model.Browser.HandleNativeMessageAsync(data))!;
    }

    /// <summary><c>object[key] as? String</c>.</summary>
    internal static string? Text(this JsonObject source, string key) =>
        source[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary><c>object[key] as? Bool</c>.</summary>
    internal static bool? Flag(this JsonObject source, string key) =>
        source[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    /// <summary><c>dictionary.merging(changes) { _, new in new }</c>.</summary>
    internal static JsonObject Merging(this JsonObject source, JsonObject changes)
    {
        var merged = (JsonObject)source.DeepClone();
        foreach (var (key, value) in changes) merged[key] = value?.DeepClone();
        return merged;
    }

    /// <summary>
    /// A key under HKCU\Software\Vault Tests that stands in for the user's registry root, as in Vault.Core.Tests.
    /// Deleted with everything in it on disposal.
    /// </summary>
    internal sealed class RegistryRoot : IDisposable
    {
        private const string Parent = @"Software\Vault Tests";
        private readonly string name = "app-browser-" + Guid.NewGuid().ToString("N");

        public RegistryRoot() => Key = Registry.CurrentUser.CreateSubKey(Parent + @"\" + name, writable: true);

        public RegistryKey Key { get; }

        public void Dispose()
        {
            Key.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(Parent + @"\" + name, throwOnMissingSubKey: false);
            // The parent goes too once the last test's key is gone. Another test may be adding one right now: then it stays.
            try
            {
                using var parent = Registry.CurrentUser.OpenSubKey(Parent);
                if (parent is { SubKeyCount: 0, ValueCount: 0 }) Registry.CurrentUser.DeleteSubKey(Parent, throwOnMissingSubKey: false);
            }
            catch (InvalidOperationException)
            {
                // Another test added its key between the look and the delete.
            }
        }
    }
}

/// <summary>A model whose browser service starts nothing and registers under a registry key of the test.</summary>
internal sealed class BrowserFixture : IDisposable
{
    internal const string SteamID = "76561198000000001";

    private readonly TempDirectory root = new();
    private readonly SymmetricKey key;
    private readonly BrowserTestSupport.RegistryRoot registry = new();

    public BrowserFixture(string product = AccountBrowserService.ChromeForTesting, bool steamID = true)
    {
        var first = new Account
        {
            DisplayName = "First", Login = "fixture_first", Password = "fixture-first-password", SteamID = steamID ? SteamID : null,
        };
        var second = new Account { DisplayName = "Second", Login = "fixture_second", Password = "fixture-second-password", SteamID = "76561198000000002" };
        Model = BrowserTestSupport.Model(root, new VaultDocument { Accounts = [first, second] }, out key);
        Chrome = Path.Combine(root.Path, "chrome-app", "chrome.exe");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Chrome)!);
        File.WriteAllBytes(Chrome, [0x4D, 0x5A]);
        Bridge = Path.Combine(root.Path, "VaultBrowserBridge.exe");
        File.WriteAllBytes(Bridge, [0x4D, 0x5A]);
        Browser.LocateChrome = () => Chrome;
        Browser.ProductName = _ => product;
        Browser.ResourcesFolder = Path.Combine(RepoPaths.Root, "Resources");
        Browser.BridgeExecutable = Bridge;
        Browser.NativeHostRegistry = registry.Key;
        Browser.Processes = () => Running;
        Browser.Launch = (executable, arguments, environment) =>
        {
            Launches.Add((executable, arguments, environment));
            return 4242;
        };
        Browser.RequestExit = (profile, executable, _) =>
        {
            ExitRequests.Add((profile, executable));
            return Task.FromResult(Leaves);
        };
        Browser.CloseBrowser = (profile, executable, _) =>
        {
            CloseRequests.Add((profile, executable));
            return Closing?.Task ?? Task.FromResult(Closed);
        };
        Browser.MakeRelay = _ => throw new InvalidOperationException("No test of this class routes a browser through a proxy.");
        Browser.OpenFolder = folder =>
        {
            OpenedFolders.Add(folder);
            return Task.FromResult(true);
        };
    }

    public VaultModel Model { get; }

    public AccountBrowserService Browser => Model.Browser;

    public Account First => Model.Accounts[0];

    public string Root => root.Path;

    public string Chrome { get; }

    public string Bridge { get; }

    public string Profile => AccountBrowser.ProfileDirectory(Browser.ProfileRoot, First.Id);

    public List<(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)> Launches { get; } = [];

    public List<BrowserProcessInfo> Running { get; } = [];

    public List<(string Profile, string Executable)> ExitRequests { get; } = [];

    public bool Leaves { get; set; } = true;

    public List<(string Profile, string Executable)> CloseRequests { get; } = [];

    public int Closed { get; set; } = 1;

    public TaskCompletionSource<int>? Closing { get; set; }

    public List<string> OpenedFolders { get; } = [];

    /// <summary>The page Chrome was started with: always the last argument.</summary>
    public Uri LaunchPage => new(Launches[^1].Arguments[^1]);

    /// <summary>The fragment of that page exactly as it is on the command line, without the #.</summary>
    public string LaunchFragment => Launches[^1].Arguments[^1][(Launches[^1].Arguments[^1].IndexOf('#', StringComparison.Ordinal) + 1)..];

    /// <summary>What the launch page hands the extension: the JSON in its fragment.</summary>
    public JsonObject Payload => VaultJson.ParseObject(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(LaunchFragment)))!;

    /// <summary>The token the bridge of this profile would send: the binding Vault wrote into the profile.</summary>
    public string NativeToken =>
        VaultJson.Decode<BrowserNativeConfiguration>(File.ReadAllBytes(BrowserNativeInstallation.ConfigurationPath(Profile))).Token;

    public Task<JsonObject> Send(string token, JsonObject request) => BrowserTestSupport.Send(Model, token, request);

    public Task<JsonObject> Context(string token) => Send(token, new JsonObject { ["action"] = "context" });

    /// <summary>A request to the capture endpoint, built from a launch payload as the extension builds it.</summary>
    public (int Status, JsonObject Body) ReportReady(JsonObject payload)
    {
        var body = new JsonObject
        {
            ["token"] = payload["token"]!.DeepClone(), ["accountID"] = payload["accountID"]!.DeepClone(),
            ["accountName"] = payload["accountName"]!.DeepClone(), ["steamid64"] = payload["steamid64"]!.DeepClone(),
            ["observedSteamid64"] = payload["steamid64"]!.DeepClone(), ["targetUrl"] = payload["targetUrl"]!.DeepClone(),
            ["pageUrl"] = BrowserAction.ApiKey.Url().OriginalString, ["detail"] = "apiKey", ["status"] = "ready",
        };
        var response = Browser.HandleCapture(new BrowserHTTPRequest("POST", "/api/browser/capture/status",
            new Dictionary<string, string> { ["origin"] = "chrome-extension://" + Browser.ExtensionID, ["content-type"] = "application/json" },
            VaultJson.Serialize(body)));
        return (response.Status, VaultJson.ParseObject(response.Body) ?? []);
    }

    /// <summary>One "context" request through the private pipe, as the bridge sends it. False when the pipe is gone or says no.</summary>
    public async Task<bool> AskThroughPipe(string pipe, string token)
    {
        var request = VaultJson.Serialize(new JsonObject { ["token"] = token, ["request"] = new JsonObject { ["action"] = "context" } });
        try
        {
            var response = await Task.Run(() =>
            {
                using var connection = BrowserNativeFrame.Connect(pipe);
                connection.Write(BrowserNativeFrame.Encode(request));
                return BrowserNativeFrame.Read(connection);
            }).WaitAsync(TimeSpan.FromSeconds(20));
            return VaultJson.ParseObject(response)?.Flag("ok") == true;
        }
        catch (Exception error) when (error is IOException or AssistError)
        {
            return false;
        }
    }

    public void Dispose()
    {
        Model.Browser.Lock();
        Model.Dispose();
        key.Dispose();
        registry.Dispose();
        root.Dispose();
    }
}
