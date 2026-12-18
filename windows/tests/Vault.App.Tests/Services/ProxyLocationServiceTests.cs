using System.IO;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// Port of Tests/VaultAppTests/ProxyLocationServiceTests.swift. Where the Swift tests sleep for a fixed time
/// and then look, these wait for the state they expect, with a timeout that fails the test.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class ProxyLocationServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly BrowserLocale Germany = BrowserLocale.Create("DE", "Europe/Berlin")!;
    private static readonly BrowserLocale France = BrowserLocale.Create("FR", "Europe/Paris")!;

    private static (ProxyLocationService Service, string File) Service(TempDirectory root)
    {
        var file = Path.Combine(root.Path, "Proxy Locations.json");
        var service = new ProxyLocationService(file)
        {
            MakeRelay = endpoint => new BrowserProxy(endpoint, allowedHosts: ["vault-proxy-test.invalid"]),
        };
        return (service, file);
    }

    private static (ProxySettings Settings, ProxyEndpoint Endpoint) Settings(string username = "user-country-de")
    {
        var settings = new ProxySettings
        {
            Enabled = true,
            Endpoint = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "proxy.example", Port = "1080", Username = username, Password = "secret" },
        };
        return (settings, settings.Endpoint);
    }

    private static void Settle(ProxyLocationService service, ProxyEndpoint endpoint) =>
        StaTest.PumpUntil(() => service.StateFor(endpoint) is not ProxyLocationService.State.Checking, Patience, "the location check to end");

    private static void Idle(ProxyLocationService service) =>
        StaTest.PumpUntil(() => service.Busy.IsEmpty, Patience, "every location check to end");

    [Fact]
    public void TestSavingAProxyFindsItsCountryOnceAndOpeningNeverLooksItUp() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        var (service, file) = Service(root);
        using var owned = service;
        var calls = 0;
        service.Lookup = (_, _) =>
        {
            calls += 1;
            return Task.FromResult<BrowserLocale?>(Germany);
        };
        var (proxy, endpoint) = Settings();
        service.Refresh(proxy);
        Assert.Equal(new ProxyLocationService.State.Checking(), service.StateFor(endpoint));
        Settle(service, endpoint);
        Assert.Equal(new ProxyLocationService.State.Found(Germany), service.StateFor(endpoint));
        var opened = await service.LocaleAsync(endpoint);
        Assert.Equal(Germany, opened);
        service.Refresh(proxy);
        AppTest.Drain();
        Assert.True(calls == 1, "A known proxy is not checked again on open or refresh");
        // Survives a restart of Vault.
        using var reopened = new ProxyLocationService(file)
        {
            Lookup = (_, _) =>
            {
                Assert.Fail("Must use the saved result");
                return Task.FromResult<BrowserLocale?>(null);
            },
        };
        var again = await reopened.LocaleAsync(endpoint);
        Assert.Equal(Germany, again);
    });

    [Fact]
    public void TestOpeningDuringACheckWaitsForItAndUnknownProxyDoesNotBlock() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        var (service, _) = Service(root);
        using var owned = service;
        // Swift's lookup sleeps 50 ms; this one answers only once the opening is waiting for it.
        var answer = new TaskCompletionSource<BrowserLocale?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Lookup = (_, _) => answer.Task;
        var (proxy, endpoint) = Settings();
        service.Refresh(proxy);
        var waiting = service.LocaleAsync(endpoint);
        AppTest.Drain();
        Assert.False(waiting.IsCompleted, "Opening waits for the check that is running");
        answer.SetResult(Germany);
        Assert.Equal(Germany, await waiting);

        var (_, unknown) = Settings(username: "user-country-fr");
        service.Lookup = async (_, stop) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stop); // Still running when the test ends; the service's Dispose stops it.
            return null;
        };
        var none = service.LocaleAsync(unknown);
        Assert.True(none.IsCompleted, "An unchecked proxy opens at once and is checked in the background");
        Assert.Null(await none);
        Assert.Equal(new ProxyLocationService.State.Checking(), service.StateFor(unknown));
    });

    [Fact]
    public void TestFailedRecheckKeepsTheEarlierCountry() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var (service, _) = Service(root);
        using var owned = service;
        service.Lookup = (_, _) => Task.FromResult<BrowserLocale?>(Germany);
        var (proxy, endpoint) = Settings();
        service.Refresh(proxy);
        Settle(service, endpoint);
        service.Lookup = (_, _) => Task.FromResult<BrowserLocale?>(null);
        service.Refresh(proxy, force: [endpoint]);
        Assert.True(service.IsChecking(endpoint), "A recheck shows as running");
        StaTest.PumpUntil(() => !service.IsChecking(endpoint), Patience, "the recheck to end");
        Assert.False(service.IsChecking(endpoint));
        Assert.Equal(new ProxyLocationService.State.Found(Germany), service.StateFor(endpoint));

        var (other, otherEndpoint) = Settings(username: "user-country-fr");
        service.Refresh(other);
        Settle(service, otherEndpoint);
        Assert.Equal(new ProxyLocationService.State.Failed(), service.StateFor(otherEndpoint));
    });

    [Fact]
    public void TestAnAccountPortIsLocatedBeforeItsBrowserOpensAndARecentResultIsReused() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        var (service, _) = Service(root);
        using var owned = service;
        var calls = 0;
        service.Lookup = async (_, _) =>
        {
            calls += 1;
            await Task.Yield(); // Swift sleeps 30 ms here: the answer is not there at once.
            return Germany;
        };
        var (proxy, endpoint) = Settings();
        endpoint = endpoint with { Port = "10007" }; // An account's own port is not among the saved proxies.
        var first = await service.CurrentLocaleAsync(endpoint);
        Assert.True(Equals(Germany, first), "Opening waits for the location instead of using this PC's");
        var again = await service.CurrentLocaleAsync(endpoint);
        Assert.Equal(Germany, again);
        Assert.Equal(1, calls);
        // "Check again" on the account's Network tab reaches it as well.
        service.Lookup = (_, _) =>
        {
            calls += 1;
            return Task.FromResult<BrowserLocale?>(France);
        };
        service.Refresh(proxy, force: [endpoint]);
        Assert.True(service.IsChecking(endpoint));
        Idle(service);
        Assert.Equal(new ProxyLocationService.State.Found(France), service.StateFor(endpoint));
        Assert.True(calls == 2 + 1, "The saved global proxy is located once too");
        // A slow exit that misses one check is asked a second time.
        var other = endpoint with { Port = "10008" };
        calls = 0;
        service.Lookup = (_, _) =>
        {
            calls += 1;
            return Task.FromResult(calls == 1 ? null : Germany);
        };
        var retried = await service.CurrentLocaleAsync(other);
        Assert.Equal(Germany, retried);
        Assert.Equal(2, calls);
        // Two failures give up: nothing for a port never located.
        other = other with { Port = "10009" };
        calls = 0;
        service.Lookup = (_, _) =>
        {
            calls += 1;
            return Task.FromResult<BrowserLocale?>(null);
        };
        var unknown = await service.CurrentLocaleAsync(other);
        Assert.Null(unknown);
        Assert.Equal(2, calls);
        Assert.Equal(new ProxyLocationService.State.Failed(), service.StateFor(other));
    });

    [Fact]
    public void TestLockIgnoresAResultThatArrivesLate() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var (service, file) = Service(root);
        using var owned = service;
        // Swift's lookup sleeps 100 ms and then answers. This one answers when the test says so, after the
        // lock, and does not look at the cancellation: the answer does arrive, late.
        var late = new TaskCompletionSource<BrowserLocale?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = false;
        var answered = false;
        service.Lookup = async (_, _) =>
        {
            asked = true;
            var locale = await late.Task;
            answered = true;
            return locale;
        };
        var (proxy, endpoint) = Settings();
        service.Refresh(proxy);
        StaTest.PumpUntil(() => asked, Patience, "the lookup to start");
        service.Lock();
        Assert.Null(service.StateFor(endpoint));
        late.SetResult(France);
        StaTest.PumpUntil(() => answered, Patience, "the late answer");
        AppTest.Drain();
        Assert.Null(service.StateFor(endpoint));
        Assert.False(service.IsChecking(endpoint));
        Assert.False(File.Exists(file));
    });

    // Windows additions.

    [Fact]
    public void TestLockCancelsTheLookupItLeavesBehindAndTheNextCheckStartsFresh() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var (service, _) = Service(root);
        using var owned = service;
        var cancelled = false;
        service.Lookup = async (_, stop) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stop); }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
            return France;
        };
        var (proxy, endpoint) = Settings();
        service.Refresh(proxy);
        StaTest.PumpUntil(() => service.IsChecking(endpoint), Patience, "the check to start");
        AppTest.Drain();
        service.Lock();
        StaTest.PumpUntil(() => cancelled, Patience, "the lookup to be cancelled by the lock");
        AppTest.Drain();
        Assert.Null(service.StateFor(endpoint));

        service.Lookup = (_, _) => Task.FromResult<BrowserLocale?>(Germany);
        service.Refresh(proxy);
        Settle(service, endpoint);
        Assert.Equal(new ProxyLocationService.State.Found(Germany), service.StateFor(endpoint));
    });

    [Fact]
    public void TestARelayThatCannotStartIsAFailedCheckAndEndpointsSkipInvalidAndRepeatedProxies() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var (service, _) = Service(root);
        using var owned = service;
        service.MakeRelay = _ => throw ProxyError.BrowserRelay;
        service.Lookup = (_, _) =>
        {
            Assert.Fail("No relay, no lookup");
            return Task.FromResult<BrowserLocale?>(null);
        };
        var (proxy, endpoint) = Settings();
        service.Refresh(proxy);
        Assert.Equal(new ProxyLocationService.State.Failed(), service.StateFor(endpoint));
        Assert.False(service.IsChecking(endpoint));

        var first = Guid.Parse("00000000-0000-0000-0000-000000000001").UuidString();
        var second = Guid.Parse("00000000-0000-0000-0000-000000000002").UuidString();
        var third = Guid.Parse("00000000-0000-0000-0000-000000000003").UuidString();
        var custom = endpoint with { Username = "user-country-fr" };
        var settings = proxy with
        {
            Accounts = new Dictionary<string, AccountProxyRule>
            {
                [third] = new() { Mode = AccountProxyRuleMode.Custom, Endpoint = endpoint }, // The global proxy again.
                [second] = new() { Mode = AccountProxyRuleMode.Custom, Endpoint = new ProxyEndpoint { Host = "", Port = "1" } }, // Not valid.
                [first] = new() { Mode = AccountProxyRuleMode.Custom, Endpoint = custom },
                [Guid.NewGuid().UuidString()] = new() { Mode = AccountProxyRuleMode.Direct, Endpoint = custom with { Username = "unused" } },
            }.ToValueDictionary(),
        };
        Assert.Equal<IEnumerable<ProxyEndpoint>>([endpoint, custom], ProxyLocationService.Endpoints(settings));
        Assert.Empty(ProxyLocationService.Endpoints(settings with { Enabled = false, Accounts = ValueDictionary<string, AccountProxyRule>.Empty }));
    });
}
