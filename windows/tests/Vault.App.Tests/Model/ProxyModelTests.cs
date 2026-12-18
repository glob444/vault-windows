using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>
/// Port of Tests/VaultAppTests/ProxyModelTests.swift, followed by tests of the rule that network settings never
/// change under a running helper, setup or grant.
/// <para>
/// One thing is set up differently from Swift: the model's proxy location service gets a lookup that answers at
/// once. Swift leaves the real one in place, so every save in these tests starts a real country lookup through
/// the made-up proxy in the background. Here nothing is looked up, and the tests can say that a save asks for it.
/// </para>
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class ProxyModelTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>The Swift tests' <c>fixture()</c>: a saved vault with one account.</summary>
    private sealed class ProxyFixture : IDisposable
    {
        private readonly TempDirectory root = new();

        public ProxyFixture()
        {
            var store = new VaultStore(root.Path);
            var key = SymmetricKey.Generate();
            Account = new Account { DisplayName = "Sample account", Login = "sample" };
            var document = new VaultDocument { Accounts = [Account] };
            store.Save(document, key);
            Model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"));
            Locations = new ProxyLocationService(Path.Combine(root.Path, "Proxy Locations.json"))
            {
                MakeRelay = endpoint => new BrowserProxy(endpoint, allowedHosts: ["vault-proxy-test.invalid"]),
                Lookup = (_, _) =>
                {
                    Lookups += 1;
                    return Task.FromResult<BrowserLocale?>(null);
                },
            };
            Model.ProxyLocations = Locations;
        }

        public string Root => root.Path;

        public VaultModel Model { get; }

        public Account Account { get; }

        public ProxyLocationService Locations { get; }

        /// <summary>How many country lookups the saves of this test have started.</summary>
        public int Lookups { get; private set; }

        /// <summary><c>try model.store.load(key: model.key!)</c>.</summary>
        public VaultDocument Stored() => Model.Store.Load(Model.Key!);

        public void Dispose()
        {
            try
            {
                StaTest.PumpUntil(() => Locations.Busy.IsEmpty, Patience, "every location check to end");
            }
            finally
            {
                try { Model.Dispose(); }
                finally { root.Dispose(); }
            }
        }
    }

    private static string Key(Account account) => account.Id.UuidString();

    [Fact]
    public void TestSavedPolicyAllowsBrowserAndHelperRoutesAndSurvivesAccountEdits() => AppTest.Run(() =>
    {
        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        var settings = new ProxySettings
        {
            Enabled = true,
            Endpoint = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "proxy.example.com", Port = "1080" },
        };
        model.SaveProxySettings(settings);
        Assert.True(model.ProxyProtected(account.Id));
        model.RequireExternalConnection(account.Id);
        Assert.Equal(settings.Endpoint, model.BrowserProxyFor(account.Id));
        Assert.Equal(ProxyError.BrowserRelay, Assert.ThrowsAny<ProxyError>(() => model.Browser.RequireBrowserRoute(account.Id)));
        // Swift's test bundle holds no TF2 helper. The folder of this test run may, so the service is pointed at one that does not.
        model.BackpackUtility.ResourcesFolder = Path.Combine(fixture.Root, "no-resources");
        model.BackpackUtility.Inspect(account.Id);
        Assert.True(model.Backpacks.Get(account.Id)?.Message?.Contains("TF2 connection helper", StringComparison.Ordinal) == true);
        Assert.False(model.BackpackUtility.HasActiveConnections);
        var edited = account with { DisplayName = "Edited" };
        model.Update(edited);
        Assert.Equal(settings, model.ProxySettings);
        var staleDocument = model.Document! with { ProxySettings = null };
        Assert.True(model.Persist(staleDocument));
        Assert.Equal(settings, model.ProxySettings);
        Assert.Equal(settings, fixture.Stored().ProxySettings);
        model.Lock();
        Assert.Equal(ProxyError.Locked, Assert.ThrowsAny<ProxyError>(() => model.RequireExternalConnection(account.Id)));
        _ = Assert.ThrowsAny<Exception>(() => model.SaveProxySettings(new ProxySettings()));
    });

    [Fact]
    public void TestAccountProxyWorksWithGlobalOffAndExplicitDirectOverridesGlobalOn() => AppTest.Run(() =>
    {
        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        var rule = new AccountProxyRule { Mode = AccountProxyRuleMode.Custom, Endpoint = new ProxyEndpoint { Host = "localhost", Port = "8080" } };
        var settings = new ProxySettings();
        settings = settings with { Accounts = settings.Accounts.SetItem(Key(account), rule) };
        model.SaveProxySettings(settings);
        Assert.True(model.ProxyProtected(account.Id));
        settings = settings with { Enabled = true, Endpoint = rule.Endpoint };
        rule = rule with { Mode = AccountProxyRuleMode.Direct };
        settings = settings with { Accounts = settings.Accounts.SetItem(Key(account), rule) };
        model.SaveProxySettings(settings);
        Assert.False(model.ProxyProtected(account.Id));
        model.RequireExternalConnection(account.Id);
        Assert.Equal(rule.Endpoint, model.ProxySettings.Accounts.Get(Key(account))?.Endpoint);
    });

    [Fact]
    public void TestEveryAccountIncludingOnesAddedLaterGetsItsOwnProxyPort() => AppTest.RunAsync(async () =>
    {
        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        var settings = new ProxySettings
        {
            Enabled = true,
            Endpoint = new ProxyEndpoint { Host = "127.0.0.1", Port = "9" },
            AccountPorts = new AccountPorts { First = 1, Last = 2 },
        };
        model.SaveProxySettings(settings);
        Assert.Equal("1", model.BrowserProxyFor(account.Id)?.Port);
        Assert.Equal(ValueDictionary<string, int>.Empty.SetItem(Key(account), 1), fixture.Stored().ProxySettings?.AccountPorts?.Assigned);

        // Any ordinary save that adds an account also gives it a port, in the same write.
        var added = new Account { DisplayName = "Second", Login = "second" };
        Assert.True(model.Add(added));
        Assert.Equal("2", model.BrowserProxyFor(added.Id)?.Port);
        Assert.Equal("1", model.BrowserProxyFor(account.Id)?.Port);
        Assert.Equal(model.ProxySettings, fixture.Stored().ProxySettings);
        // Vault's own Steam requests know the new port too: the request reaches
        // for the (closed) port instead of being refused for having none.
        var refused = await Assert.ThrowsAnyAsync<ProxyError>(() =>
            model.SteamNetwork.Connection(added.Id).SendAsync(new URLRequest("https://vault-proxy-test.invalid/")));
        Assert.Equal(ProxyError.Case.Connection, refused.Kind);

        // An account save still cannot change routing or take a port away.
        var stale = model.Document! with { ProxySettings = null };
        Assert.True(model.Persist(stale));
        Assert.Equal(2, model.ProxySettings.AccountPorts?.Assigned.Count);

        // The range is full: the third account is saved but stays blocked, never on a shared port.
        var third = new Account { DisplayName = "Third", Login = "third" };
        Assert.True(model.Add(third));
        Assert.Equal(ProxyError.PortUnassigned, Assert.ThrowsAny<ProxyError>(() => model.BrowserProxyFor(third.Id)));
        Assert.Equal(ProxyError.PortsExhausted, Assert.ThrowsAny<ProxyError>(() => model.SaveProxySettings(model.ProxySettings)));
        var wider = model.ProxySettings with { AccountPorts = model.ProxySettings.AccountPorts! with { Last = 3 } };
        model.SaveProxySettings(wider);
        Assert.Equal("3", model.BrowserProxyFor(third.Id)?.Port);

        // Turning it off returns every account to the proxy's own port.
        var off = model.ProxySettings with { AccountPorts = null };
        model.SaveProxySettings(off);
        Assert.Equal("9", model.BrowserProxyFor(added.Id)?.Port);
    }, Patience);

    [Fact]
    public void TestInvalidDraftCannotReplaceActivePolicy() => AppTest.Run(() =>
    {
        using var fixture = new ProxyFixture();
        var model = fixture.Model;
        var settings = new ProxySettings { Enabled = true, Endpoint = new ProxyEndpoint { Host = "localhost", Port = "8080" } };
        model.SaveProxySettings(settings);
        var invalid = settings with { Endpoint = settings.Endpoint with { Port = "0" } };
        _ = Assert.ThrowsAny<Exception>(() => model.SaveProxySettings(invalid));
        Assert.Equal(settings, model.ProxySettings);
        Assert.Equal(settings, fixture.Stored().ProxySettings);
    });

    /// <summary>
    /// Swift shows the page in its <c>SteamConfirmationPage</c> (a WKWebView); on Windows that is the platform's
    /// <see cref="WebContentView"/>, which <c>ConfirmationDetailView</c> uses. Skipped, saying so, on a PC without the
    /// WebView2 Runtime.
    /// </summary>
    [PlatformWebViewFact]
    public void TestConfirmationWebViewMakesNoRemoteResourceRequests() => AppTest.Run(() =>
    {
        var server = new BrowserHTTPServer();
        var starting = server.StartAsync();
        StaTest.PumpUntil(() => starting.IsCompleted, Patience, "the test server to start");
        var port = starting.GetAwaiter().GetResult();
        try
        {
            var requests = 0;
            server.Handler = request =>
            {
                _ = Interlocked.Increment(ref requests);
                return BrowserHTTPResponse.Json(new JsonObject { ["unexpected"] = true });
            };
            var url = FormattableString.Invariant($"http://127.0.0.1:{port}/leak");
            var markup = $$"""
                <div class="mobileconf_details">Offline trade details</div>
                <img src="{{url}}"><link rel="stylesheet" href="{{url}}">
                <link rel="preconnect" href="{{url}}"><link rel="prefetch" href="{{url}}">
                <iframe src="{{url}}"></iframe><video src="{{url}}" autoplay></video>
                <style>@import url('{{url}}'); body { background-image: url('{{url}}'); }</style>
                <script>fetch('{{url}}')</script>
                """;
            var details = ConfirmationDetails.Parse(Encoding.UTF8.GetBytes(markup), responseURL: null);
            var (ready, failed) = (0, 0);
            var view = new WebContentView { Html = details.ReadOnlyHTML };
            view.Ready += (_, _) => ready += 1;
            view.Failed += (_, _) => failed += 1;
            var window = PlatformTestWindow.Show(view, width: 400, height: 300);
            try
            {
                StaTest.PumpUntil(() => ready > 0 || failed > 0, PlatformWait.Long, "Offline confirmation rendered");
                Assert.True(failed == 0, "Offline renderer failed: " + view.FailureDetail);
                // Swift sleeps 500 ms here: time in which a request would have arrived.
                PlatformWait.For(TimeSpan.FromMilliseconds(500));
                Assert.Equal(0, Volatile.Read(ref requests));
            }
            finally
            {
                window.Content = null;
                window.Close();
                // The engine's process and its folder are gone before the next test starts.
                var idle = WebContentSession.WhenIdle;
                StaTest.PumpUntil(() => idle.IsCompleted, PlatformWait.Long, "the engine to exit and its folder to be deleted");
            }
        }
        finally { server.Stop(); }
    });

    /// <summary>
    /// Optional local visual QA; uses only synthetic accounts and a temporary store. As in Swift it does nothing
    /// unless <c>VAULT_PROXY_SNAPSHOT_DIR</c> names a folder.
    /// </summary>
    [Fact]
    public void TestRenderProxyPanelsForVisualQA() => AppTest.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("VAULT_PROXY_SNAPSHOT_DIR") is not { Length: > 0 } destination) return;
        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        _ = Directory.CreateDirectory(destination);
        var endpoint = new ProxyEndpoint
        {
            Kind = ProxyEndpointKind.Socks5, Host = "proxy.example.com", Port = "1080", Username = "vault-account", Password = "sample-password",
        };
        var rule = new AccountProxyRule { Mode = AccountProxyRuleMode.Custom, Endpoint = endpoint };
        var settings = new ProxySettings { Enabled = true, Endpoint = endpoint };
        settings = settings with { Accounts = settings.Accounts.SetItem(Key(account), rule) };
        model.SaveProxySettings(settings);
        (string Name, Guid? Id, bool Dark)[] pages = [("global-dark", null, true), ("account-light", account.Id, false)];
        foreach (var (name, id, dark) in pages)
        {
            ViewHarness.Run(() => new Border { Padding = new Thickness(24), Width = 510, Child = new ProxySettingsPane { AccountID = id } }, model, host =>
            {
                host.Drain();
                var picture = ViewHarness.Picture(host.View, 1);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(picture));
                using (var stream = File.Create(Path.Combine(destination, name + ".png"))) encoder.Save(stream);
                Assert.True(picture.PixelHeight > 500);
            }, dark: dark);
        }
    });

    // ---- Not in Swift ----

    [Fact]
    public void TestASaveAsksForTheCountryOfEachProxyAndForANewClockCheck() => AppTest.Run(() =>
    {
        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        var global = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "proxy.example.com", Port = "1080" };
        var own = new ProxyEndpoint { Host = "localhost", Port = "8080" };
        var settings = new ProxySettings { Enabled = true, Endpoint = global };
        settings = settings with
        {
            Accounts = settings.Accounts.SetItem(Key(account), new AccountProxyRule { Mode = AccountProxyRuleMode.Custom, Endpoint = own }),
        };
        model.StatusMessage = null;
        model.SaveProxySettings(settings);
        Assert.Equal("Network settings saved", model.StatusMessage);
        Assert.False(model.TimeSynced);
        Assert.Equal(new ProxyLocationService.State.Checking(), fixture.Locations.StateFor(global));
        Assert.Equal(new ProxyLocationService.State.Checking(), fixture.Locations.StateFor(own));
        StaTest.PumpUntil(() => fixture.Locations.Busy.IsEmpty, Patience, "both location checks to end");
        Assert.Equal(2, fixture.Lookups);
        Assert.Equal(settings, fixture.Stored().ProxySettings);
    });

    [Fact]
    public void TestNetworkSettingsNeverChangeUnderARunningSetupOrGrant() => AppTest.Run(() =>
    {
        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        var settings = new ProxySettings { Enabled = true, Endpoint = new ProxyEndpoint { Host = "localhost", Port = "8080" } };
        var ready = new Account
        {
            DisplayName = "Ready", Login = "ready", Password = "ready-password", SteamID = "76561198000000000",
            GuardSecrets = TestVault.GuardSecrets() with { DeviceID = "android:ready" },
        };
        Assert.True(model.Add(ready));

        // A Steam Guard setup that is waiting for Steam's sign-in.
        var signIn = new TaskCompletionSource<SteamAuth.Tokens>(TaskCreationOptions.RunContinuationsAsynchronously);
        model.GuardSetup = new SteamGuardSetupService(model, authenticate: (_, _, _, cancellation) => signIn.Task.WaitAsync(cancellation));
        var plain = model.Accounts.First(item => item.Id == account.Id) with { Password = "sample-password" };
        model.Update(plain);
        model.GuardSetup.Start(account.Id);
        AppTest.Drain();
        Assert.True(model.GuardSetup.HasActiveOperation);
        Assert.Equal(ProxyError.Busy, Assert.ThrowsAny<ProxyError>(() => model.SaveProxySettings(settings)));
        Assert.Equal(new ProxySettings(), model.ProxySettings);
        Assert.Null(fixture.Stored().ProxySettings);
        model.GuardSetup.Close();
        Assert.False(model.GuardSetup.HasActiveOperation);

        // A Cargo grant that is waiting for Steam's sign-in.
        var login = new TaskCompletionSource<CargoGrantTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handoffRoot = new TempDirectory();
        var handoff = new CargoHandoff(handoffRoot.File("handoff"));
        var recipient = CargoCryptoKit.AgreementPublicKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Assert.True(model.SaveCargoPairing(new CargoPairing
        {
            SigningPrivateKey = CargoHandoff.NewSigningPrivateKey(), CargoPublicKey = new ValueBytes(recipient),
            CargoFingerprint = CargoPublicKey.FingerprintOf(recipient),
        }));
        var cargo = new CargoGrantService(model, handoff, () => recipient, (_, _, _, cancellation) => login.Task.WaitAsync(cancellation));
        model.Cargo = cargo;
        cargo.Grant(ready.Id);
        Assert.True(cargo.HasActiveJobs, cargo.Messages.Get(ready.Id) ?? cargo.Message);
        Assert.Equal(ProxyError.Busy, Assert.ThrowsAny<ProxyError>(() => model.SaveProxySettings(settings)));
        Assert.Equal(new ProxySettings(), model.ProxySettings);
        cargo.Lock();
        // As in Swift, the account stays busy until its sign-in has really ended, so two never overlap.
        StaTest.PumpUntil(() => !cargo.HasActiveJobs, Patience, "the cancelled grant to end");

        // Nothing is running any more: the same settings are saved.
        Assert.Equal(0, fixture.Lookups);
        model.SaveProxySettings(settings);
        Assert.Equal(settings, model.ProxySettings);
        Assert.Equal(settings, fixture.Stored().ProxySettings);
    });

    [Fact]
    public void TestARouteIsRefusedWhileLockedAndForAnAccountWithoutAPort() => AppTest.Run(() =>
    {
        using var locked = new TestVault(locked: true);
        var id = Guid.NewGuid();
        Assert.True(locked.Model.ProxyProtected(id));
        Assert.Equal(new ProxySettings(), locked.Model.ProxySettings);
        Assert.Equal(ProxyError.Locked, Assert.ThrowsAny<ProxyError>(() => locked.Model.RequireExternalConnection(id)));
        Assert.Equal(ProxyError.Locked, Assert.ThrowsAny<ProxyError>(() => locked.Model.BrowserProxyFor(id)));
        Assert.Equal(ProxyError.Locked, Assert.ThrowsAny<ProxyError>(() => locked.Model.SaveProxySettings(new ProxySettings())));
        // Asking for a clock check while locked does nothing.
        locked.Model.SyncSteamClock();
        AppTest.Drain();
        Assert.False(locked.Model.TimeSynced);

        using var fixture = new ProxyFixture();
        var (model, account) = (fixture.Model, fixture.Account);
        // No proxy at all: every account may connect, directly.
        Assert.False(model.ProxyProtected(account.Id));
        model.RequireExternalConnection(account.Id);
        Assert.Null(model.BrowserProxyFor(account.Id));
        // An account outside a full port range has no route, for the browser and for the helpers alike.
        var settings = new ProxySettings
        {
            Enabled = true, Endpoint = new ProxyEndpoint { Host = "127.0.0.1", Port = "9" }, AccountPorts = new AccountPorts { First = 1, Last = 1 },
        };
        model.SaveProxySettings(settings);
        var second = new Account { DisplayName = "Second", Login = "second" };
        Assert.True(model.Add(second));
        Assert.Equal(ProxyError.PortUnassigned, Assert.ThrowsAny<ProxyError>(() => model.RequireExternalConnection(second.Id)));
        Assert.Equal(ProxyError.PortUnassigned, Assert.ThrowsAny<ProxyError>(() => model.BrowserProxyFor(second.Id)));
        // The backpack helper is not started for it either, and says why.
        model.BackpackUtility.Inspect(second.Id);
        Assert.Equal(ProxyError.PortUnassigned.Message, model.Backpacks.Get(second.Id)?.Message);
        Assert.False(model.BackpackUtility.HasActiveConnections);
    });
}
