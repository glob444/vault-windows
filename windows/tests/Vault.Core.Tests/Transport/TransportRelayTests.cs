using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using static Vault.Core.Tests.TransportScenarios;
using static Vault.Core.Tests.TransportTesting;

namespace Vault.Core.Tests;

/// <summary>
/// <see cref="IVaultBrowserProxy"/>: a test plays the browser on the relay's loopback port, and the Python fixture
/// or an in-process server plays the account's upstream proxy.
/// </summary>
[Collection(TransportEngineCollection.Name)]
public sealed class TransportRelayTests(TransportFixture fixture, TransportCertificates certificates)
    : IClassFixture<TransportFixture>, IClassFixture<TransportCertificates>
{
    private const string FixtureHost = "vault-proxy-test.invalid";
    private const string Established = "HTTP/1.1 200 Connection established\r\n\r\n";
    private static readonly byte[] Granted = [5, 0, 0, 1, 127, 0, 0, 1, 0, 0];

    private static byte[] Refusal(byte status) => [5, status, 0, 1, 127, 0, 0, 1, 0, 0];

    private static ManagedBrowserProxy Relay(string proxy, string? allowed = null, string? blocked = null, string user = "", string password = "",
        string? authority = null) =>
        Assert.IsType<ManagedBrowserProxy>(VaultTransport.CreateBrowserProxy(proxy, Bytes(user), Bytes(password), authority, allowed, blocked));

    /// <summary>Disposes the relay and checks that it has left nothing behind.</summary>
    private static async Task EndAsync(ManagedBrowserProxy relay)
    {
        relay.Dispose();
        await relay.Drained.WaitAsync(Patience);
        Assert.Equal(0, relay.ConnectionCount);
        Assert.True(relay.Erased);
        Assert.Null(relay.Fault);
    }

    private static string Socks(TransportTestServer server) => $"socks5h://127.0.0.1:{server.Port}";
    private static string Http(TransportTestServer server) => $"http://127.0.0.1:{server.Port}";

    private static byte[] Named(string host, int port) =>
        [5, 1, 0, 3, (byte)host.Length, .. Encoding.Latin1.GetBytes(host), (byte)(port >> 8), (byte)port];

    private static byte[] NameWithoutPort(string host) => [5, 1, 0, 3, (byte)host.Length, .. Encoding.Latin1.GetBytes(host)];

    private static byte[] Addressed(string address, int port)
    {
        var parsed = IPAddress.Parse(address);
        return [5, 1, 0, (byte)(parsed.AddressFamily == AddressFamily.InterNetwork ? 1 : 4), .. parsed.GetAddressBytes(), (byte)(port >> 8), (byte)port];
    }

    /// <summary>The browser's side of the handshake: no authentication, then <paramref name="request"/>. Returns the ten reply bytes.</summary>
    private static async Task<(NetworkStream Stream, byte[] Reply)> AskAsync(ManagedBrowserProxy relay, byte[] request)
    {
        var stream = await ConnectAsync(relay.Port);
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        Assert.Equal(new byte[] { 5, 0 }, await ReadExactAsync(stream, 2, default).WaitAsync(Patience));
        await stream.WriteAsync(request);
        return (stream, await ReadExactAsync(stream, 10, default).WaitAsync(Patience));
    }

    private static async Task<NetworkStream> OpenAsync(ManagedBrowserProxy relay, byte[] request)
    {
        var (stream, reply) = await AskAsync(relay, request);
        Assert.Equal(Granted, reply);
        return stream;
    }

    private static Task<NetworkStream> OpenAsync(ManagedBrowserProxy relay, string host, int port = 443) => OpenAsync(relay, Named(host, port));

    /// <summary>The relay answers with <paramref name="status"/> and closes the connection.</summary>
    private static async Task RefusedAsync(ManagedBrowserProxy relay, byte[] request, byte status)
    {
        var (stream, reply) = await AskAsync(relay, request);
        await using (stream)
        {
            Assert.Equal(Refusal(status), reply);
            Assert.Empty(await ReadToEndAsync(stream));
        }
    }

    private static async Task RoundTripAsync(Stream stream, string text)
    {
        var sent = Bytes(text);
        await stream.WriteAsync(sent);
        Assert.Equal(text, Encoding.UTF8.GetString(await ReadExactAsync(stream, sent.Length, default).WaitAsync(Patience)));
    }

    private static string Text(JsonObject item, string name) => item[name]!.GetValue<string>();

    // ---------------------------------------------------------------------------------------------------------
    // Creation
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", null, null)]                                  // A direct upstream exists only with an allow list.
    [InlineData("socks5://127.0.0.1:1080", null, null)]           // Would resolve names on this PC.
    [InlineData("socks4://127.0.0.1:1080", null, null)]
    [InlineData("HTTP://127.0.0.1:1080", null, null)]
    [InlineData("127.0.0.1:1080", null, null)]
    [InlineData("http://127.0.0.1:1080", "not a host", null)]
    [InlineData("http://127.0.0.1:1080", "example.com\n", null)]  // An empty last rule.
    [InlineData("http://127.0.0.1:1080", "\nexample.com", null)]
    [InlineData("http://127.0.0.1:1080", "*", null)]
    [InlineData("http://127.0.0.1:1080", "*.", null)]
    [InlineData("http://127.0.0.1:1080", "127.0.0.1", null)]      // An address is not a name to authorize.
    [InlineData("http://127.0.0.1:1080", "example.com", "")]      // An empty block list would read as "nothing blocked".
    [InlineData("http://127.0.0.1:1080", null, "")]
    [InlineData("http://127.0.0.1:1080", null, "under_score.example")]
    [InlineData("", "example.com", "")]
    public void ARelayIsNotCreatedFromWhatTheCFileRefuses(string proxy, string? allowed, string? blocked) =>
        Assert.Null(VaultTransport.CreateBrowserProxy(proxy, default, default, null, allowed, blocked));

    [Fact]
    public void ARelayIsNotCreatedWithCredentialsACStringCouldNotHold()
    {
        Assert.Null(VaultTransport.CreateBrowserProxy("http://127.0.0.1:1080", "us\0er"u8, "password"u8, null, null, null));
        Assert.Null(VaultTransport.CreateBrowserProxy("http://127.0.0.1:1080", "user"u8, "pass\0word"u8, null, null, null));
    }

    [Fact]
    public async Task EveryRelayListensOnItsOwnLoopbackPort()
    {
        var first = Relay("http://127.0.0.1:1080");
        var second = Relay("", allowed: "example.com");
        var third = Relay("https://proxy.example:443", allowed: "", blocked: "ads.example\n*.ads.example", user: "user", password: "secret");

        Assert.NotEqual(0, first.Port);
        Assert.Equal(3, new[] { first.Port, second.Port, third.Port }.Distinct().Count());
        foreach (var relay in new[] { first, second, third })
        {
            await using (var stream = await ConnectAsync(relay.Port))
            {
                await stream.WriteAsync(new byte[] { 5, 1, 0 });
                Assert.Equal(new byte[] { 5, 0 }, await ReadExactAsync(stream, 2, default).WaitAsync(Patience));
            }
            await EndAsync(relay);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // The browser's side of SOCKS5
    // ---------------------------------------------------------------------------------------------------------

    private static readonly byte[] NoAuthentication = [5, 1, 0];
    private static readonly byte[] Accepted = [5, 0];

    // What the browser sends, message by message, and everything the relay says before it closes the connection.
    // Each case sends exactly the bytes the relay reads before it gives up.
    private static readonly Dictionary<string, (byte[][] Sent, byte[] Expected)> BadBrowsers = new()
    {
        ["SOCKS4"] = ([[4, 1]], []),
        ["a greeting without methods"] = ([[5, 0]], []),
        ["only user name and password offered"] = ([[5, 1, 2]], [5, 255]),
        ["only GSS-API and user name and password offered"] = ([[5, 2, 1, 2]], [5, 255]),
        ["another version in the request"] = ([NoAuthentication, [4, 1, 0, 3]], Accepted),
        ["a reserved byte that is not zero"] = ([NoAuthentication, [5, 1, 1, 3]], Accepted),
        ["BIND"] = ([NoAuthentication, [5, 2, 0, 1]], [.. Accepted, .. Refusal(7)]),
        ["UDP ASSOCIATE"] = ([NoAuthentication, [5, 3, 0, 1]], [.. Accepted, .. Refusal(7)]),
        ["an unknown command"] = ([NoAuthentication, [5, 0, 0, 3]], [.. Accepted, .. Refusal(7)]),
        ["an unknown address type"] = ([NoAuthentication, [5, 1, 0, 2]], [.. Accepted, .. Refusal(8)]),
        ["an empty name"] = ([NoAuthentication, [5, 1, 0, 3, 0]], Accepted),
        ["an underscore in the name"] = ([NoAuthentication, NameWithoutPort("under_score.example")], Accepted),
        ["a port in the name"] = ([NoAuthentication, NameWithoutPort("example.com:80")], Accepted),
        ["a path in the name"] = ([NoAuthentication, NameWithoutPort("example.com/path")], Accepted),
        ["a user in the name"] = ([NoAuthentication, NameWithoutPort("user@example.com")], Accepted),
        ["brackets in the name"] = ([NoAuthentication, NameWithoutPort("[::1]")], Accepted),
        ["a blank in the name"] = ([NoAuthentication, NameWithoutPort("exa mple.com")], Accepted),
        ["a NUL in the name"] = ([NoAuthentication, NameWithoutPort("example.com\0.evil.example")], Accepted),
        ["a line break in the name"] = ([NoAuthentication, NameWithoutPort("example.com\r\nHost: evil.example")], Accepted),
        ["a byte above ASCII in the name"] = ([NoAuthentication, NameWithoutPort("caf\u00E9.example")], Accepted),
        ["port zero with a name"] = ([NoAuthentication, Named("example.com", 0)], Accepted),
        ["port zero with an address"] = ([NoAuthentication, Addressed("127.0.0.1", 0)], Accepted),
    };

    public static IEnumerable<object[]> BadBrowserNames => BadBrowsers.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(BadBrowserNames))]
    public async Task ABrowserThatSpeaksBadSocksIsDroppedBeforeAnyUpstreamConnection(string name)
    {
        var (sent, expected) = BadBrowsers[name];
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream));
        relay.EnableDestinationAudit();
        await using (var stream = await ConnectAsync(relay.Port))
        {
            foreach (var message in sent) await stream.WriteAsync(message);
            Assert.Equal(expected, await ReadToEndAsync(stream));
        }

        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the connection");
        Assert.Equal(0, upstream.Accepted);
        Assert.Equal("", relay.CopyDestinations());
        await EndAsync(relay);
    }

    [Fact]
    public async Task NoAuthenticationIsTakenFromAnywhereAmongTheOfferedMethods()
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream));
        await using (var stream = await ConnectAsync(relay.Port))
        {
            await stream.WriteAsync(new byte[] { 5, 3, 2, 1, 0 });
            Assert.Equal(Accepted, await ReadExactAsync(stream, 2, default).WaitAsync(Patience));
            await stream.WriteAsync(Named("example.com", 443));
            Assert.Equal(Granted, await ReadExactAsync(stream, 10, default).WaitAsync(Patience));
            await RoundTripAsync(stream, "through");
        }
        await EndAsync(relay);
    }

    [Fact]
    public async Task AHandshakeThatArrivesByteByByteIsRead()
    {
        List<SocksRequest> requests = [];
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync, requests));
        var relay = Relay(Socks(upstream));
        await using (var stream = await ConnectAsync(relay.Port))
        {
            foreach (var value in NoAuthentication) await stream.WriteAsync(new[] { value });
            Assert.Equal(Accepted, await ReadExactAsync(stream, 2, default).WaitAsync(Patience));
            foreach (var value in Named("slow.example", 8443)) await stream.WriteAsync(new[] { value });
            Assert.Equal(Granted, await ReadExactAsync(stream, 10, default).WaitAsync(Patience));
            await RoundTripAsync(stream, "through");
        }
        Assert.Equal(("slow.example", 8443), (Assert.Single(requests).Host, requests[0].Port));
        await EndAsync(relay);
    }

    [Fact]
    public async Task ABrowserThatLeavesDuringTheHandshakeLeavesNothingBehind()
    {
        var proceed = Signal();
        var asked = Signal();
        await using var upstream = new TransportTestServer(async (stream, token) =>
        {
            _ = await ReadHeadAsync(stream, token);
            _ = asked.TrySetResult();
            await proceed.Task.WaitAsync(token);
            await stream.WriteAsync(Latin1(Established), token);
            await UntilClosedAsync(stream, token);
        });
        var relay = Relay(Http(upstream));

        (await ConnectAsync(relay.Port)).Dispose();
        await using (var stream = await ConnectAsync(relay.Port)) await stream.WriteAsync(new byte[] { 5 });
        await using (var stream = await ConnectAsync(relay.Port))
        {
            await stream.WriteAsync(NoAuthentication);
            Assert.Equal(Accepted, await ReadExactAsync(stream, 2, default).WaitAsync(Patience));
            await stream.WriteAsync(new byte[] { 5, 1, 0, 3, 11, (byte)'e', (byte)'x' });
        }
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the three connections");
        Assert.Equal(0, upstream.Accepted);

        // Gone while the upstream proxy is still thinking: the tunnel is closed as soon as it stands.
        await using (var stream = await ConnectAsync(relay.Port))
        {
            await stream.WriteAsync(NoAuthentication);
            Assert.Equal(Accepted, await ReadExactAsync(stream, 2, default).WaitAsync(Patience));
            await stream.WriteAsync(Named("example.com", 443));
            await asked.Task.WaitAsync(Patience);
        }
        _ = proceed.TrySetResult();
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the fourth connection");
        await upstream.WhenIdleAsync();
        await EndAsync(relay);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Host rules
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task HostRulesAreAppliedBeforeAnyUpstreamConnection()
    {
        List<SocksRequest> requests = [];
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync, requests));
        var relay = Relay(Socks(upstream), allowed: "allowed.example\n*.wild.example", blocked: "bad.wild.example\n*.worse.wild.example");
        relay.EnableDestinationAudit();

        string[] refused =
        [
            "other.example", "wild.example", "bad.wild.example", "BAD.Wild.Example.", "x.worse.wild.example", "allowed.example.evil.example",
            "notallowed.example", "xallowed.example", "127.0.0.1", "2130706433", "localhost", "allowed..example", "-allowed.example",
        ];
        foreach (var host in refused) await RefusedAsync(relay, Named(host, 443), 2);
        // An address gives no name to authorize, whatever it is.
        await RefusedAsync(relay, Addressed("127.0.0.1", 443), 2);
        await RefusedAsync(relay, Addressed("::1", 443), 2);
        Assert.Equal(0, upstream.Accepted);
        Assert.Equal("", relay.CopyDestinations());

        string[] granted = ["allowed.example", "Allowed.Example.", "sub.wild.example", "a.b.WILD.example", "worse.wild.example"];
        foreach (var host in granted)
        {
            await using var stream = await OpenAsync(relay, host, 8443);
            await RoundTripAsync(stream, "hello " + host);
        }
        // The upstream proxy is given each name as the browser wrote it.
        Assert.Equal(granted, requests.Select(request => request.Host));
        Assert.All(requests, request => Assert.Equal((3, 8443), ((int)request.AddressType, request.Port)));
        Assert.Equal(string.Concat(granted.Select(host => host + "\n")), relay.CopyDestinations());
        await EndAsync(relay);
    }

    [Fact]
    public async Task ABlockListAppliesToAnUnrestrictedRelayAndOnlyToNames()
    {
        List<SocksRequest> requests = [];
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync, requests));
        var relay = Relay(Socks(upstream), blocked: "ads.example\n*.ads.example");

        foreach (var host in new[] { "ads.example", "x.ads.example", "X.Y.ADS.EXAMPLE", "ads.example." }) await RefusedAsync(relay, Named(host, 443), 2);
        Assert.Equal(0, upstream.Accepted);

        (await OpenAsync(relay, "example")).Dispose();
        (await OpenAsync(relay, "notads.example")).Dispose();
        (await OpenAsync(relay, Addressed("10.1.2.3", 80))).Dispose();
        (await OpenAsync(relay, Addressed("2001:db8::1", 80))).Dispose();
        Assert.Equal(new[] { (3, "example"), (3, "notads.example"), (1, "10.1.2.3"), (4, "2001:db8::1") },
            requests.Select(request => ((int)request.AddressType, request.Host)));
        await EndAsync(relay);
    }

    [Fact]
    public async Task AnEmptyAllowListRefusesEverything()
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream), allowed: "");

        await RefusedAsync(relay, Named("example.com", 443), 2);
        await RefusedAsync(relay, Addressed("127.0.0.1", 443), 2);
        Assert.Equal(0, upstream.Accepted);
        await EndAsync(relay);
    }

    [Fact]
    public async Task ADirectRelayConnectsOnlyToAllowedNames()
    {
        await using var target = new TransportTestServer(EchoAsync);
        var relay = Relay("", allowed: "localhost");

        await using (var stream = await OpenAsync(relay, "localhost", target.Port)) await RoundTripAsync(stream, "direct");
        await RefusedAsync(relay, Named("example.com", target.Port), 2);
        await RefusedAsync(relay, Addressed("127.0.0.1", target.Port), 2);
        Assert.Equal(1, target.Accepted);
        await EndAsync(relay);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Upstream
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("http", false)]
    [InlineData("https", false)]
    [InlineData("socks", false)]
    [InlineData("auth", true)]
    [InlineData("socks_auth", true)]
    public async Task ATransferThroughTheRelayLeavesThroughTheAccountsProxy(string kind, bool credentials)
    {
        var user = credentials ? TransportFixture.User : "";
        var password = credentials ? TransportFixture.Password : "";
        var relay = Relay(fixture.Proxy(kind), user: user, password: password, authority: fixture.Certificate);
        relay.EnableDestinationAudit();
        var path = "/relayed-" + kind;
        var result = await SendAsync("https://" + FixtureHost + path, $"socks5h://127.0.0.1:{relay.Port}", authority: fixture.Certificate);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("{\"success\":true,\"conf\":[]}", result.Text);
        _ = Assert.Single(fixture.Events("request"), item => Text(item, "request") == $"GET {path} HTTP/1.1");
        if (kind.StartsWith("socks", StringComparison.Ordinal))
        {
            var seen = fixture.Events("socks").Last(item => Text(item, "kind") == kind);
            Assert.Equal((FixtureHost, 443, 3), (Text(seen, "host"), seen["port"]!.GetValue<int>(), seen["address_type"]!.GetValue<int>()));
        }
        else
        {
            var seen = fixture.Events("connect").Last(item => Text(item, "kind") == kind);
            Assert.Equal($"CONNECT {FixtureHost}:443 HTTP/1.1\r\nHost: {FixtureHost}:443\r\nProxy-Authorization: Basic " +
                         Convert.ToBase64String(Bytes(user + ":" + password)) + "\r\nProxy-Connection: Keep-Alive\r\n\r\n", Text(seen, "headers"));
        }
        Assert.Equal(FixtureHost + "\n", relay.CopyDestinations());
        Assert.Empty(fixture.Events("DIRECT_LEAK"));
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the finished connection");
        await EndAsync(relay);
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("socks_auth")]
    public async Task WrongUpstreamCredentialsAreAGeneralFailureForTheBrowser(string kind)
    {
        var relay = Relay(fixture.Proxy(kind), user: TransportFixture.User, password: "wrong", authority: fixture.Certificate);
        var path = "/relay-refused-" + kind;
        var result = await SendAsync("https://" + FixtureHost + path, $"socks5h://127.0.0.1:{relay.Port}", authority: fixture.Certificate);

        Assert.Equal(97, result.Code);
        Assert.DoesNotContain(fixture.Events("request"), item => Text(item, "request").Contains(path, StringComparison.Ordinal));
        await EndAsync(relay);
    }

    [Fact]
    public async Task AnHttpUpstreamIsAskedForATunnelToTheNameAsTheBrowserSentIt()
    {
        List<string> tunnels = [];
        await using var upstream = new TransportTestServer(HttpProxy(Established, EchoAsync, tunnels));
        // For an HTTP proxy the credentials are not percent-decoded.
        var relay = Relay(Http(upstream), user: "us%65r", password: "p:w");

        // A name that no resolver knows: only the upstream proxy is ever asked about it.
        await using (var stream = await OpenAsync(relay, "No-Such-Host.invalid", 8080)) await RoundTripAsync(stream, "ping");
        (await OpenAsync(relay, Addressed("2001:db8::1", 443))).Dispose();
        (await OpenAsync(relay, Addressed("10.1.2.3", 80))).Dispose();

        var authorization = "Proxy-Authorization: Basic " + Convert.ToBase64String(Bytes("us%65r:p:w")) + "\r\nProxy-Connection: Keep-Alive\r\n\r\n";
        Assert.Equal(new[]
        {
            "CONNECT No-Such-Host.invalid:8080 HTTP/1.1\r\nHost: No-Such-Host.invalid:8080\r\n" + authorization,
            "CONNECT [2001:db8::1]:443 HTTP/1.1\r\nHost: [2001:db8::1]:443\r\n" + authorization,
            "CONNECT 10.1.2.3:80 HTTP/1.1\r\nHost: 10.1.2.3:80\r\n" + authorization,
        }, tunnels);
        await EndAsync(relay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASocksUpstreamIsGivenNamesAsNamesAndAddressesAsAddresses(bool authenticate)
    {
        List<SocksRequest> requests = [];
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync, requests, authenticate));
        var relay = Relay(Socks(upstream), user: "us%65r", password: "p%40ss");

        await using (var stream = await OpenAsync(relay, "No-Such-Host.invalid", 8080)) await RoundTripAsync(stream, "ping");
        (await OpenAsync(relay, Addressed("10.1.2.3", 80))).Dispose();
        (await OpenAsync(relay, Addressed("2001:db8::1", 443))).Dispose();
        // libcurl reads a numeric form of an IPv4 address in a URL as that address.
        (await OpenAsync(relay, "2130706433", 80)).Dispose();
        (await OpenAsync(relay, "0x7f.1", 80)).Dispose();

        Assert.Equal(new[] { (3, "No-Such-Host.invalid", 8080), (1, "10.1.2.3", 80), (4, "2001:db8::1", 443), (1, "127.0.0.1", 80), (1, "127.0.0.1", 80) },
            requests.Select(request => ((int)request.AddressType, request.Host, request.Port)));
        // For a SOCKS proxy the credentials are percent-decoded, as libcurl decodes them.
        Assert.All(requests, request =>
        {
            Assert.Equal(authenticate ? "user" : null, request.User);
            Assert.Equal(authenticate ? "p@ss" : null, request.Password);
        });
        await EndAsync(relay);
    }

    [Theory]
    [InlineData("a port nothing listens on")]
    [InlineData("a socks proxy that reports a failure")]
    [InlineData("a socks proxy that closes")]
    [InlineData("an http proxy that forbids")]
    [InlineData("an http proxy that refuses the credentials")]
    [InlineData("an https proxy with an untrusted certificate")]
    [InlineData("a proxy string libcurl cannot use")]
    [InlineData("a credential that decodes to a NUL byte")]
    public async Task AnUpstreamConnectionThatFailsIsAGeneralFailureForTheBrowser(string upstreamKind)
    {
        List<string> tunnels = [];
        TransportTestServer? upstream = null;
        string proxy;
        var user = "user";
        var mayConnect = true;
        switch (upstreamKind)
        {
            case "a port nothing listens on":
                proxy = $"socks5h://127.0.0.1:{ClosedPort()}";
                break;
            case "a socks proxy that reports a failure":
                upstream = new TransportTestServer(SocksProxy(reply: [5, 1, 0, 1, 0, 0, 0, 0, 0, 0]));
                proxy = Socks(upstream);
                break;
            case "a socks proxy that closes":
                upstream = new TransportTestServer(async (stream, token) => _ = await ReadExactAsync(stream, 4, token));
                proxy = Socks(upstream);
                break;
            case "an http proxy that forbids":
                upstream = new TransportTestServer(HttpProxy("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n", requests: tunnels));
                proxy = Http(upstream);
                break;
            case "an http proxy that refuses the credentials":
                upstream = new TransportTestServer(HttpProxy("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"x\"\r\n\r\n", requests: tunnels));
                proxy = Http(upstream);
                break;
            case "an https proxy with an untrusted certificate":
                upstream = new TransportTestServer(Tls(certificates.Untrusted, HttpProxy(Established, EchoAsync, tunnels)));
                proxy = $"https://127.0.0.1:{upstream.Port}";
                break;
            case "a proxy string libcurl cannot use":
                proxy = "http://";
                break;
            default:
                upstream = new TransportTestServer(SocksProxy(EchoAsync));
                proxy = Socks(upstream);
                user = "us%00er";
                mayConnect = false;
                break;
        }
        var relay = Relay(proxy, user: user, password: "secret", authority: certificates.Authority);
        relay.EnableDestinationAudit();

        await RefusedAsync(relay, Named("example.com", 443), 1);
        await RefusedAsync(relay, Addressed("10.1.2.3", 443), 1);

        // The destination had passed the rules, so the audit lists it.
        Assert.Equal("example.com\n10.1.2.3\n", relay.CopyDestinations());
        if (upstream is not null)
        {
            await upstream.WhenIdleAsync();
            Assert.Equal(mayConnect ? 2 : 0, upstream.Accepted);
            if (upstreamKind.StartsWith("an https", StringComparison.Ordinal)) Assert.Empty(tunnels);
            await upstream.DisposeAsync();
        }
        await EndAsync(relay);
    }

    [Fact]
    public async Task BytesThatArriveWithTheTunnelReplyReachTheBrowser()
    {
        await using var upstream = new TransportTestServer(async (stream, token) =>
        {
            _ = await ReadHeadAsync(stream, token);
            // The reply and the server's first words in one piece.
            await stream.WriteAsync(Latin1(Established + "220 mail.example ready\r\n"), token);
            await EchoAsync(stream, token);
        });
        var relay = Relay(Http(upstream));
        await using (var stream = await OpenAsync(relay, "mail.example", 25))
        {
            Assert.Equal("220 mail.example ready\r\n", Encoding.Latin1.GetString(await ReadExactAsync(stream, 24, default).WaitAsync(Patience)));
            await RoundTripAsync(stream, "EHLO vault\r\n");
        }
        await EndAsync(relay);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Relaying
    // ---------------------------------------------------------------------------------------------------------

    private (TransportTestServer Server, string Proxy) EchoUpstream(string kind)
    {
        var server = new TransportTestServer(kind switch
        {
            "socks" => SocksProxy(EchoAsync),
            "http" => HttpProxy(Established, EchoAsync),
            _ => Tls(certificates.Server, HttpProxy(Established, EchoAsync)),
        });
        return (server, kind switch
        {
            "socks" => Socks(server),
            "http" => Http(server),
            _ => $"https://localhost:{server.Port}",
        });
    }

    [Theory]
    [InlineData("socks")]
    [InlineData("http")]
    [InlineData("https")]
    public async Task ManyBytesTravelBothWaysUnchanged(string kind)
    {
        var (server, proxy) = EchoUpstream(kind);
        await using var upstream = server;
        var relay = Relay(proxy, authority: certificates.Authority);
        var data = new byte[6 * 1024 * 1024 + 123];
        new Random(kind.Length).NextBytes(data);

        await using (var stream = await OpenAsync(relay, "bulk.example"))
        {
            // Written and read at the same time, as a browser does: the echo comes back while more is sent.
            var writing = Task.Run(async () => await stream.WriteAsync(data));
            var back = await ReadExactAsync(stream, data.Length, default).WaitAsync(Patience);
            await writing.WaitAsync(Patience);
            Assert.True(data.AsSpan().SequenceEqual(back), "The relayed bytes differ from what was sent.");
            await RoundTripAsync(stream, "and afterwards");
        }
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the closed connection");
        await upstream.WhenIdleAsync();
        await EndAsync(relay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheUpstreamSideClosesTheBrowserGetsEverythingAndThenTheEnd(bool browserStaysOpen)
    {
        var farewell = new byte[300_000];
        new Random(5).NextBytes(farewell);
        await using var upstream = new TransportTestServer(SocksProxy(async (stream, token) =>
        {
            _ = await ReadExactAsync(stream, 1000, token);
            await stream.WriteAsync(farewell, token);
        }));
        var relay = Relay(Socks(upstream));
        var browser = await OpenAsync(relay, "example.com");
        await browser.WriteAsync(new byte[1000]);

        var received = await ReadToEndAsync(browser);
        Assert.True(farewell.AsSpan().SequenceEqual(received), $"The browser received {received.Length} of {farewell.Length} bytes.");
        if (!browserStaysOpen) browser.Dispose();
        // With the browser's side still open the relay closes on its own a moment later.
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay closes the connection");
        browser.Dispose();
        await upstream.WhenIdleAsync();
        await EndAsync(relay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheBrowserClosesTheUpstreamConnectionIsClosedAtOnce(bool halfClose)
    {
        var ended = Signal();
        await using var upstream = new TransportTestServer(SocksProxy(async (stream, token) =>
        {
            await stream.WriteAsync(Bytes("welcome"), token);
            await UntilClosedAsync(stream, token);
            _ = ended.TrySetResult();
        }));
        var relay = Relay(Socks(upstream));
        var browser = await OpenAsync(relay, "example.com");
        Assert.Equal("welcome", Encoding.UTF8.GetString(await ReadExactAsync(browser, 7, default).WaitAsync(Patience)));

        if (halfClose)
        {
            // The C relay ends the connection as soon as the browser stops sending.
            browser.Socket.Shutdown(SocketShutdown.Send);
            Assert.Empty(await ReadToEndAsync(browser));
        }
        browser.Dispose();

        await ended.Task.WaitAsync(Patience);
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the closed connection");
        await EndAsync(relay);
    }

    [Fact]
    public async Task ManyConnectionsAreRelayedAtOnceUpToTheLimitOf128()
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream));
        List<NetworkStream> streams = [];
        // In waves that fit the listener's backlog of 64.
        for (var wave = 0; wave < 4; wave++)
        {
            var prefix = "host-" + wave + "-";
            streams.AddRange(await Task.WhenAll(Enumerable.Range(0, 32).Select(index => OpenAsync(relay, prefix + index + ".example"))));
        }
        Assert.Equal(128, relay.ConnectionCount);
        Assert.Equal(128, upstream.Accepted);

        // Every connection carries its own conversation at the same time.
        await Task.WhenAll(streams.Select((stream, index) => RoundTripAsync(stream, new string((char)('a' + index % 26), 2000 + index))));
        await Task.WhenAll(streams.Select((stream, index) => RoundTripAsync(stream, "second message of connection " + index)));

        // The 129th is closed without a word.
        var watch = Stopwatch.StartNew();
        await using (var extra = await ConnectAsync(relay.Port)) Assert.Empty(await ReadToEndAsync(extra));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "The relay kept a connection beyond its limit.");
        Assert.Equal(128, relay.ConnectionCount);
        Assert.Equal(128, upstream.Accepted);

        // A place that frees is given to the next browser connection.
        streams[0].Dispose();
        await UntilAsync(() => relay.ConnectionCount == 127, "the relay forgets the closed connection");
        await using (var next = await OpenAsync(relay, "next.example")) await RoundTripAsync(next, "after the limit");
        await RoundTripAsync(streams[1], "still here");

        foreach (var stream in streams) stream.Dispose();
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets every connection");
        await upstream.WhenIdleAsync();
        Assert.Equal(129, upstream.Accepted);
        await EndAsync(relay);
    }

    // ---------------------------------------------------------------------------------------------------------
    // The destination audit
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheDestinationAuditIsOptInAndListsGrantedDestinationsInOrder()
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream), blocked: "blocked.example");

        Assert.Null(relay.CopyDestinations());
        (await OpenAsync(relay, "before.example")).Dispose();
        Assert.Null(relay.CopyDestinations());

        relay.EnableDestinationAudit();
        Assert.Equal("", relay.CopyDestinations());
        (await OpenAsync(relay, "one.example")).Dispose();
        (await OpenAsync(relay, "Two.Example")).Dispose();
        await RefusedAsync(relay, Named("blocked.example", 443), 2);
        (await OpenAsync(relay, Addressed("10.1.2.3", 80))).Dispose();
        (await OpenAsync(relay, Addressed("2001:db8::1", 80))).Dispose();
        (await OpenAsync(relay, Addressed("::ffff:1.2.3.4", 80))).Dispose();
        (await OpenAsync(relay, "one.example")).Dispose();
        relay.EnableDestinationAudit();

        // Names as the browser wrote them, addresses as inet_ntop writes them, one line each, repeats included.
        Assert.Equal("one.example\nTwo.Example\n10.1.2.3\n2001:db8::1\n::ffff:1.2.3.4\none.example\n", relay.CopyDestinations());
        await EndAsync(relay);
    }

    [Theory]
    [InlineData(67, true)]
    [InlineData(68, false)]
    public async Task TheDestinationAuditHoldsWhatTheCBufferHoldsAndThenReportsNothing(int lastNameLength, bool fits)
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream));
        relay.EnableDestinationAudit();
        // 65 names of 250 characters fill 16315 of the 16384 bytes; a name needs its length and two more.
        var name = new string('n', 250);
        for (var index = 0; index < 65; index++) (await OpenAsync(relay, name, 80)).Dispose();
        Assert.Equal(65 * 251, relay.CopyDestinations()!.Length);

        (await OpenAsync(relay, new string('l', lastNameLength), 80)).Dispose();
        if (fits)
        {
            Assert.Equal(16383, relay.CopyDestinations()!.Length);
            (await OpenAsync(relay, "x", 80)).Dispose();
        }
        // Once a destination did not fit, the list is not handed out any more: it would be incomplete.
        Assert.Null(relay.CopyDestinations());
        (await OpenAsync(relay, "y", 80)).Dispose();
        Assert.Null(relay.CopyDestinations());
        await EndAsync(relay);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Stopping, stalls, and what is left behind
    // ---------------------------------------------------------------------------------------------------------

    private static async Task PumpUntilBrokenAsync(NetworkStream stream)
    {
        var block = new byte[65536];
        try
        {
            while (true)
            {
                await stream.WriteAsync(block);
                await stream.ReadExactlyAsync(block);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            // The relay dropped the connection.
        }
    }

    private static async Task StopDuringTrafficAsync(bool dispose)
    {
        var stalled = Signal();
        await using var upstream = new TransportTestServer(async (stream, token) =>
        {
            var head = await ReadHeadAsync(stream, token);
            if (head.Contains("stall.example", StringComparison.Ordinal))
            {
                _ = stalled.TrySetResult();
                await UntilClosedAsync(stream, token);
                return;
            }
            await stream.WriteAsync(Latin1(Established), token);
            await EchoAsync(stream, token);
        });
        var relay = Relay(Http(upstream), user: "user", password: "secret");

        // Eight relayed connections, one of them busy in both directions.
        List<NetworkStream> open = [];
        for (var index = 0; index < 8; index++) open.Add(await OpenAsync(relay, "host-" + index + ".example"));
        foreach (var stream in open) await RoundTripAsync(stream, "before the end");
        var busy = Task.Run(() => PumpUntilBrokenAsync(open[0]));
        // One that has not said a word, and one in the middle of its request.
        var silent = await ConnectAsync(relay.Port);
        var half = await ConnectAsync(relay.Port);
        await half.WriteAsync(NoAuthentication);
        Assert.Equal(Accepted, await ReadExactAsync(half, 2, default).WaitAsync(Patience));
        await half.WriteAsync(new byte[] { 5, 1, 0, 3, 11 });
        // One whose upstream proxy has not answered yet.
        var waiting = await ConnectAsync(relay.Port);
        await waiting.WriteAsync(NoAuthentication);
        Assert.Equal(Accepted, await ReadExactAsync(waiting, 2, default).WaitAsync(Patience));
        await waiting.WriteAsync(Named("stall.example", 443));
        await stalled.Task.WaitAsync(Patience);
        await UntilAsync(() => relay.ConnectionCount == 11, "the relay holds all eleven connections");
        Assert.Equal(9, upstream.Accepted);
        Assert.False(relay.Drained.IsCompleted);

        if (dispose) relay.Dispose();
        else relay.Cancel();

        await relay.Drained.WaitAsync(Patience);
        Assert.Equal(0, relay.ConnectionCount);
        Assert.Null(relay.Fault);
        Assert.Equal(dispose, relay.Erased);
        // Every browser connection has ended, and every upstream connection was closed.
        await busy.WaitAsync(Patience);
        foreach (var stream in open.Skip(1).Append(silent).Append(half).Append(waiting))
        {
            _ = await ReadToEndAsync(stream);
            stream.Dispose();
        }
        open[0].Dispose();
        await upstream.WhenIdleAsync();
        Assert.Equal(9, upstream.Accepted);

        // Stopping again changes nothing; disposing after a cancellation erases the credentials.
        relay.Cancel();
        relay.Dispose();
        relay.Dispose();
        relay.Cancel();
        Assert.True(relay.Erased);
        Assert.True(relay.Drained.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingOrDisposingStopsEveryConnectionInWhateverStateItIs(bool dispose) => await StopDuringTrafficAsync(dispose);

    [Fact]
    public async Task AStoppedRelayAcceptsNobody()
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream));
        (await OpenAsync(relay, "example.com")).Dispose();
        relay.Cancel();
        await relay.Drained.WaitAsync(Patience);

        // The port is closed: the system refuses the connection.
        _ = await Assert.ThrowsAnyAsync<SocketException>(() => ConnectAsync(relay.Port));
        Assert.Equal(1, upstream.Accepted);
        // The audit can still be read after the relay has stopped.
        Assert.Null(relay.CopyDestinations());
        await EndAsync(relay);
    }

    [Fact]
    public async Task ARelayThatWasNeverUsedStopsCleanly()
    {
        var relay = Relay("http://127.0.0.1:1080");
        await EndAsync(relay);

        var cancelledFirst = Relay("http://127.0.0.1:1080", user: "user", password: "secret");
        cancelledFirst.Cancel();
        await cancelledFirst.Drained.WaitAsync(Patience);
        Assert.False(cancelledFirst.Erased);
        await EndAsync(cancelledFirst);
    }

    [Fact]
    public async Task ABrowserThatSaysNothingIsDroppedAfterTenSeconds()
    {
        await using var upstream = new TransportTestServer(SocksProxy(EchoAsync));
        var relay = Relay(Socks(upstream));
        var watch = Stopwatch.StartNew();
        await using var silent = await ConnectAsync(relay.Port);
        await using var half = await ConnectAsync(relay.Port);
        await half.WriteAsync(NoAuthentication);
        Assert.Equal(Accepted, await ReadExactAsync(half, 2, default).WaitAsync(Patience));
        await half.WriteAsync(new byte[] { 5, 1, 0, 3, 11, (byte)'e', (byte)'x' });

        var ends = await Task.WhenAll(ReadToEndAsync(silent, seconds: 25), ReadToEndAsync(half, seconds: 25));

        Assert.All(ends, end => Assert.Empty(end));
        Assert.True(watch.ElapsedMilliseconds >= 9900, $"The relay gave up after {watch.ElapsedMilliseconds} ms.");
        await UntilAsync(() => relay.ConnectionCount == 0, "the relay forgets the silent connections");
        Assert.Equal(0, upstream.Accepted);
        await EndAsync(relay);
    }

    [Fact]
    public async Task AnUpstreamConnectionIsGivenUpAfterEightSeconds()
    {
        await using var upstream = new TransportTestServer((stream, token) => UntilClosedAsync(stream, token, seconds: 40));
        var relay = Relay(Socks(upstream));
        var watch = Stopwatch.StartNew();
        var (stream, reply) = await AskAsync(relay, Named("example.com", 443));
        var elapsed = watch.ElapsedMilliseconds;

        await using (stream)
        {
            Assert.Equal(Refusal(1), reply);
            Assert.True(elapsed >= 7900, $"The relay gave up after {elapsed} ms.");
            Assert.True(elapsed < 25_000, $"The relay gave up only after {elapsed} ms.");
            Assert.Empty(await ReadToEndAsync(stream));
        }
        await upstream.WhenIdleAsync();
        Assert.Equal(1, upstream.Accepted);
        await EndAsync(relay);
    }

    [Fact]
    public async Task NoTaskOfTheRelayIsLeftWithAnUnobservedException()
    {
        var unobserved = await UnobservedExceptionsAsync(async () =>
        {
            await StopDuringTrafficAsync(dispose: false);
            await StopDuringTrafficAsync(dispose: true);

            // Upstream failures, a browser that vanishes, and an upstream side that vanishes.
            await using var refusing = new TransportTestServer(SocksProxy(reply: [5, 5, 0, 1, 0, 0, 0, 0, 0, 0]));
            var failing = Relay(Socks(refusing));
            await RefusedAsync(failing, Named("example.com", 443), 1);
            (await ConnectAsync(failing.Port)).Dispose();
            await EndAsync(failing);

            await using var closing = new TransportTestServer(SocksProxy(async (stream, token) => await stream.WriteAsync(Bytes("bye"), token)));
            var ended = Relay(Socks(closing));
            await using (var browser = await OpenAsync(ended, "example.com")) Assert.Equal(3, (await ReadToEndAsync(browser)).Length);
            await EndAsync(ended);

            var unreachable = Relay($"http://127.0.0.1:{ClosedPort()}");
            await RefusedAsync(unreachable, Named("example.com", 443), 1);
            await EndAsync(unreachable);
        });

        Assert.Empty(unobserved);
    }
}
