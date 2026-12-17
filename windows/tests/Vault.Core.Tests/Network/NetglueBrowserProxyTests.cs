using System.Text;

namespace Vault.Core.Tests;

/// <summary>BrowserProxy over a fake relay: what it hands to the transport, and how it reads and releases it.</summary>
public class NetglueBrowserProxyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static ProxyEndpoint Endpoint(string username = "", string password = "") =>
        new() { Kind = ProxyEndpointKind.Socks5, Host = "proxy.example", Port = "1080", Username = username, Password = password };

    [Fact]
    public void TestTheRelayReceivesTheRouteAndTheRules()
    {
        var relays = new NetglueRelays();
        using var proxy = new BrowserProxy(Endpoint("user", "pass"), "fixture-ca.pem", BrowserProxy.SteamAllowedHosts, ["blocked.example", "*.ads.example"], relays.Create);
        Assert.Equal(1, relays.Calls);
        Assert.Equal("socks5h://proxy.example:1080", relays.Proxy);
        Assert.Equal("user", relays.Username); Assert.Equal("pass", relays.Password);
        Assert.Equal("fixture-ca.pem", relays.CertificateAuthority);
        Assert.Equal("*.steamserver.net\n*.steampowered.com\nsteamcommunity.com\n*.steamcontent.com", relays.AllowedHosts);
        Assert.Equal("blocked.example\n*.ads.example", relays.BlockedHosts);
        Assert.Equal(4242, proxy.Port);
        Assert.Equal(Endpoint("user", "pass"), proxy.Endpoint);
        Assert.Equal(new[] { "blocked.example", "*.ads.example" }, proxy.BlockedHosts);
    }

    [Fact]
    public void TestNoListKeepsRoutingAndAnEmptyListDeniesEverything()
    {
        var relays = new NetglueRelays();
        using (var direct = new BrowserProxy((ProxyEndpoint?)null, null, relays: relays.Create))
        {
            Assert.Equal("", relays.Proxy); Assert.Equal("", relays.Username); Assert.Equal("", relays.Password);
            Assert.Null(relays.AllowedHosts); Assert.Null(relays.BlockedHosts); Assert.Null(relays.CertificateAuthority);
            Assert.Null(direct.Endpoint); Assert.Empty(direct.BlockedHosts);
        }
        using (var denied = new BrowserProxy((ProxyEndpoint?)null, null, allowedHosts: [], blockedHosts: [], relays: relays.Create))
        {
            Assert.Equal("", relays.AllowedHosts);
            Assert.Null(relays.BlockedHosts); // An empty block list blocks nothing.
            Assert.Empty(denied.BlockedHosts);
        }
    }

    [Fact]
    public void TestRulesThatCouldInjectOrTruncateAreRefusedBeforeTheRelayStarts()
    {
        var relays = new NetglueRelays();
        foreach (var rule in new[] { "", "a\nb", "a\rb", "a\0b", "a\r\nb" })
        {
            Assert.Equal(ProxyError.BrowserRelay, Assert.Throws<ProxyError>(() => new BrowserProxy((ProxyEndpoint?)null, null, allowedHosts: ["ok.example", rule], relays: relays.Create)));
            Assert.Equal(ProxyError.BrowserRelay, Assert.Throws<ProxyError>(() => new BrowserProxy((ProxyEndpoint?)null, null, blockedHosts: [rule], relays: relays.Create)));
            Assert.Equal(ProxyError.BrowserRelay, Assert.Throws<ProxyError>(() => new BrowserProxy((CredentialProxyEndpoint?)null, null, allowedHosts: [rule], relays: relays.Create)));
        }
        Assert.Equal(ProxyError.InvalidEndpoint,
            Assert.Throws<ProxyError>(() => new BrowserProxy(Endpoint() with { Host = "" }, null, relays: relays.Create)));
        Assert.Equal(ProxyError.InvalidEndpoint,
            Assert.Throws<ProxyError>(() => new BrowserProxy(Endpoint() with { Password = "secret" }, null, relays: relays.Create)));
        Assert.Equal(0, relays.Calls);
        relays.Fails = true;
        Assert.Equal(ProxyError.BrowserRelay, Assert.Throws<ProxyError>(() => new BrowserProxy(Endpoint(), null, relays: relays.Create)));
        Assert.Equal(ProxyError.BrowserRelay, Assert.Throws<ProxyError>(() => new BrowserProxy((CredentialProxyEndpoint?)null, null, relays: relays.Create)));
    }

    [Fact]
    public void TestACredentialEndpointReachesOnlyTheRelay()
    {
        var relays = new NetglueRelays();
        using var endpoint = new CredentialProxyEndpoint(ProxyEndpointKind.Https, "proxy.example", 443,
            new CredentialBytes(Encoding.UTF8.GetBytes("user")), new CredentialBytes(Encoding.UTF8.GetBytes("pass")));
        using (var proxy = new BrowserProxy(endpoint, "fixture-ca.pem", [], relays.Create))
        {
            Assert.Equal("https://proxy.example:443", relays.Proxy);
            Assert.Equal("user", relays.Username); Assert.Equal("pass", relays.Password);
            Assert.Equal("fixture-ca.pem", relays.CertificateAuthority);
            Assert.Equal("", relays.AllowedHosts);
            Assert.Null(relays.BlockedHosts);
            // Never populate the legacy string endpoint.
            Assert.Null(proxy.Endpoint);
            Assert.Empty(proxy.BlockedHosts);
            Assert.Equal(4242, proxy.Port);
        }
        // The caller keeps its endpoint: the proxy erased only its own copy.
        Assert.Equal("user", endpoint.Username.WithBytes(span => Encoding.UTF8.GetString(span)));
        using (var direct = new BrowserProxy((CredentialProxyEndpoint?)null, null, relays: relays.Create))
        {
            Assert.Equal("", relays.Proxy); Assert.Equal("", relays.Username); Assert.Equal("", relays.Password);
            Assert.Null(relays.AllowedHosts);
        }
        endpoint.Zeroize();
        var calls = relays.Calls;
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(() => new BrowserProxy(endpoint, null, relays: relays.Create)));
        Assert.Equal(calls, relays.Calls);
    }

    [Fact]
    public void TestTheDestinationAuditIsSplitAndBoundedAsSwiftsBuffer()
    {
        var relays = new NetglueRelays();
        using var proxy = new BrowserProxy((ProxyEndpoint?)null, null, relays: relays.Create);
        Assert.False(relays.Relay.AuditEnabled);
        proxy.EnableDestinationAudit();
        Assert.True(relays.Relay.AuditEnabled);
        relays.Relay.Destinations = null;
        Assert.Null(proxy.DestinationAudit);
        relays.Relay.Destinations = "";
        Assert.Equal(Array.Empty<string>(), proxy.DestinationAudit);
        relays.Relay.Destinations = "steamcommunity.com:443\n\nstore.steampowered.com:443\n";
        Assert.Equal(new[] { "steamcommunity.com:443", "store.steampowered.com:443" }, proxy.DestinationAudit);
        // Swift splits Characters: "\r\n" is one, so it does not separate; a C string ends at its first zero.
        relays.Relay.Destinations = "a\r\nb\nc\n\n";
        Assert.Equal(new[] { "a\r\nb", "c" }, proxy.DestinationAudit);
        relays.Relay.Destinations = "a\nb\0c\nd";
        Assert.Equal(new[] { "a", "b" }, proxy.DestinationAudit);
        relays.Relay.Destinations = "\0a";
        Assert.Equal(Array.Empty<string>(), proxy.DestinationAudit);
        // 16 KiB including the terminating zero: 16383 bytes of text fit, 16384 do not.
        relays.Relay.Destinations = new string('a', 16_383);
        Assert.Single(proxy.DestinationAudit!);
        relays.Relay.Destinations = new string('a', 16_384);
        Assert.Null(proxy.DestinationAudit);
        relays.Relay.Destinations = new string('é', 8_192); // 16384 bytes of UTF-8 in 8192 characters.
        Assert.Null(proxy.DestinationAudit);
    }

    [Fact]
    public async Task TestStopCancelsAndDisposeReleasesTheRelayOnce()
    {
        var relays = new NetglueRelays();
        var proxy = new BrowserProxy((ProxyEndpoint?)null, null, relays: relays.Create);
        proxy.Stop();
        Assert.Equal(1, relays.Relay.CancelCount);
        Assert.Equal(0, relays.Relay.DisposeCount);
        proxy.Dispose();
        await relays.Relay.Disposed.Task.WaitAsync(Timeout);
        Assert.Equal(2, relays.Relay.CancelCount);
        proxy.Dispose();
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref relays.Relay.DisposeCount));
        Assert.Equal(2, relays.Relay.CancelCount);
    }

    [Fact]
    public void TestSteamHostLists()
    {
        Assert.Equal(new[] { "*.steamserver.net", "*.steampowered.com", "steamcommunity.com", "*.steamcontent.com" }, BrowserProxy.SteamAllowedHosts);
        Assert.Equal(new[]
        {
            "shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", "shared.cloudflare.steamstatic.com", "shared.steamstatic.com",
            "video.akamai.steamstatic.com", "video.fastly.steamstatic.com", "video.cloudflare.steamstatic.com", "video.steamstatic.com",
        }, BrowserProxy.SteamMediaHosts);
    }
}
