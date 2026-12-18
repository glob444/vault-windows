using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BrowserTests.swift.
//
// The two tests that start a stand-in browser use Windows PowerShell where Swift uses /bin/sh, and a hidden
// window where Swift relies on SIGINT: a window is how a Windows program is asked to leave.
[Collection(BrowsingProcessCollection.Name)]
public sealed class BrowserTests
{
    private readonly string extensionID = new('a', 32);
    private readonly Guid id = Guid.NewGuid();
    private static string Page => BrowserAction.Login.Url().OriginalString;

    private AssistBinding Binding(string? page = null, Guid? accountID = null, string name = "account_one", string steamID = "76561198000000001") =>
        new(accountID ?? id, name, steamID, page ?? Page);

    [Fact]
    public void TestOneTimeAndEveryBindingBurnsOnFailure()
    {
        var origin = "chrome-extension://" + extensionID;
        (AssistBinding Wrong, AssistPurpose Purpose, string Origin, string? Observed)[] cases =
        [
            (Binding(name: "account_two"), AssistPurpose.Login, origin, null),
            (Binding(accountID: Guid.NewGuid()), AssistPurpose.Login, origin, null),
            (Binding(steamID: "76561198000000002"), AssistPurpose.Login, origin, null),
            (Binding(page: Page + "?other=page"), AssistPurpose.Login, origin, null),
            (Binding(), AssistPurpose.GuardCode, origin, null),
            (Binding(), AssistPurpose.Login, "chrome-extension://" + new string('b', 32), null),
            (Binding(), AssistPurpose.Login, "https://steamcommunity.com", null),
            (Binding(), AssistPurpose.Login, origin, "76561198000000002"),
        ];
        foreach (var (wrong, purpose, suppliedOrigin, observed) in cases)
        {
            var burning = new LoginAssistTokens(extensionID);
            var burned = burning.Issue(Binding(), AssistPurpose.Login);
            _ = Assert.Throws<AssistError>(() => burning.Consume(burned, wrong, purpose, suppliedOrigin, observed));
            _ = Assert.Throws<AssistError>(() => burning.Consume(burned, Binding(), AssistPurpose.Login, origin));
            Assert.Equal(0, burning.ActiveCount);
        }
        var store = new LoginAssistTokens(extensionID);
        var token = store.Issue(Binding(), AssistPurpose.Login);
        Assert.Equal(Binding(), store.Consume(token, Binding(), AssistPurpose.Login, origin).Binding);
        _ = Assert.Throws<AssistError>(() => store.Consume(token, Binding(), AssistPurpose.Login, origin));
    }

    [Fact]
    public void TestExpiryAndRevokeAndPageBindingDoesNotExtendLaunch()
    {
        double time = 100;
        var store = new LoginAssistTokens(extensionID, ttl: 60, now: () => time);
        var inventory = BrowserAction.Inventory.Url().OriginalString;
        var token = store.Issue(Binding(page: inventory), AssistPurpose.Bind);
        time = 150;
        var grant = store.Consume(token, Binding(page: inventory), AssistPurpose.Bind, store.ExtensionOrigin);
        var fill = store.Issue(Binding(), AssistPurpose.Login, expiresAt: grant.ExpiresAt);
        time = 160;
        _ = Assert.Throws<AssistError>(() => store.Consume(fill, Binding(), AssistPurpose.Login, store.ExtensionOrigin));
        var a = store.Issue(Binding(), AssistPurpose.Login);
        var other = Binding(accountID: Guid.NewGuid());
        var b = store.Issue(other, AssistPurpose.Login);
        store.Revoke(id);
        _ = Assert.Throws<AssistError>(() => store.Consume(a, Binding(), AssistPurpose.Login, store.ExtensionOrigin));
        _ = store.Consume(b, other, AssistPurpose.Login, store.ExtensionOrigin);
        var c = store.Issue(Binding(), AssistPurpose.GuardCode);
        store.RevokeAll();
        _ = Assert.Throws<AssistError>(() => store.Consume(c, Binding(), AssistPurpose.GuardCode, store.ExtensionOrigin));
    }

    [Fact]
    public void TestPageAndNamePolicy()
    {
        foreach (var bad in new[]
                 {
                     "https://steamcommunity.com.evil.test/login/", "https://help.steamcommunity.com/login/", "http://steamcommunity.com/login/",
                     "https://steamcommunity.com:444/login/", "https://x@steamcommunity.com/login/", "https://steamcommunity.com/login/#x",
                     "https://steamcommunity.com/my/",
                 })
        {
            Assert.False(BrowserPagePolicy.IsLoginPage(bad), bad);
        }
        Assert.True(BrowserPagePolicy.IsLoginPage("https://store.steampowered.com/login/?redir=account"));
        Assert.True(BrowserPagePolicy.ValidAccountName("_account"));
        foreach (var bad in new[] { "../account", "a/b", "a b", "a\n", "" }) Assert.False(BrowserPagePolicy.ValidAccountName(bad));
        var store = new LoginAssistTokens(extensionID);
        _ = Assert.Throws<AssistError>(() => store.Issue(Binding(page: BrowserAction.Inventory.Url().OriginalString), AssistPurpose.Login));
    }

    [Fact]
    public void TestProfileArgumentsAndExactProcessSelection()
    {
        const string root = @"C:\tmp\Profiles with spaces";
        var profile = AccountBrowser.ProfileDirectory(root, id);
        Assert.Equal(AccountBrowser.ProfileDirectory(root, id), profile);
        Assert.NotEqual(AccountBrowser.ProfileDirectory(root, Guid.NewGuid()), profile);
        const string chrome = @"C:\Program Files\Google\Chrome for Testing\chrome.exe";
        var args = AccountBrowser.Arguments(profile, @"C:\tmp\Extension folder", BrowserAction.Inventory.Url());
        Assert.Contains($"--user-data-dir={profile}", args);
        Assert.Contains(@"--load-extension=C:\tmp\Extension folder", args);
        Assert.DoesNotContain("--new-window", args); // Links should reuse the account's Chrome window
        Assert.DoesNotContain(AccountBrowser.BrandFlag, args);
        Assert.Contains(AccountBrowser.RestoreFlag, args); // Tabs and session cookies come back after Vault closes the browser
        var featureSwitches = args.Where(argument => argument.StartsWith("--disable-features=", StringComparison.Ordinal)).ToList();
        _ = Assert.Single(featureSwitches); // Chrome reads only one --disable-features switch
        // Chrome 158 deletes the cookies older Chrome saved unless this feature is off
        Assert.Contains(AccountBrowser.CookieKeyFeature, featureSwitches[0]["--disable-features=".Length..].Split(','));
        const string brand = @"C:\tmp\Brand folder";
        var branded = AccountBrowser.Arguments(profile, @"C:\tmp\Extension folder", BrowserAction.Inventory.Url(), brandExtension: brand);
        Assert.Contains(@"--load-extension=C:\tmp\Extension folder,C:\tmp\Brand folder", branded);
        Assert.Contains(@"--disable-extensions-except=C:\tmp\Extension folder,C:\tmp\Brand folder", branded);
        Assert.Contains(AccountBrowser.BrandFlag, branded);
        // A browser opened before the brand was added reopens once to pick it up.
        Assert.False(AccountBrowser.MatchesNetwork(args, branded));
        Assert.True(AccountBrowser.MatchesNetwork(branded, branded));
        // Without Vault's own extension loading, nothing is loaded at all.
        Assert.DoesNotContain(AccountBrowser.Arguments(profile, null, BrowserAction.Inventory.Url(), brandExtension: brand),
            argument => argument.Contains("Brand folder", StringComparison.Ordinal) || argument == AccountBrowser.BrandFlag);
        Assert.Equal(BrowserAction.Inventory.Url().OriginalString, args[^1]);
        var process = new BrowserProcessInfo(10, 1, new[] { chrome }.Concat(args).ToValueList());
        var child = new BrowserProcessInfo(11, 10, new[] { "chrome-helper" }.ToValueList());
        var grandchild = new BrowserProcessInfo(12, 11, new[] { "renderer" }.ToValueList());
        var other = new BrowserProcessInfo(20, 1, new[] { chrome, $"--user-data-dir={profile}-other" }.ToValueList());
        var unrelated = new BrowserProcessInfo(30, 1, new[] { @"C:\Windows\System32\where.exe", $"--user-data-dir={profile}" }.ToValueList());
        Assert.Equal(new HashSet<int> { 10, 11, 12 },
            AccountBrowser.ProfileProcesses([other, child, grandchild, process, unrelated], profile, chrome).Select(found => found.Pid).ToHashSet());
    }

    [Fact]
    public async Task TestDetachedLaunchAndCloseOnlyMatchingProfile()
    {
        var executable = BrowsingTestSupport.PowerShell;
        using var folder = new TempDirectory();
        var profile = folder.File("vault-process-test-" + Guid.NewGuid().UuidString());
        var other = profile + "-other";
        // "leave": a browser that goes when it is asked, as /bin/sh goes on SIGINT.
        Dictionary<string, string> mode = new() { ["VAULT_STANDIN_MODE"] = "leave" };
        await using var first = await BrowsingStandIn.StartAsync(folder, BrowsingStandIn.BrowserScript, profile, mode);
        await using var second = await BrowsingStandIn.StartAsync(folder, BrowsingStandIn.BrowserScript, other, mode);
        // Each stand-in reports when its helper runs; Swift looks at the process list until it shows two.
        _ = await first.ReadNumberAsync("READY");
        _ = await second.ReadNumberAsync("READY");
        var matched = AccountBrowser.ProfileProcesses(AccountBrowser.Processes(), profile, executable);
        Assert.Contains(matched, process => process.Pid == first.Pid);
        Assert.True(matched.Count >= 2);
        Assert.True(await AccountBrowser.CloseAsync(profile, executable) >= 1);
        await BrowsingTestSupport.AssertGoneAsync(matched);
        Assert.NotNull(AccountBrowser.ProcessArguments(second.Pid)); // Another account's browser must stay alive
    }

    [Fact]
    public async Task TestCloseStillClosesABrowserThatIgnoresTheRequest()
    {
        // Swift asserts closeSignal == SIGINT here: "Chrome 158 saves no tabs when closed with SIGTERM". What
        // stands for it on Windows is the end-of-session request, and the wait that lets Chrome save its tabs first.
        Assert.True(AccountBrowser.SessionSaveMilliseconds > 2500, "Chrome writes its tabs to disk 2.5 seconds after a change");
        var executable = BrowsingTestSupport.PowerShell;
        using var folder = new TempDirectory();
        var profile = folder.File("vault-process-test-" + Guid.NewGuid().UuidString());
        // Stands in for a browser that does not leave when asked, with one helper.
        await using var stuck = await BrowsingStandIn.StartAsync(folder, BrowsingStandIn.BrowserScript, profile,
            new Dictionary<string, string> { ["VAULT_STANDIN_MODE"] = "stuck" });
        _ = await stuck.ReadNumberAsync("READY");
        var matched = AccountBrowser.ProfileProcesses(AccountBrowser.Processes(), profile, executable);
        Assert.True(matched.Count >= 2);
        Assert.True(await AccountBrowser.CloseAsync(profile, executable, grace: 0.3) >= 2);
        await BrowsingTestSupport.AssertGoneAsync(matched);
        Assert.Null(AccountBrowser.ProcessArguments(stuck.Pid)); // The browser is stopped after the wait
        foreach (var process in matched)
        {
            // No helper is left behind
            Assert.False(AccountBrowser.ProcessArguments(process.Pid) is { } arguments && arguments.SequenceEqual(process.Arguments));
        }
    }

    [Fact]
    public void TestHTTPFramingAndLimits()
    {
        const string request = "POST /api/browser/assist/login HTTP/1.1\r\nHost: 127.0.0.1:1234\r\nContent-Length: 2\r\nContent-Type: application/json\r\n\r\n{}";
        var bytes = Encoding.UTF8.GetBytes(request);
        Assert.Null(BrowserHTTPParser.Parse(bytes.AsSpan(0, bytes.Length - 1)));
        Assert.Equal("{}"u8.ToArray(), BrowserHTTPParser.Parse(bytes)?.Body);
        foreach (var raw in new[]
                 {
                     request + "x",
                     request.Replace("Content-Length: 2", "Content-Length: 2\r\ncontent-length: 2", StringComparison.Ordinal),
                     request.Replace("Content-Length: 2", "Transfer-Encoding: chunked", StringComparison.Ordinal),
                     request.Replace("Content-Length: 2", "Content-Length: 99999", StringComparison.Ordinal),
                     request.Replace("Host: ", " Host: ", StringComparison.Ordinal),
                 })
        {
            _ = Assert.Throws<BrowserHTTPError>(() => BrowserHTTPParser.Parse(Encoding.UTF8.GetBytes(raw)));
        }
        _ = Assert.Throws<BrowserHTTPError>(() => BrowserHTTPParser.Parse(Enumerable.Repeat((byte)65, 25_000).ToArray()));
    }

    [Fact]
    public async Task TestLoopbackServerHostValidationAndRestart()
    {
        var server = new BrowserHTTPServer { Handler = _ => BrowserHTTPResponse.Json(new JsonObject { ["ok"] = true }) };
        var first = await server.StartAsync();
        try
        {
            // No system proxy between the test and the loopback listener.
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            var address = new Uri("http://127.0.0.1:" + first.ToString(CultureInfo.InvariantCulture) + "/test");
            using var hostile = new HttpRequestMessage(HttpMethod.Get, address);
            hostile.Headers.Host = "evil.test";
            using var denied = await client.SendAsync(hostile);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var honest = new HttpRequestMessage(HttpMethod.Get, address);
            honest.Headers.Host = "127.0.0.1:" + first.ToString(CultureInfo.InvariantCulture);
            using var allowed = await client.SendAsync(honest);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal("no-store", allowed.Headers.CacheControl?.ToString());
            server.Stop();
            Assert.Null(server.Port);
            _ = await server.StartAsync();
        }
        finally { server.Stop(); }
    }
}
