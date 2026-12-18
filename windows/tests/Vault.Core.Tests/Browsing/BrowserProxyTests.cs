using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BrowserProxyTests.swift. Every test but the one about Chrome's switches needs
// ProxyFixture (Python) and the managed relay.
[Collection(BrowsingProcessCollection.Name)]
public sealed class BrowserProxyTests
{
    private static SteamNetwork Client(BrowserProxy relay, ProxyFixture fixture)
    {
        var network = new SteamNetwork(fixture.Certificate);
        var settings = new ProxySettings
        {
            Enabled = true,
            Endpoint = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "127.0.0.1", Port = relay.Port.ToString(CultureInfo.InvariantCulture) },
        };
        network.Configure(settings);
        return network;
    }

    [Fact]
    public async Task TestBrowserTunnelSupportsAllSavedProxyKindsAndKeepsTLSAndCredentialsSeparate()
    {
        using var fixture = new ProxyFixture();
        foreach (var kind in new[] { "http", "auth", "https", "socks", "socks_auth" })
        {
            using var relay = new BrowserProxy(fixture.Endpoint(kind), certificateAuthority: fixture.Certificate);
            var network = Client(relay, fixture);
            var (data, response) = await network.Connection().SendAsync(fixture.Request());
            Assert.True(response.StatusCode == 200, kind);
            Assert.True(Encoding.UTF8.GetString(data).Contains("success", StringComparison.Ordinal), kind);
            relay.Stop();
        }
        var requests = fixture.Events.Where(item => item.Is("request")).ToList();
        Assert.Equal(5, requests.Count);
        Assert.All(requests, item => Assert.DoesNotContain("proxy-authorization", item.Text("headers")!.ToLowerInvariant(), StringComparison.Ordinal));
        var socks = fixture.Events.Where(item => item.Is("socks")).ToList();
        Assert.Equal(2, socks.Count);
        Assert.All(socks, item => Assert.True(item.Number("address_type") == 3 && item.Text("host") == "vault-proxy-test.invalid"));
        Assert.DoesNotContain(fixture.Events, item => item.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestRejectBadCredentialsUntrustedHTTPSAndOfflineProxyNeverGoDirect()
    {
        using var fixture = new ProxyFixture();
        foreach (var kind in new[] { "reject", "auth", "socks_auth", "https", "offline" })
        {
            var endpoint = fixture.Endpoint(kind == "offline" ? "http" : kind, password: "incorrect");
            if (kind == "offline") endpoint = endpoint with { Port = "1" };
            using var relay = new BrowserProxy(endpoint); // No fixture CA: HTTPS proxy must fail trust.
            var network = Client(relay, fixture);
            var failure = await Record.ExceptionAsync(() => network.Connection().SendAsync(fixture.Request(sentinel: true)));
            Assert.True(failure is not null, kind);
            relay.Stop();
        }
        Assert.DoesNotContain(fixture.Events, item => item.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestLockClosesActiveTunnelsAndOtherAccountRelayStillWorks()
    {
        using var fixture = new ProxyFixture();
        using var first = new BrowserProxy(fixture.Endpoint("http"));
        using var second = new BrowserProxy(fixture.Endpoint("socks_auth"));
        SteamNetwork network = Client(first, fixture), other = Client(second, fixture);
        var pending = Task.Run(() => network.Connection().SendAsync(fixture.Request("/slow")));
        _ = await fixture.WaitForEventAsync(item => item.Text("request")?.Contains("/slow", StringComparison.Ordinal) == true, attempts: 100, milliseconds: 20);
        first.Stop();
        Assert.True(await Record.ExceptionAsync(() => pending) is not null, "Stopped proxy retained its tunnel");
        Assert.True(await Record.ExceptionAsync(() => network.Connection().SendAsync(fixture.Request(sentinel: true))) is not null, "Stopped proxy accepted a new request");
        var (_, response) = await other.Connection().SendAsync(fixture.Request());
        Assert.Equal(200, response.StatusCode);
        second.Stop();
        Assert.DoesNotContain(fixture.Events, item => item.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestIPv6TargetStaysInsideUpstreamProxy()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(fixture.Endpoint("http"));
        var network = Client(relay, fixture);
        var request = new URLRequest(string.Create(CultureInfo.InvariantCulture, $"https://[::1]:{fixture.Ports["direct6"]}/"));
        var (_, response) = await network.Connection().SendAsync(request);
        Assert.Equal(200, response.StatusCode);
        Assert.DoesNotContain(fixture.Events, item => item.Is("DIRECT_LEAK"));
        relay.Stop();
    }

    [Fact]
    public void TestChromeProxyFlagsHaveNoCredentialsOrDirectFallback()
    {
        const string profile = @"C:\tmp\fixture-account";
        var page = new Uri("https://steamcommunity.com/");
        var args = AccountBrowser.Arguments(profile, null, page, proxyPort: 1234, bridgePort: 4321);
        Assert.Contains("--proxy-server=socks5://127.0.0.1:1234", args);
        Assert.Contains("--proxy-bypass-list=<-loopback>;http://127.0.0.1:4321", args);
        Assert.Contains("--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", args);
        Assert.Contains("--disable-quic", args);
        Assert.Contains("--webrtc-ip-handling-policy=disable_non_proxied_udp", args);
        Assert.DoesNotContain("direct://", string.Concat(args), StringComparison.Ordinal);
        Assert.True(AccountBrowser.MatchesNetwork(args, args));
        Assert.False(AccountBrowser.MatchesNetwork(AccountBrowser.Arguments(profile, null, page), args));
        Assert.False(AccountBrowser.MatchesNetwork(args, AccountBrowser.Arguments(profile, null, page, proxyPort: 1235, bridgePort: 4321)));
    }

    // Bound fixture cleanup so it cannot stall the suite. Chrome's helpers go with it.
    private static void StopTestBrowser(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // It exited between the check and the kill.
        _ = process.WaitForExit(10_000);
    }

    [BrowsingChromeFact]
    public async Task TestRealChromeLoadsPagesAndSubresourcesThroughAuthenticatedProxyAndFailsClosed()
    {
        var chrome = BrowsingTestSupport.Chrome!;
        using var fixture = new ProxyFixture();
        async Task BrowseAsync(BrowserProxy relay, Uri url, ushort? bridgePort, Func<JsonObject, bool> observed)
        {
            var profile = Path.Combine(fixture.Root, "chrome-" + Guid.NewGuid().UuidString());
            var arguments = AccountBrowser.Arguments(profile, null, url, proxyPort: relay.Port, bridgePort: bridgePort);
            var start = new ProcessStartInfo(chrome) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments.Take(arguments.Count - 1)) start.ArgumentList.Add(argument);
            start.ArgumentList.Add("--headless=new");
            start.ArgumentList.Add(url.OriginalString);
            // Only what a desktop program needs, as Vault starts it; Swift passes HOME, USER, LOGNAME, TMPDIR, PATH, LANG, LC_ALL.
            start.Environment.Clear();
            foreach (var (name, value) in ChildEnvironment.FromCurrent(ChildEnvironment.DesktopNames)) start.Environment[name] = value;
            var before = fixture.Events.Count;
            using var process = Process.Start(start)!;
            try
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (fixture.Events.Skip(before).Any(observed)) return;
                    await Task.Delay(100);
                }
                Assert.Fail("Chrome did not complete the local fixture check: " + url.AbsolutePath);
            }
            finally { StopTestBrowser(process); }
        }
        foreach (var kind in new[] { "auth", "socks_auth", "https" })
        {
            using var relay = new BrowserProxy(fixture.Endpoint(kind), certificateAuthority: fixture.Certificate);
            await BrowseAsync(relay, new Uri("http://vault-proxy-test.invalid/browser"), null,
                item => item.Text("request")?.Contains("/complete?resource=ok&candidates=0", StringComparison.Ordinal) == true);
            if (kind == "auth")
            {
                var port = checked((ushort)fixture.Ports["bridge"]);
                await BrowseAsync(relay, new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/browser/capture")), port,
                    item => item.Is("bridge_request"));
            }
            relay.Stop();
        }
        using var rejected = new BrowserProxy(fixture.Endpoint("reject"));
        await BrowseAsync(rejected, new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{fixture.Ports["direct"]}/must-not-connect")), null,
            item => item.Is("connect") && item.Text("kind") == "reject");
        rejected.Stop();
        Assert.DoesNotContain(fixture.Events, item => item.Is("DIRECT_LEAK"));
        Assert.DoesNotContain(fixture.Events, item => item.Is("UDP_LEAK"));
        Assert.Contains(fixture.Events, item => item.Text("request")?.Contains("/asset", StringComparison.Ordinal) == true);
        Assert.All(fixture.Events.Where(item => item.Is("browser_request")),
            item => Assert.DoesNotContain("proxy-authorization", item.Text("headers")!.ToLowerInvariant(), StringComparison.Ordinal));
    }
}
