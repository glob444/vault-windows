using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BrowserProxyAllowListTests.swift. Every test except the one left out needs
// ProxyFixture and the managed relay (Transport/).
//
// Not ported: testAccountBrowsersBlockOnlyPictureAndTrailerHosts. It checks the source of AccountBrowserService
// (Vault.App), which is not ported yet. Its first assertion, the list of media hosts, is covered by
// NetglueBrowserProxyTests.TestSteamMediaHostsAreThePictureAndTrailerHosts.

public class BrowserProxyAllowListTests
{
    // Speak SOCKS directly so URL normalization cannot hide a policy bypass.
    private static byte? ConnectStatus(BrowserProxy relay, byte[] address, ushort port = 443)
    {
        // Generous: a busy PC (the whole suite at once) must not turn a slow answer into a refusal.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveTimeout = 30_000,
            SendTimeout = 30_000,
        };
        try { socket.Connect(new IPEndPoint(IPAddress.Loopback, relay.Port)); }
        catch (SocketException error) { throw new IOException("Could not connect to the relay.", error); }
        void Write(byte[] bytes)
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                var count = socket.Send(bytes, offset, bytes.Length - offset, SocketFlags.None);
                if (count <= 0) throw new IOException("The relay closed the connection.");
                offset += count;
            }
        }
        byte[]? Read(int count)
        {
            var bytes = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                int received;
                try { received = socket.Receive(bytes, offset, count - offset, SocketFlags.None); }
                catch (SocketException) { return null; }
                if (received <= 0) return null;
                offset += received;
            }
            return bytes;
        }
        Write([5, 1, 0]);
        if (Read(2) is not [5, 0]) throw new IOException("The relay refused the SOCKS greeting.");
        Write([5, 1, 0, .. address, (byte)(port >> 8), (byte)(port & 255)]);
        return Read(10)?[1];
    }

    private static byte[] Domain(string host)
    {
        var bytes = Encoding.UTF8.GetBytes(host);
        return [3, (byte)bytes.Length, .. bytes];
    }

    [Fact]
    public void TestSteamHostsMatchExactAndWildcardRulesThroughEveryProxyKind()
    {
        using var fixture = new ProxyFixture();
        string[] hosts = ["steamcommunity.com", "api.steampowered.com", "cm1.steamserver.net", "a.b.steamcontent.com", "API.STEAMPOWERED.COM."];
        foreach (var kind in new[] { "http", "auth", "https", "socks", "socks_auth" })
        {
            using var relay = new BrowserProxy(fixture.Endpoint(kind), certificateAuthority: fixture.Certificate, allowedHosts: BrowserProxy.SteamAllowedHosts);
            try
            {
                Assert.Null(relay.DestinationAudit);
                relay.EnableDestinationAudit();
                foreach (var host in hosts)
                {
                    Assert.True(ConnectStatus(relay, Domain(host)) == 0, $"{kind}: {host}");
                }
                Assert.Equal(hosts, relay.DestinationAudit);
            }
            finally { relay.Stop(); }
        }
        Assert.Equal(25, fixture.Events.Count(e => e.Text("event") is "connect" or "socks"));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public void TestRejectedHostsNeverReachUpstreamAndDoNotPoisonAllowedConnections()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(fixture.Endpoint("http"), allowedHosts: BrowserProxy.SteamAllowedHosts);
        try
        {
            string[] denied = ["example.com", "steampowered.com", "evilsteampowered.com", "api.steampowered.com.evil.test",
                "steamcommunity.com.evil.test", "sub.steamcommunity.com", "127.0.0.1", "localhost"];
            foreach (var host in denied)
            {
                Assert.True(ConnectStatus(relay, Domain(host)) == 2, host);
            }
            Assert.Equal((byte?)2, ConnectStatus(relay, [1, 127, 0, 0, 1]));
            Assert.Equal((byte?)2, ConnectStatus(relay, [4, .. new byte[15], 1]));
            string[] malformed = [".steampowered.com", "a..steampowered.com", "-a.steampowered.com",
                "a-.steampowered.com", "a.steampowered.com..", "api.steampowered.com\0.evil",
                "api.steampowered.com/", "api.steampowered.com\n", new string('a', 64) + ".steampowered.com"];
            foreach (var host in malformed)
            {
                Assert.True(ConnectStatus(relay, Domain(host)) != 0, "Malformed host accepted");
            }
            Assert.True(fixture.Events.Count == 0, "Denied destinations must not contact even the upstream proxy");
            Assert.Equal((byte?)0, ConnectStatus(relay, Domain("api.steampowered.com")));
            Assert.Equal(1, fixture.Events.Count(e => e.Is("connect")));
        }
        finally { relay.Stop(); }
    }

    [Fact]
    public void TestEmptyListDeniesEverythingAndDefaultRemainsUnrestricted()
    {
        using var fixture = new ProxyFixture();
        using var restricted = new BrowserProxy(fixture.Endpoint("http"), allowedHosts: []);
        using var unrestricted = new BrowserProxy(fixture.Endpoint("http"));
        try
        {
            Assert.Equal((byte?)2, ConnectStatus(restricted, Domain("api.steampowered.com")));
            Assert.Empty(fixture.Events);
            Assert.Equal((byte?)0, ConnectStatus(unrestricted, Domain("example.com")));
            Assert.Equal((byte?)0, ConnectStatus(unrestricted, [1, 127, 0, 0, 1]));
        }
        finally { unrestricted.Stop(); restricted.Stop(); }
    }

    [Fact]
    public void TestInvalidRulesFailAtCreationInsteadOfOpeningAnUnrestrictedRelay()
    {
        using var fixture = new ProxyFixture();
        foreach (var rule in new[] { "", "*", "*steamcommunity.com", "https://steamcommunity.com", "steamcommunity.com:443",
                     "steamcommunity.com\nexample.com", "steamcommunity.com\0example.com", ".steamcommunity.com",
                     "a..steamcommunity.com", "-a.steamcommunity.com" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new BrowserProxy(fixture.Endpoint("http"), allowedHosts: [rule]));
        }
    }

    [Fact]
    public void TestBlockedHostsAreRefusedOnAnUnrestrictedRelayWithoutReachingUpstream()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(fixture.Endpoint("http"), blockedHosts: BrowserProxy.SteamMediaHosts);
        try
        {
            Assert.Equal(8, relay.BlockedHosts.Count);
            relay.EnableDestinationAudit();
            foreach (var host in BrowserProxy.SteamMediaHosts.Concat(["SHARED.AKAMAI.STEAMSTATIC.COM", "video.fastly.steamstatic.com."]))
            {
                Assert.True(ConnectStatus(relay, Domain(host)) == 2, host);
            }
            Assert.True(fixture.Events.Count == 0, "Blocked destinations must not contact even the upstream proxy");
            Assert.Equal(Array.Empty<string>(), relay.DestinationAudit);
            // Page code, sign-in, captcha and lookalike names keep the usual route.
            string[] open = ["store.akamai.steamstatic.com", "cdn.akamai.steamstatic.com", "community.fastly.steamstatic.com",
                "avatars.akamai.steamstatic.com", "store.steampowered.com", "js.hcaptcha.com", "steamstatic.com",
                "xshared.akamai.steamstatic.com", "a.shared.akamai.steamstatic.com",
                "shared.akamai.steamstatic.com.evil.test", "example.com"];
            foreach (var host in open)
            {
                Assert.True(ConnectStatus(relay, Domain(host)) == 0, host);
            }
            Assert.Equal((byte?)0, ConnectStatus(relay, [1, 127, 0, 0, 1]));
            Assert.Equal(open.Append("127.0.0.1"), relay.DestinationAudit);
            Assert.Equal(open.Length + 1, fixture.Events.Count(e => e.Is("connect")));
        }
        finally { relay.Stop(); }
    }

    [Fact]
    public void TestBlockedHostsWinOverAllowedHostsAndWildcardsBlockSubdomainsOnly()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(fixture.Endpoint("http"), allowedHosts: ["*.steamstatic.com", "*.steampowered.com"],
            blockedHosts: ["shared.akamai.steamstatic.com", "*.video.steamstatic.com"]);
        try
        {
            foreach (var host in new[] { "shared.akamai.steamstatic.com", "a.video.steamstatic.com", "example.com" })
            {
                Assert.True(ConnectStatus(relay, Domain(host)) == 2, host);
            }
            Assert.Equal((byte?)2, ConnectStatus(relay, [1, 127, 0, 0, 1]));
            Assert.Empty(fixture.Events);
            foreach (var host in new[] { "store.akamai.steamstatic.com", "video.steamstatic.com", "store.steampowered.com" })
            {
                Assert.True(ConnectStatus(relay, Domain(host)) == 0, host);
            }
        }
        finally { relay.Stop(); }
    }

    [Fact]
    public void TestInvalidBlockedRulesFailAtCreationAndOtherRelaysBlockNothing()
    {
        using var fixture = new ProxyFixture();
        foreach (var rule in new[] { "", "*", "https://shared.akamai.steamstatic.com", "shared.akamai.steamstatic.com:443",
                     "shared.akamai.steamstatic.com\nexample.com", "shared.akamai.steamstatic.com\0x", "a..steamstatic.com" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new BrowserProxy(fixture.Endpoint("http"), blockedHosts: [rule]));
        }
        using var plain = new BrowserProxy(fixture.Endpoint("http"));
        try
        {
            Assert.Equal(Array.Empty<string>(), plain.BlockedHosts);
            Assert.Equal((byte?)0, ConnectStatus(plain, Domain("shared.akamai.steamstatic.com")));
        }
        finally { plain.Stop(); }
    }

    [Fact]
    public async Task TestRestrictedRelayStillCarriesEndToEndTLS()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(fixture.Endpoint("socks_auth"), allowedHosts: BrowserProxy.SteamAllowedHosts);
        try
        {
            var network = new SteamNetwork(fixture.Certificate);
            var settings = new ProxySettings
            {
                Enabled = true,
                Endpoint = new ProxyEndpoint { Host = "127.0.0.1", Port = relay.Port.ToString(CultureInfo.InvariantCulture), Kind = ProxyEndpointKind.Socks5 },
            };
            network.Configure(settings);
            var (_, response) = await network.Connection().SendAsync(new URLRequest("https://api.steampowered.com/"));
            Assert.Equal(200, response.StatusCode);
            Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
        }
        finally { relay.Stop(); }
    }

    [Fact]
    public void TestExplicitDirectRelayConnectsOnlyToAnAllowedHost()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(endpoint: null, allowedHosts: ["localhost"]);
        try
        {
            Assert.Equal((byte?)0, ConnectStatus(relay, Domain("localhost"), port: (ushort)fixture.Ports["bridge"]));
            Assert.Equal((byte?)2, ConnectStatus(relay, Domain("example.com")));
            _ = Assert.ThrowsAny<Exception>(() => new BrowserProxy(endpoint: null));
        }
        finally { relay.Stop(); }
    }
}
