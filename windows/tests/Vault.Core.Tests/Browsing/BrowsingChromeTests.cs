using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Vault.Core.Tests;

/// <summary>
/// The pinned Chrome for Testing, started, found and closed by AccountBrowser exactly as the app does it, on a
/// profile folder of the test's own. The site is Vault's own local server class with a page that sets a session
/// cookie, which is how a Steam sign-in is kept: the tests show that Vault's way of closing a browser keeps it.
/// </summary>
[Collection(BrowsingProcessCollection.Name)]
public sealed class BrowsingChromeTests : IAsyncLifetime
{
    private const string CookieName = "vault_session";

    private readonly TempDirectory folder = new();
    private readonly BrowserHTTPServer server = new();
    private readonly List<(string Path, string Cookie)> requests = [];
    private readonly Dictionary<string, string> languages = new(StringComparer.Ordinal);
    private readonly string cookieValue = Guid.NewGuid().ToString("N");
    private TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string profile = "";
    private ushort port;

    public async Task InitializeAsync()
    {
        profile = folder.File("Account Profile");
        AccountBrowser.CreateProfile(profile, folder.Path);
        port = await server.StartAsync();
        server.Handler = request =>
        {
            var cookie = request.Headers.TryGetValue("cookie", out var sent) ? sent : "";
            TaskCompletionSource waiting;
            lock (requests)
            {
                languages[request.Path] = request.Headers.TryGetValue("accept-language", out var language) ? language : "";
                requests.Add((request.Path, cookie));
                waiting = arrived;
                arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _ = waiting.TrySetResult();
            if (!request.Path.StartsWith("/tab/", StringComparison.Ordinal)) return new BrowserHTTPResponse(404);
            Dictionary<string, string> headers = new() { ["Content-Type"] = "text/html; charset=utf-8" };
            // A cookie without an end date: gone when the browser forgets its session. Set once, so a browser
            // that lost it shows by asking without it.
            if (!cookie.Contains(CookieName + "=", StringComparison.Ordinal)) headers["Set-Cookie"] = CookieName + "=" + cookieValue + "; Path=/; HttpOnly";
            return new BrowserHTTPResponse(200, headers, Encoding.UTF8.GetBytes("<!doctype html><title>" + request.Path + "</title><p>" + request.Path));
        };
    }

    public async Task DisposeAsync()
    {
        server.Stop();
        // Whatever a failed test left running goes now, and the test says so.
        var left = BrowsingTestSupport.Chrome is { } chrome ? AccountBrowser.ProfileProcesses(AccountBrowser.Processes(), profile, chrome) : [];
        foreach (var process in left.Reverse()) _ = ProcessControl.Terminate(process.Identity);
        await BrowsingTestSupport.AssertGoneAsync(left);
        folder.Dispose();
    }

    private Uri Tab(string name) => new("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/tab/" + name);

    /// <summary>Starts Chrome as the app does. The window is kept off the screen of whoever runs the tests.</summary>
    private int Open(string tab, string? inProfile = null, BrowserLocale? locale = null)
    {
        var arguments = AccountBrowser.Arguments(inProfile ?? profile, null, Tab(tab), locale: locale);
        return AccountBrowser.Launch(BrowsingTestSupport.Chrome!, [.. arguments.Take(arguments.Count - 1), "--window-position=-3000,-3000", arguments[arguments.Count - 1]],
            locale?.Environment);
    }

    private int Count
    {
        get { lock (requests) return requests.Count; }
    }

    /// <summary>The cookies of the first request for <paramref name="tab"/> at or after position <paramref name="from"/>, waiting for it.</summary>
    private async Task<string> RequestedAsync(string tab, int from = 0)
    {
        var limit = Stopwatch.StartNew();
        while (true)
        {
            Task next;
            lock (requests)
            {
                foreach (var (path, cookie) in requests.Skip(from))
                {
                    if (path == "/tab/" + tab) return cookie;
                }
                next = arrived.Task;
            }
            var remaining = BrowsingTestSupport.Limit - limit.Elapsed;
            Assert.True(remaining > TimeSpan.Zero, "Chrome never asked for /tab/" + tab + ". It asked for: " + string.Join(", ", Seen(from)));
            try { await next.WaitAsync(remaining); }
            catch (TimeoutException) { }
        }
    }

    private List<string> Seen(int from)
    {
        lock (requests) return [.. requests.Skip(from).Select(request => request.Path + (request.Cookie.Length > 0 ? " (cookie)" : " (no cookie)"))];
    }

    private IReadOnlyList<BrowserProcessInfo> Running(string? ofProfile = null) =>
        AccountBrowser.ProfileProcesses(AccountBrowser.Processes(), ofProfile ?? profile, BrowsingTestSupport.Chrome!);

    private string Kept => CookieName + "=" + cookieValue;

    [BrowsingChromeFact]
    public async Task TestRealChromeIsFoundClosedByVaultAndComesBackWithItsTabsAndSessionCookie()
    {
        var chrome = BrowsingTestSupport.Chrome!;
        var pid = Open("one");
        Assert.Equal("", await RequestedAsync("one"));

        // Found: one browser process, the one Vault started, and its helpers below it.
        var all = AccountBrowser.Processes();
        var found = AccountBrowser.ProfileProcesses(all, profile, chrome);
        var root = Assert.Single(found, process => AccountBrowser.IsBrowser(process, profile, chrome));
        Assert.Equal(pid, root.Pid);
        Assert.Equal(root, AccountBrowser.ProcessInfo(pid));
        Assert.True(AccountBrowser.SamePath(chrome, root.ExecutablePath!), root.ExecutablePath);
        Assert.True(AccountBrowser.SamePath(profile, AccountBrowser.UserDataDirectory(root.Arguments)!));
        var helpers = found.Where(process => process.Pid != pid).ToList();
        Assert.NotEmpty(helpers);
        // On Windows the helpers are chrome.exe too; what tells them from the browser is their --type switch.
        Assert.All(helpers, helper => Assert.Contains(helper.Arguments, argument => argument.StartsWith("--type=", StringComparison.Ordinal)));
        Assert.Contains(helpers, helper => AccountBrowser.UserDataDirectory(helper.Arguments) is { } named && AccountBrowser.SamePath(named, profile));
        // The same folder and program, written another way.
        var pids = found.Select(process => process.Pid).Order().ToList();
        Assert.Equal(pids, AccountBrowser.ProfileProcesses(all, profile.ToUpperInvariant() + @"\", chrome.ToLowerInvariant()).Select(process => process.Pid).Order().ToList());
        Assert.Equal(pids, AccountBrowser.ProfileProcesses(all, profile.Replace('\\', '/'), chrome.Replace('\\', '/')).Select(process => process.Pid).Order().ToList());
        // Not another profile, not a folder whose name only starts the same, not another program.
        Assert.Empty(AccountBrowser.ProfileProcesses(all, profile + " 2", chrome));
        Assert.Empty(AccountBrowser.ProfileProcesses(all, Path.GetDirectoryName(profile)!, chrome));
        Assert.Empty(AccountBrowser.ProfileProcesses(all, profile, BrowsingTestSupport.PowerShell));

        // A second start with the same profile becomes a tab of the running browser, session cookie included.
        var launcher = Open("two");
        Assert.Contains(Kept, await RequestedAsync("two"), StringComparison.Ordinal);
        if (AccountBrowser.ProcessInfo(launcher) is { } starting) await BrowsingTestSupport.AssertGoneAsync([starting]);
        Assert.Equal(pid, Assert.Single(Running(), process => AccountBrowser.IsBrowser(process, profile, chrome)).Pid);

        // Closed the way the app closes it, at once after the second tab opened. Nothing is stopped by force:
        // the browser leaves by itself and takes its helpers along.
        var closing = Stopwatch.StartNew();
        Assert.Equal(1, await AccountBrowser.CloseAsync(profile, chrome));
        Assert.True(closing.Elapsed >= TimeSpan.FromMilliseconds(AccountBrowser.SessionSaveMilliseconds), "Closed after " + closing.Elapsed);
        Assert.Empty(Running());

        // Back: the same session cookie, and both tabs.
        var mark = Count;
        var again = Open("three");
        Assert.Contains(Kept, await RequestedAsync("three", mark), StringComparison.Ordinal);
        Assert.Contains(Kept, await RequestedAsync("one", mark), StringComparison.Ordinal);
        Assert.Contains(Kept, await RequestedAsync("two", mark), StringComparison.Ordinal);
        Assert.Equal(again, Assert.Single(Running(), process => AccountBrowser.IsBrowser(process, profile, chrome)).Pid);

        // Asked to leave before a start with other switches: the same request, and nothing is stopped by force at all.
        Assert.True(await AccountBrowser.RequestExitAsync(profile, chrome));
        Assert.Empty(Running());
        Assert.True(await AccountBrowser.RequestExitAsync(profile, chrome)); // nothing runs: nothing to ask
        Assert.Equal(0, await AccountBrowser.CloseAsync(profile, chrome));

        mark = Count;
        _ = Open("four");
        Assert.Contains(Kept, await RequestedAsync("four", mark), StringComparison.Ordinal);
        foreach (var tab in new[] { "one", "two", "three" }) Assert.Contains(Kept, await RequestedAsync(tab, mark), StringComparison.Ordinal);
        Assert.True(await AccountBrowser.CloseAsync(profile, chrome) >= 1);
        Assert.Empty(Running());
        // The cookie was set once, in the very first answer.
        lock (requests) Assert.Equal("", Assert.Single(requests, request => !request.Cookie.Contains(Kept, StringComparison.Ordinal) && request.Path.StartsWith("/tab/", StringComparison.Ordinal)).Cookie);
    }

    [BrowsingChromeFact]
    public async Task TestSessionCookieAlsoSurvivesTheUserClosingTheWindow()
    {
        var chrome = BrowsingTestSupport.Chrome!;
        var pid = Open("mine");
        Assert.Equal("", await RequestedAsync("mine"));
        var found = Running();
        var root = Assert.Single(found, process => AccountBrowser.IsBrowser(process, profile, chrome));
        Assert.Equal(pid, root.Pid);

        // What the close button of the window sends. Vault has no part in this exit.
        Assert.True(ProcessControl.PostClose(root.Identity) >= 1);
        await BrowsingTestSupport.AssertGoneAsync(found);

        // AccountBrowser.KeepSessionSwitch is what makes Chrome on Windows keep the cookie here.
        Assert.Contains(AccountBrowser.KeepSessionSwitch, AccountBrowser.Arguments(profile, null, Tab("mine")));
        var mark = Count;
        _ = Open("later");
        Assert.Contains(Kept, await RequestedAsync("later", mark), StringComparison.Ordinal);
        Assert.Contains(Kept, await RequestedAsync("mine", mark), StringComparison.Ordinal);
        Assert.Equal(1, await AccountBrowser.CloseAsync(profile, chrome));
        Assert.Empty(Running());
    }

    [BrowsingChromeFact]
    public async Task TestLanguageOfTheProxysCountryReachesTheSiteAndChromeKeepsWhatVaultWrote()
    {
        var chrome = BrowsingTestSupport.Chrome!;
        var germany = BrowserLocale.Create("de", "Europe/Berlin")!;
        var france = BrowserLocale.Create("FR", "Europe/Paris")!;
        BrowserLocale.ApplyPreferences(profile, germany);
        var pid = Open("deutsch", locale: germany);
        Assert.Equal("", await RequestedAsync("deutsch"));
        // What the site is told: the country's language first, English as the fallback.
        lock (requests) Assert.Equal("de-DE,de;q=0.9,en-US;q=0.8,en;q=0.7", languages["/tab/deutsch"]);

        // The running browser shows which locale it was started with, so the app knows when to start it again.
        var root = Assert.Single(Running(), process => AccountBrowser.IsBrowser(process, profile, chrome));
        Assert.Equal(pid, root.Pid);
        Assert.Contains("--lang=de-DE", root.Arguments);
        Assert.Contains("--vault-locale=de-DE@Europe/Berlin", root.Arguments);
        Assert.True(AccountBrowser.MatchesNetwork(root.Arguments, AccountBrowser.Arguments(profile, null, Tab("other"), locale: germany)));
        Assert.False(AccountBrowser.MatchesNetwork(root.Arguments, AccountBrowser.Arguments(profile, null, Tab("other"), locale: france)));
        Assert.False(AccountBrowser.MatchesNetwork(root.Arguments, AccountBrowser.Arguments(profile, null, Tab("other"))));

        Assert.Equal(1, await AccountBrowser.CloseAsync(profile, chrome));
        Assert.Empty(Running());
        // Chrome wrote its settings on the way out and kept Vault's.
        var preferences = VaultJson.ParseObject(await File.ReadAllBytesAsync(Path.Combine(profile, "Default", "Preferences")));
        Assert.NotNull(preferences);
        Assert.Equal("de-DE,de,en-US,en", SteamJSONBridge.AsString(preferences["intl"]?["accept_languages"]));
        Assert.Equal("2", preferences["profile"]?["default_content_setting_values"]?["geolocation"]?.ToJsonString());

        // Another country next time: the same profile follows.
        BrowserLocale.ApplyPreferences(profile, france);
        var mark = Count;
        _ = Open("francais", locale: france);
        Assert.Contains(Kept, await RequestedAsync("francais", mark), StringComparison.Ordinal);
        lock (requests) Assert.Equal("fr-FR,fr;q=0.9,en-US;q=0.8,en;q=0.7", languages["/tab/francais"]);
        Assert.Equal(1, await AccountBrowser.CloseAsync(profile, chrome));
        Assert.Empty(Running());
    }

    [BrowsingChromeFact]
    public async Task TestTwoProfilesAreToldApartAndClosedOneByOne()
    {
        var chrome = BrowsingTestSupport.Chrome!;
        var second = folder.File("Account Profile 2");
        AccountBrowser.CreateProfile(second, folder.Path);
        try
        {
            var first = Open("first");
            var other = Open("second", second);
            Assert.Equal("", await RequestedAsync("first"));
            Assert.Equal("", await RequestedAsync("second"));
            var mine = Running();
            var theirs = Running(second);
            Assert.Equal(first, Assert.Single(mine, process => AccountBrowser.IsBrowser(process, profile, chrome)).Pid);
            Assert.Equal(other, Assert.Single(theirs, process => AccountBrowser.IsBrowser(process, second, chrome)).Pid);
            Assert.Empty(mine.Select(process => process.Pid).Intersect(theirs.Select(process => process.Pid)));

            // Closing one account's browser leaves the other one alone.
            Assert.Equal(1, await AccountBrowser.CloseAsync(profile, chrome));
            Assert.Empty(Running());
            Assert.Equal(theirs.Single(process => process.Pid == other), Assert.Single(Running(second), process => AccountBrowser.IsBrowser(process, second, chrome)));
            Assert.Equal(1, await AccountBrowser.CloseAsync(second, chrome));
            Assert.Empty(Running(second));
        }
        finally
        {
            var left = Running(second);
            foreach (var process in left.Reverse()) _ = ProcessControl.Terminate(process.Identity);
            await BrowsingTestSupport.AssertGoneAsync(left);
        }
    }
}
