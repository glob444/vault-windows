using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// What Swift has no test for because the Mac needs none, and what is different on Windows: finding Chrome,
/// starting it (the start itself is replaced, so no browser runs), the browser that has to leave before a
/// page opens with another route, closing, and the two security boundaries, Revoke and Lock, after a real open.
/// The servers are real: the private pipe and the listener on 127.0.0.1.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class AccountBrowserServiceTests
{
    private const string SteamID = BrowserFixture.SteamID;

    private static BrowserProcessInfo Process(BrowserFixture fixture, params string[] more) =>
        new(Pid: 4242, ParentPID: 1, new[] { fixture.Chrome, "--user-data-dir=" + fixture.Profile }.Concat(more).ToValueList());

    [Fact]
    public void ChromeIsLookedForInTheUsersChoiceThenVaultsOwnFolderThenTheStandardFolders()
    {
        var paths = AccountBrowserService.ChromeCandidates(@"D:\Tools\chrome.exe", @"C:\Data\Vault\Browser", @"C:\Program Files",
            @"C:\Program Files (x86)", @"C:\Users\me\AppData\Local");
        Assert.Equal(new[]
        {
            @"D:\Tools\chrome.exe",
            @"C:\Data\Vault\Browser\Chrome\chrome-win64\chrome.exe",
            @"C:\Program Files\Google\Chrome for Testing\chrome.exe",
            @"C:\Users\me\AppData\Local\Google\Chrome for Testing\chrome.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            @"C:\Users\me\AppData\Local\Google\Chrome\Application\chrome.exe",
        }, paths);
        // No choice yet, and a PC without the 32-bit program folder: neither leaves an entry behind.
        var fewer = AccountBrowserService.ChromeCandidates(null, @"C:\Data\Vault\Browser", @"C:\Program Files", "", @"C:\Users\me\AppData\Local");
        Assert.Equal(paths.Where(path => path != @"D:\Tools\chrome.exe" && !path.Contains("(x86)", StringComparison.Ordinal)), fewer);
        Assert.Equal(fewer, AccountBrowserService.ChromeCandidates("", @"C:\Data\Vault\Browser", @"C:\Program Files", "", @"C:\Users\me\AppData\Local"));
    }

    [Fact]
    public void AvailabilityTextNamesTheProductOrSaysThatChromeIsMissing() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        Assert.Equal("Available: Google Chrome for Testing.", fixture.Browser.AvailabilityText);
        fixture.Browser.ProductName = _ => AccountBrowserService.Chrome;
        Assert.Equal("Available: Google Chrome.", fixture.Browser.AvailabilityText);
        // A program without version information is named by its file.
        fixture.Browser.ProductName = _ => null;
        Assert.Equal("Available: chrome.exe.", fixture.Browser.AvailabilityText);
        fixture.Browser.LocateChrome = () => null;
        Assert.Equal("Missing: Chrome browser.", fixture.Browser.AvailabilityText);
        Assert.Null(fixture.Browser.ChromeExecutable);
        // The stand-in of this test is a file of two bytes: Windows reads no product name from it.
        Assert.Null(AccountBrowserService.ReadProductName(fixture.Chrome));
        Assert.Null(AccountBrowserService.ReadProductName(Path.Combine(fixture.Root, "no-such-program.exe")));
    });

    [Fact]
    public void ChoosingChromeAcceptsOnlyChromeAndChromeForTesting() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        var before = UserDefaults.Standard.String(AccountBrowserService.ExecutableKey);
        try
        {
            UserDefaults.Standard.RemoveObject(AccountBrowserService.ExecutableKey);
            OpenFileOptions? asked = null;
            IReadOnlyList<string> picked = [];
            fixture.Browser.OpenFiles = (_, options) =>
            {
                asked = options;
                return picked;
            };

            // The dialog was cancelled.
            fixture.Browser.ChooseChrome();
            Assert.Equal("Choose Chrome for Vault", asked?.Title);
            Assert.Equal("Chrome for Testing loads Vault’s password manager and saver automatically. Regular Chrome needs the extension installed manually in each account profile.", asked?.Message);
            Assert.Equal(new[] { FileType.Application }, asked?.Types);
            Assert.Equal(false, asked?.AllowsMultipleSelection);
            Assert.Null(UserDefaults.Standard.String(AccountBrowserService.ExecutableKey));

            // Another program is not taken.
            picked = [fixture.Chrome];
            fixture.Browser.ProductName = _ => "Microsoft Edge";
            fixture.Browser.ChooseChrome();
            Assert.Null(UserDefaults.Standard.String(AccountBrowserService.ExecutableKey));
            fixture.Browser.ProductName = _ => null;
            fixture.Browser.ChooseChrome();
            Assert.Null(UserDefaults.Standard.String(AccountBrowserService.ExecutableKey));

            // Nor a path that is no file, whatever it says it is.
            picked = [Path.Combine(fixture.Root, "gone", "chrome.exe")];
            fixture.Browser.ProductName = _ => AccountBrowserService.Chrome;
            fixture.Browser.ChooseChrome();
            Assert.Null(UserDefaults.Standard.String(AccountBrowserService.ExecutableKey));
            Assert.Null(fixture.Model.StatusMessage);

            picked = [fixture.Chrome];
            fixture.Browser.ChooseChrome();
            Assert.Equal(fixture.Chrome, UserDefaults.Standard.String(AccountBrowserService.ExecutableKey));
            Assert.Equal("Browser selected: Google Chrome", fixture.Model.StatusMessage);
            fixture.Browser.ProductName = _ => AccountBrowserService.ChromeForTesting;
            fixture.Browser.ChooseChrome();
            Assert.Equal("Browser selected: Google Chrome for Testing", fixture.Model.StatusMessage);
        }
        finally
        {
            if (before is null) UserDefaults.Standard.RemoveObject(AccountBrowserService.ExecutableKey);
            else UserDefaults.Standard.Set(before, AccountBrowserService.ExecutableKey);
        }
    });

    [Fact]
    public void OpeningAPageStartsChromeForTestingWithBothExtensionsAndAOneTimeLaunchPage() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture();
        var id = fixture.First.Id;
        await fixture.Browser.OpenAsync(id, BrowserAction.Inventory);
        Assert.Null(fixture.Model.ErrorMessage);
        var launch = Assert.Single(fixture.Launches);
        Assert.Equal(fixture.Chrome, launch.Executable);
        Assert.Empty(launch.Environment);
        var support = fixture.Model.BrowserDirectory;
        var extension = Path.Combine(support, "LoginAssist");
        var brand = Path.Combine(support, "BrowserBrand");
        Assert.Equal(AccountBrowser.Arguments(fixture.Profile, extension, fixture.LaunchPage, proxyPort: null, fixture.Browser.Server.Port,
            locale: null, brand), launch.Arguments);
        Assert.Equal("--user-data-dir=" + fixture.Profile, launch.Arguments[0]);
        Assert.Contains($"--load-extension={extension},{brand}", launch.Arguments);
        Assert.Contains(AccountBrowser.BrandFlag, launch.Arguments);
        Assert.DoesNotContain(launch.Arguments, argument => argument.StartsWith("--proxy-", StringComparison.Ordinal));
        // Both extensions are in Vault's browser folder, every file the manifest names included.
        foreach (var file in new[] { "manifest.json", "identity.js", "capture.js", "backpack.js", "signup.js", "launch.js", "fill.js", "popup.html", "popup.js", "popup.css" })
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(RepoPaths.Root, "Resources", "LoginAssist", file)), File.ReadAllBytes(Path.Combine(extension, file)));
        }
        var worker = ((JsonObject)VaultJson.ParseObject(File.ReadAllBytes(Path.Combine(extension, "manifest.json")))!["background"]!).Text("service_worker")!;
        Assert.True(File.Exists(Path.Combine(extension, worker)));
        Assert.True(File.Exists(Path.Combine(brand, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(brand, "brand.js")));
        Assert.Equal(32, fixture.Browser.ExtensionID.Length);
        Assert.All(fixture.Browser.ExtensionID, letter => Assert.InRange(letter, 'a', 'p'));
        Assert.True(Directory.Exists(fixture.Profile));

        // The launch page is Vault's own listener; what it needs is in the fragment, which is never sent anywhere.
        var page = fixture.LaunchPage;
        var port = fixture.Browser.Server.Port;
        Assert.NotNull(port);
        Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/browser/capture"), page.GetLeftPart(UriPartial.Path));
        Assert.All(fixture.LaunchFragment, letter => Assert.True(letter == '%' || AccountBrowserService.IsFragmentAllowed(letter), $"'{letter}' in a fragment"));
        var payload = fixture.Payload;
        Assert.Equal(new HashSet<string>
        {
            "protocolVersion", "extensionId", "brand", "accountID", "accountName", "targetUrl", "launchToken", "expiresAt",
            "steamid64", "endpoint", "token", "selected",
        }, payload.Select(pair => pair.Key).ToHashSet());
        Assert.Equal(2, payload["protocolVersion"]!.GetValue<int>());
        Assert.Equal(fixture.Browser.ExtensionID, payload.Text("extensionId"));
        Assert.Equal(true, payload.Flag("brand"));
        Assert.Equal(id.UuidString(), payload.Text("accountID"));
        Assert.Equal("fixture_first", payload.Text("accountName"));
        Assert.Equal(BrowserAction.Inventory.Url().OriginalString, payload.Text("targetUrl"));
        Assert.Equal(SteamID, payload.Text("steamid64"));
        Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/api/browser/capture"), payload.Text("endpoint"));
        Assert.Equal(SwiftEnum.AllCases<SteamDetail>().Select(detail => detail.RawValue()),
            ((JsonArray)payload["selected"]!).Select(node => node!.GetValue<string>()));
        var expires = payload["expiresAt"]!.GetValue<double>() / 1000;
        Assert.InRange(expires, DateTimeOffset.UtcNow.ToUnixSeconds(), DateTimeOffset.UtcNow.ToUnixSeconds() + BrowserCaptureTokens.Lifetime);
        // No password, no Guard secret and no native token is in the command line or in the page.
        var commandLine = string.Join("\n", launch.Arguments) + "\n" + Uri.UnescapeDataString(page.OriginalString);
        Assert.DoesNotContain("fixture-first-password", commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.NativeToken, commandLine, StringComparison.Ordinal);

        Assert.Equal("Opened Inventory for First", fixture.Model.StatusMessage);
        Assert.True(fixture.Model.BrowserRunning.Contains(id));
        Assert.Empty(fixture.ExitRequests);

        // The page the listener serves is the Swift page, and it answers nothing else.
        var served = fixture.Browser.Server.Handler!(new BrowserHTTPRequest("GET", "/browser/capture", new Dictionary<string, string>(), []));
        Assert.Equal(200, served.Status);
        Assert.Equal(AccountBrowserService.BootstrapHTML, Encoding.UTF8.GetString(served.Body));
        Assert.Equal("text/html; charset=utf-8", served.Headers["Content-Type"]);
        Assert.Equal("default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'",
            served.Headers["Content-Security-Policy"]);
        foreach (var (method, path) in new[] { ("POST", "/browser/capture"), ("GET", "/"), ("GET", "/api/browser/login"), ("GET", "/browser/capture/") })
        {
            var refused = fixture.Browser.Server.Handler!(new BrowserHTTPRequest(method, path, new Dictionary<string, string>(), []));
            Assert.Equal(403, refused.Status);
            Assert.Equal("Rejected", VaultJson.ParseObject(refused.Body)?.Text("error"));
        }

        // The profile's binding answers for this account, and the launch token arms one automatic fill.
        var token = fixture.NativeToken;
        Assert.Equal(id.UuidString(), (await fixture.Context(token)).Text("accountID"));
        var prepared = await fixture.Send(token, new JsonObject
        {
            ["action"] = "prepareLogin", ["accountID"] = id.UuidString(), ["accountName"] = "fixture_first", ["launchToken"] = payload.Text("launchToken"),
        });
        Assert.Equal(true, prepared.Flag("ok"));
        Assert.NotNull(prepared.Text("fillToken"));
        Assert.Equal(200, fixture.ReportReady(payload).Status);

        // A second page reuses the listeners and the copied extension, and takes the first binding's place.
        await fixture.Browser.OpenAsync(id, BrowserAction.TradeOffers);
        Assert.Equal(2, fixture.Launches.Count);
        Assert.Equal(port, fixture.Browser.Server.Port);
        Assert.Equal("Opened Trade offers for First", fixture.Model.StatusMessage);
        Assert.NotEqual(token, fixture.NativeToken);
        Assert.Equal(true, (await fixture.Context(fixture.NativeToken)).Flag("ok"));
    });

    [Fact]
    public void RegularChromeGetsNoExtensionOnTheCommandLineAndAnAccountWithoutSteamIDGetsNoCaptureGrant() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture(product: AccountBrowserService.Chrome, steamID: false);
        var id = fixture.First.Id;
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Null(fixture.Model.ErrorMessage);
        var launch = Assert.Single(fixture.Launches);
        Assert.Equal(AccountBrowser.Arguments(fixture.Profile, extensionDirectory: null, fixture.LaunchPage, proxyPort: null, fixture.Browser.Server.Port),
            launch.Arguments);
        Assert.DoesNotContain(launch.Arguments, argument => argument.StartsWith("--load-extension", StringComparison.Ordinal)
            || argument.StartsWith("--disable-extensions-except", StringComparison.Ordinal) || argument == AccountBrowser.BrandFlag);
        // The brand extension is for Chrome for Testing only; the other one is still prepared for "Show Vault browser extension".
        Assert.False(Directory.Exists(Path.Combine(fixture.Model.BrowserDirectory, "BrowserBrand")));
        Assert.True(File.Exists(Path.Combine(fixture.Model.BrowserDirectory, "LoginAssist", "manifest.json")));
        var payload = fixture.Payload;
        Assert.Equal(new HashSet<string> { "protocolVersion", "purpose", "extensionId", "brand", "accountID", "accountName", "targetUrl", "launchToken", "expiresAt" },
            payload.Select(pair => pair.Key).ToHashSet());
        Assert.Equal("login", payload.Text("purpose"));
        Assert.Equal(false, payload.Flag("brand"));
        Assert.Equal(BrowserAction.Steam.Url().OriginalString, payload.Text("targetUrl"));
        var expires = payload["expiresAt"]!.GetValue<double>() / 1000;
        Assert.InRange(expires, DateTimeOffset.UtcNow.ToUnixSeconds(), DateTimeOffset.UtcNow.ToUnixSeconds() + 120);

        // Chrome's own password manager: no account data at all in the page.
        await fixture.Browser.OpenPasswordManagerAsync(id);
        Assert.Equal(2, fixture.Launches.Count);
        var passwords = fixture.Payload;
        Assert.Equal(new HashSet<string> { "protocolVersion", "purpose", "extensionId", "nonce", "targetUrl", "expiresAt" },
            passwords.Select(pair => pair.Key).ToHashSet());
        Assert.Equal("passwords", passwords.Text("purpose"));
        Assert.Equal("chrome://password-manager/passwords", passwords.Text("targetUrl"));
        Assert.NotNull(SwiftUuid.Parse(passwords.Text("nonce")!));
        Assert.Equal("Opened Chrome passwords for First", fixture.Model.StatusMessage);

        // Another page of an action is taken only when it is a launch page.
        var before = fixture.Launches.Count;
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam, new Uri("https://example.test/"));
        Assert.Equal(before, fixture.Launches.Count);
        Assert.Equal(AssistError.InvalidConfiguration.Message, fixture.Model.ErrorMessage);
        Assert.False(await AnswersAsync(fixture, fixture.NativeToken));
    });

    private static async Task<bool> AnswersAsync(BrowserFixture fixture, string token) => (await fixture.Context(token)).Flag("ok") == true;

    [Fact]
    public void OpeningSaysWhatStopsItAndStartsNothing() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture();
        var id = fixture.First.Id;

        fixture.Browser.LocateChrome = () => null;
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Equal("Missing: Chrome browser. Neither Google Chrome nor Chrome for Testing was found on this PC.", fixture.Model.ErrorMessage);
        fixture.Model.ErrorMessage = null;
        await fixture.Browser.CreateSteamAccountAsync();
        Assert.Equal("Choose Chrome in Browser settings before creating a Steam account.", fixture.Model.ErrorMessage);
        Assert.Equal(2, fixture.Model.Accounts.Count);
        fixture.Browser.LocateChrome = () => fixture.Chrome;

        // A signup page opens only for a signup draft.
        fixture.Model.ErrorMessage = null;
        await fixture.Browser.ResumeSteamRegistrationAsync(id);
        Assert.Equal("Create a new Steam signup draft from the + menu.", fixture.Model.ErrorMessage);

        // Without the bridge the extension could not reach Vault: nothing is granted and nothing starts.
        fixture.Model.ErrorMessage = null;
        File.Delete(fixture.Bridge);
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Equal(AssistError.Unavailable.Message, fixture.Model.ErrorMessage);
        Assert.False(fixture.Model.BrowserRunning.Contains(id));
        Assert.False(File.Exists(BrowserNativeInstallation.ConfigurationPath(fixture.Profile)));
        File.WriteAllBytes(fixture.Bridge, [0x4D, 0x5A]);

        fixture.Model.ErrorMessage = null;
        fixture.Model.Update(fixture.First with { Archived = true });
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Equal("First is archived. Restore it first.", fixture.Model.ErrorMessage);
        fixture.Model.Update(fixture.First with { Archived = false });

        // An account that is gone, and a locked vault: silently nothing, as in Swift.
        fixture.Model.ErrorMessage = null;
        await fixture.Browser.OpenAsync(Guid.NewGuid(), BrowserAction.Steam);
        fixture.Model.Lock();
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Null(fixture.Model.ErrorMessage);
        Assert.Empty(fixture.Launches);
    });

    [Fact]
    public void ABrowserRunningWithAnotherRouteIsAskedToLeaveBeforeThePageOpens() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture();
        var id = fixture.First.Id;

        // The same route: Chrome hands the page to the window that is open; nobody is asked to leave.
        fixture.Running.Add(Process(fixture, AccountBrowser.BrandFlag));
        // Another profile's browser and a helper of this one are not this account's browser.
        fixture.Running.Add(new BrowserProcessInfo(5, 1, [fixture.Chrome, "--user-data-dir=" + fixture.Profile + "-other", "--proxy-server=socks5://127.0.0.1:1"]));
        fixture.Running.Add(Process(fixture, "--type=utility", "--proxy-server=socks5://127.0.0.1:1"));
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Null(fixture.Model.ErrorMessage);
        _ = Assert.Single(fixture.Launches);
        Assert.Empty(fixture.ExitRequests);

        // It runs through a proxy that the account no longer has, and it does not leave: no page, no grant.
        fixture.Running[0] = Process(fixture, AccountBrowser.BrandFlag, "--proxy-server=socks5://127.0.0.1:1");
        fixture.Leaves = false;
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Equal("Chrome is still closing. Close this account’s browser and open the page again.", fixture.Model.ErrorMessage);
        Assert.Equal(new[] { (fixture.Profile, fixture.Chrome) }, fixture.ExitRequests);
        _ = Assert.Single(fixture.Launches);
        Assert.False(await AnswersAsync(fixture, fixture.NativeToken));

        // It leaves: the page opens in a new browser.
        fixture.Model.ErrorMessage = null;
        fixture.Leaves = true;
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        Assert.Null(fixture.Model.ErrorMessage);
        Assert.Equal(2, fixture.ExitRequests.Count);
        Assert.Equal(2, fixture.Launches.Count);
        Assert.True(await AnswersAsync(fixture, fixture.NativeToken));
    });

    [Fact]
    public void ClosingRevokesAtOnceAndAPageOpenedMeanwhileWaitsForTheBrowserToBeGone() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture();
        var id = fixture.First.Id;
        await fixture.Browser.OpenAsync(id, BrowserAction.Steam);
        var token = fixture.NativeToken;
        var payload = fixture.Payload;
        Assert.True(await AnswersAsync(fixture, token));

        fixture.Closing = new TaskCompletionSource<int>();
        fixture.Browser.Close(id);
        // Close has returned: nothing the browser holds works any more, while the browser itself is still closing.
        Assert.False(await AnswersAsync(fixture, token));
        Assert.Equal(403, fixture.ReportReady(payload).Status);
        Assert.Equal(new[] { (fixture.Profile, fixture.Chrome) }, fixture.CloseRequests);
        Assert.True(fixture.Model.BrowserRunning.Contains(id));

        // A second request joins the first; a page waits for both.
        var again = fixture.Browser.CloseAsync(id);
        Assert.False(again.IsCompleted);
        _ = Assert.Single(fixture.CloseRequests);
        var opened = fixture.Browser.OpenAsync(id, BrowserAction.Inventory);
        AppTest.Drain();
        Assert.False(opened.IsCompleted);
        _ = Assert.Single(fixture.Launches);
        // The same page asked for twice opens once.
        await fixture.Browser.OpenAsync(id, BrowserAction.Inventory);
        _ = Assert.Single(fixture.Launches);

        fixture.Closing.SetResult(3);
        await again;
        await opened;
        Assert.Equal(2, fixture.Launches.Count);
        Assert.Equal("Opened Inventory for First", fixture.Model.StatusMessage);
        Assert.True(fixture.Model.BrowserRunning.Contains(id));
        Assert.True(await AnswersAsync(fixture, fixture.NativeToken));

        // Closed, and closed again when it is not running.
        fixture.Closing = null;
        await fixture.Browser.CloseAsync(id);
        Assert.Equal("Closed this account’s browser", fixture.Model.StatusMessage);
        Assert.False(fixture.Model.BrowserRunning.Contains(id));
        Assert.False(await AnswersAsync(fixture, fixture.NativeToken));
        fixture.Closed = 0;
        await fixture.Browser.CloseAsync(id);
        Assert.Equal("This account’s browser is already closed", fixture.Model.StatusMessage);
        Assert.Equal(3, fixture.CloseRequests.Count);

        // What stops the close is shown, and the next close is a new one.
        fixture.Browser.CloseBrowser = (_, _, _) => Task.FromException<int>(AssistError.Unavailable);
        await fixture.Browser.CloseAsync(id);
        Assert.Equal(AssistError.Unavailable.Message, fixture.Model.ErrorMessage);

        // Without any Chrome on the PC there is nothing to close, and it is still a revocation.
        fixture.Model.ErrorMessage = null;
        using var other = new BrowserFixture();
        other.Browser.LocateChrome = () => null;
        var grant = other.Browser.CredentialGrants.Issue(other.First.Id);
        await other.Browser.CloseAsync(other.First.Id);
        Assert.Empty(other.CloseRequests);
        Assert.False(await AnswersAsync(other, grant));
    });

    [Fact]
    public void RevokeLeavesNothingOfOneAccountsBrowserWorkingAndLockNothingAtAll() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture();
        var first = fixture.First.Id;
        var second = fixture.Model.Accounts[1].Id;
        const string value = "0123456789ABCDEF0123456789ABCDEF";
        _ = fixture.Model.CaptureSteamDetail(first, SteamID, BrowserAction.ApiKey.Url().OriginalString, SteamDetail.ApiKey, value);
        _ = fixture.Model.CaptureSteamDetail(second, "76561198000000002", BrowserAction.ApiKey.Url().OriginalString, SteamDetail.ApiKey, value);
        await fixture.Browser.OpenAsync(first, BrowserAction.ApiKey);
        var payload = fixture.Payload;
        var token = fixture.NativeToken;
        var pipe = VaultJson.Decode<BrowserNativeConfiguration>(File.ReadAllBytes(BrowserNativeInstallation.ConfigurationPath(fixture.Profile))).SocketPath;
        var otherToken = fixture.Browser.CredentialGrants.Issue(second);
        var otherLaunch = fixture.Browser.LaunchGrants.Issue(second, lifetime: 120);
        var otherFill = fixture.Browser.AutomaticFillGrants.Issue(second, lifetime: 120);
        Assert.NotNull(fixture.Model.BrowserCaptureReceipts.Get(first));
        Assert.NotNull(fixture.Model.BrowserCaptureNotices.Get(first));

        // Everything works before.
        Assert.True(await fixture.AskThroughPipe(pipe, token));
        Assert.True(await fixture.AskThroughPipe(pipe, otherToken));
        Assert.Equal(200, fixture.ReportReady(payload).Status);
        var fill = fixture.Browser.AutomaticFillGrants.Issue(first, lifetime: 120);

        fixture.Browser.Revoke(first);
        Assert.False(await fixture.AskThroughPipe(pipe, token));
        Assert.Equal(403, fixture.ReportReady(payload).Status);
        _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.CredentialGrants.AccountID(token));
        _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.LaunchGrants.Consume(payload.Text("launchToken")!, first));
        _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.AutomaticFillGrants.Consume(fill, first));
        Assert.Null(fixture.Model.BrowserCaptureReceipts.Get(first));
        Assert.Null(fixture.Model.BrowserCaptureNotices.Get(first));
        // A new grant does not bring the old launch back.
        var renewed = fixture.Browser.CredentialGrants.Issue(first);
        var replay = await fixture.Send(renewed, new JsonObject
        {
            ["action"] = "prepareLogin", ["accountID"] = first.UuidString(), ["accountName"] = "fixture_first", ["launchToken"] = payload.Text("launchToken"),
        });
        Assert.Equal(false, replay.Flag("ok"));
        // The other account keeps what it holds.
        Assert.True(await fixture.AskThroughPipe(pipe, otherToken));
        Assert.Equal(second, fixture.Browser.CredentialGrants.AccountID(otherToken));
        Assert.NotNull(fixture.Model.BrowserCaptureReceipts.Get(second));

        // Lock: both listeners are gone and no grant of any account is left.
        await fixture.Browser.OpenAsync(first, BrowserAction.ApiKey);
        var again = fixture.Payload;
        var port = fixture.Browser.Server.Port;
        Assert.NotNull(port);
        Assert.Equal(200, fixture.ReportReady(again).Status);
        fixture.Browser.Lock();
        Assert.Null(fixture.Browser.Server.Port);
        Assert.False(await fixture.AskThroughPipe(pipe, fixture.NativeToken));
        Assert.False(await fixture.AskThroughPipe(pipe, otherToken));
        Assert.False(await AnswersAsync(fixture, fixture.NativeToken));
        Assert.False(await AnswersAsync(fixture, otherToken));
        Assert.Equal(403, fixture.ReportReady(again).Status);
        _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.LaunchGrants.Consume(otherLaunch, second));
        _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.AutomaticFillGrants.Consume(otherFill, second));
        _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.LaunchGrants.Consume(again.Text("launchToken")!, first));
        Assert.True(fixture.Model.BrowserCaptureReceipts.IsEmpty);
        Assert.True(fixture.Model.BrowserCaptureNotices.IsEmpty);
        using (var client = new System.Net.Sockets.TcpClient())
        {
            _ = await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(() => client.ConnectAsync(System.Net.IPAddress.Loopback, port.Value));
        }

        // Disposed (the app quits): the service answers nobody and starts nothing, whatever is asked of it.
        var launches = fixture.Launches.Count;
        fixture.Browser.Dispose();
        var late = fixture.Browser.CredentialGrants.Issue(first);
        Assert.False(await AnswersAsync(fixture, late));
        await fixture.Browser.OpenAsync(first, BrowserAction.Steam);
        Assert.Equal(launches, fixture.Launches.Count);
        Assert.Null(fixture.Browser.Server.Handler);
        Assert.Null(fixture.Browser.NativeServer.Handler);
        _ = Assert.ThrowsAny<ProxyError>(() => fixture.Browser.RequireBrowserRoute(first));
        fixture.Browser.Dispose();
    });

    [Fact]
    public void TheCaptureEndpointAnswersOnlyTheExtensionAndOnlyForPosts() => AppTest.RunAsync(async () =>
    {
        using var fixture = new BrowserFixture();
        // Before any page was opened there is no extension to answer.
        Assert.Equal(403, fixture.Browser.HandleCapture(new BrowserHTTPRequest("OPTIONS", "/api/browser/capture", new Dictionary<string, string>(), [])).Status);
        await fixture.Browser.OpenAsync(fixture.First.Id, BrowserAction.ApiKey);
        var origin = "chrome-extension://" + fixture.Browser.ExtensionID;

        var preflight = fixture.Browser.HandleCapture(new BrowserHTTPRequest("OPTIONS", "/api/browser/capture", new Dictionary<string, string> { ["origin"] = origin }, []));
        Assert.Equal(204, preflight.Status);
        Assert.Equal(new Dictionary<string, string>
        {
            ["Access-Control-Allow-Origin"] = origin, ["Vary"] = "Origin", ["Access-Control-Allow-Methods"] = "POST",
            ["Access-Control-Allow-Headers"] = "content-type", ["Access-Control-Allow-Private-Network"] = "true",
        }, preflight.Headers.ToDictionary(pair => pair.Key, pair => pair.Value));

        foreach (var wrong in new[] { "https://steamcommunity.com", "chrome-extension://" + new string('a', 32), origin + "/", "" })
        {
            var refused = fixture.Browser.HandleCapture(new BrowserHTTPRequest("POST", "/api/browser/capture", new Dictionary<string, string> { ["origin"] = wrong }, []));
            Assert.Equal(403, refused.Status);
            Assert.False(refused.Headers.ContainsKey("Access-Control-Allow-Origin"));
        }

        // The extension itself, with something that is no valid save: refused with the general text, never an echo.
        foreach (var (method, type, body) in new[]
        {
            ("GET", "application/json", "{}"), ("POST", "text/plain", "{}"), ("POST", "application/json", "{}"), ("POST", "application/json", "not json"),
        })
        {
            var refused = fixture.Browser.HandleCapture(new BrowserHTTPRequest(method, "/api/browser/capture",
                new Dictionary<string, string> { ["origin"] = origin, ["content-type"] = type }, Encoding.UTF8.GetBytes(body)));
            Assert.Equal(403, refused.Status);
            Assert.Equal("Auto-save is unavailable. Unlock Vault and reopen this account’s page from Vault.", VaultJson.ParseObject(refused.Body)?.Text("error"));
            Assert.Equal(origin, refused.Headers["Access-Control-Allow-Origin"]);
            Assert.Equal("Origin", refused.Headers["Vary"]);
        }
        // The content type is compared without regard to case, as Swift's lowercased().
        var payload = fixture.Payload;
        var body2 = new JsonObject
        {
            ["token"] = payload["token"]!.DeepClone(), ["accountID"] = payload["accountID"]!.DeepClone(), ["accountName"] = "fixture_first",
            ["steamid64"] = SteamID, ["observedSteamid64"] = SteamID, ["targetUrl"] = payload["targetUrl"]!.DeepClone(),
            ["pageUrl"] = BrowserAction.ApiKey.Url().OriginalString, ["detail"] = "apiKey", ["value"] = "0123456789ABCDEF0123456789ABCDEF",
        };
        var saved = fixture.Browser.HandleCapture(new BrowserHTTPRequest("POST", "/api/browser/capture",
            new Dictionary<string, string> { ["origin"] = origin, ["content-type"] = "Application/JSON" }, VaultJson.Serialize(body2)));
        Assert.Equal(200, saved.Status);
        Assert.Equal("saved", VaultJson.ParseObject(saved.Body)?.Text("outcome"));
        Assert.Equal(origin, saved.Headers["Access-Control-Allow-Origin"]);
    });

    [Fact]
    public void ANetworkChangeIsRefusedWhileABrowserOfThisVaultWouldChangeItsRoute() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        var unchanged = fixture.Model.ProxySettings;
        var proxied = new ProxySettings { Enabled = true };
        proxied = proxied with { Endpoint = proxied.Endpoint with { Host = "proxy.test", Port = "8080" } };

        // No browser runs: any change may be applied.
        fixture.Browser.CheckProxyTransition(proxied);
        // The user's own Chrome, a browser of another folder, and a profile folder that is no account id are not asked about.
        fixture.Running.Add(new BrowserProcessInfo(7, 1, [fixture.Chrome]));
        fixture.Running.Add(new BrowserProcessInfo(8, 1, [fixture.Chrome, @"--user-data-dir=C:\vault-test-no-such-folder\" + fixture.First.Id.UuidString().ToLowerInvariant()]));
        fixture.Running.Add(new BrowserProcessInfo(9, 1, [fixture.Chrome, "--user-data-dir=" + Path.Combine(fixture.Browser.ProfileRoot, "Default")]));
        fixture.Browser.CheckProxyTransition(proxied);

        // This account's browser runs, also when Vault did not start it in this session, and also for an account that is gone.
        fixture.Running.Add(Process(fixture));
        fixture.Browser.CheckProxyTransition(unchanged);
        var error = Assert.Throws<SteamWebError>(() => fixture.Browser.CheckProxyTransition(proxied));
        Assert.Equal("Close this account’s browser from Misc → Close account browser, then apply the network change. Reopen it to use the new route.", error.Message);
        fixture.Running[^1] = new BrowserProcessInfo(10, 1, [fixture.Chrome, "--user-data-dir=" + AccountBrowser.ProfileDirectory(fixture.Browser.ProfileRoot, Guid.NewGuid())]);
        _ = Assert.Throws<SteamWebError>(() => fixture.Browser.CheckProxyTransition(proxied));
        // Windows writes the same folder in more than one way.
        fixture.Running[^1] = new BrowserProcessInfo(11, 1, [fixture.Chrome, "--user-data-dir=" + fixture.Profile.ToUpperInvariant().Replace('\\', '/') + "/"]);
        _ = Assert.Throws<SteamWebError>(() => fixture.Browser.CheckProxyTransition(proxied));
    });

    [Fact]
    public void BrowserStatusIsReadFromTheProcessesThatReallyRun() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        var id = fixture.First.Id;
        fixture.Browser.RefreshStatus(id);
        Assert.False(fixture.Model.BrowserRunning.Contains(id));
        fixture.Running.Add(Process(fixture));
        fixture.Browser.RefreshStatus(id);
        Assert.True(fixture.Model.BrowserRunning.Contains(id));
        Assert.False(fixture.Model.BrowserRunning.Contains(fixture.Model.Accounts[1].Id));
        // A helper alone (the browser is gone) is not a running browser.
        fixture.Running[0] = Process(fixture, "--type=renderer");
        fixture.Browser.RefreshStatus(id);
        Assert.False(fixture.Model.BrowserRunning.Contains(id));
        // The process list cannot be read: the last answer stays.
        fixture.Running[0] = Process(fixture);
        fixture.Browser.RefreshStatus(id);
        fixture.Browser.Processes = () => throw AssistError.Unavailable;
        fixture.Browser.RefreshStatus(id);
        Assert.True(fixture.Model.BrowserRunning.Contains(id));
        // No Chrome on the PC: nothing is asked.
        fixture.Browser.Processes = () => throw new InvalidOperationException("Not asked without a Chrome.");
        fixture.Browser.LocateChrome = () => null;
        fixture.Browser.RefreshStatus(fixture.Model.Accounts[1].Id);
    });

    [Fact]
    public void ShowingTheExtensionCopiesItAndOpensItsFolder() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        fixture.Browser.RevealExtension();
        AppTest.Drain();
        var folder = Path.Combine(fixture.Model.BrowserDirectory, "LoginAssist");
        Assert.Equal(new[] { folder }, fixture.OpenedFolders);
        Assert.True(File.Exists(Path.Combine(folder, "manifest.json")));
        Assert.Null(fixture.Model.ErrorMessage);

        // The app's files are missing: said, and no folder is opened.
        using var broken = new BrowserFixture();
        broken.Browser.ResourcesFolder = Path.Combine(broken.Root, "no-resources");
        broken.Browser.RevealExtension();
        AppTest.Drain();
        Assert.Empty(broken.OpenedFolders);
        Assert.NotNull(broken.Model.ErrorMessage);
    });

    [Fact]
    public void TheLaunchPageIsTheSwiftPageCharacterForCharacter()
    {
        var swift = File.ReadAllText(Path.Combine(RepoPaths.SwiftApp, "AccountBrowserService.swift")).ReplaceLineEndings("\n");
        const string opening = "private static let bootstrapHTML = #\"\"\"\n";
        var start = swift.IndexOf(opening, StringComparison.Ordinal);
        Assert.True(start >= 0, "bootstrapHTML not found in the Swift source");
        start += opening.Length;
        var end = swift.IndexOf("\n    \"\"\"#", start, StringComparison.Ordinal);
        Assert.True(end > start);
        // A Swift multi-line literal drops the indentation of its closing delimiter from every line.
        var expected = string.Join("\n", swift[start..end].Split('\n').Select(line => line.StartsWith("    ", StringComparison.Ordinal) ? line[4..] : line));
        Assert.Equal(expected, AccountBrowserService.BootstrapHTML.ReplaceLineEndings("\n"));
        Assert.DoesNotContain('\r', AccountBrowserService.BootstrapHTML);
    }

    [Fact]
    public void AFragmentKeepsOnlyWhatSwiftsURLComponentsKeeps()
    {
        // CharacterSet.urlFragmentAllowed: letters, digits and these marks of ASCII; everything else is percent-encoded.
        const string allowed = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!$&'()*+,-./:;=?@_~";
        for (var value = 0; value < 0x250; value++)
        {
            var letter = (char)value;
            Assert.Equal(allowed.Contains(letter, StringComparison.Ordinal), AccountBrowserService.IsFragmentAllowed(letter));
        }
        var json = "{\"accountName\":\"a b\",\"targetUrl\":\"https://steamcommunity.com/my/inventory/#x\",\"note\":\"é%\"}";
        var encoded = SwiftString.AddingPercentEncoding(json, AccountBrowserService.IsFragmentAllowed);
        Assert.Equal("%7B%22accountName%22:%22a%20b%22,%22targetUrl%22:%22https://steamcommunity.com/my/inventory/%23x%22,%22note%22:%22%C3%A9%25%22%7D", encoded);
        Assert.Equal(json, Uri.UnescapeDataString(encoded));
    }
}
