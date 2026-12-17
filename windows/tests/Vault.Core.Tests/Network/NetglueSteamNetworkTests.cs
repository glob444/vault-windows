using System.Globalization;
using System.Text;

namespace Vault.Core.Tests;

/// <summary>SteamNetwork and SteamConnection over a fake transfer: everything the Swift design decides before and after libcurl.</summary>
public class NetglueSteamNetworkTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static CredentialBytes Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
    private static string Text(CredentialBytes bytes) => bytes.WithBytes(span => Encoding.UTF8.GetString(span));

    private static ProxySettings Proxied(string host = "proxy.example", string port = "1080", ProxyEndpointKind kind = ProxyEndpointKind.Socks5,
        string username = "", string password = "") =>
        new() { Enabled = true, Endpoint = new ProxyEndpoint { Host = host, Port = port, Kind = kind, Username = username, Password = password } };

    [Fact]
    public async Task TestALockedNetworkSendsNothing()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"))));
        Assert.Equal(ProxyError.Locked,
            await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/")))));
        // As in Swift the transfer is made before the policy is checked; it is never used, and it is released.
        Assert.Equal(2, transfers.Made.Count);
        Assert.All(transfers.Made, transfer => { Assert.False(transfer.Sent); Assert.True(transfer.Disposed); });
    }

    [Fact]
    public async Task TestADirectRequestReachesTheTransportAsSentAndItsReplyIsParsed()
    {
        var transfers = new NetglueTransfers
        {
            Prepare = transfer =>
            {
                transfer.ResponseStatus = 302;
                transfer.ResponseBody = Encoding.UTF8.GetBytes("hello");
                transfer.ResponseHeaders = Encoding.UTF8.GetBytes(
                    "HTTP/1.1 200 Connection established\r\n\r\nHTTP/1.1 100 Continue\r\n\r\n" +
                    "HTTP/1.1 302 Found\r\nLocation: \t https://steamcommunity.com/next \r\nSet-Cookie: a=1\r\nSet-Cookie: b=2\r\nX-Empty:\r\n\r\n");
            },
        };
        var network = transfers.Network("fixture-ca.pem");
        network.Configure(new ProxySettings());
        var request = new URLRequest("https://steamcommunity.com/login/home/?goto=a%2Fb") { HttpMethod = "POST", HttpBody = Encoding.UTF8.GetBytes("x=1"), TimeoutInterval = 8 };
        request.SetValue("sessionid=abc", forHTTPHeaderField: "Cookie");
        request.SetValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type");
        var (data, response) = await network.Connection().SendAsync(request);
        var sent = transfers.Last;
        Assert.Equal("https://steamcommunity.com/login/home/?goto=a%2Fb", sent.Url);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("Cookie: sessionid=abc\nContent-Type: application/x-www-form-urlencoded", sent.HeaderLines);
        Assert.Equal(Encoding.UTF8.GetBytes("x=1"), sent.Body);
        Assert.Equal("", sent.Proxy); Assert.Equal("", sent.Username); Assert.Equal("", sent.Password);
        Assert.Equal(8000, sent.TimeoutMilliseconds);
        Assert.Equal("fixture-ca.pem", sent.CertificateAuthority);
        Assert.True(NetglueFakeTransfer.IsErased(sent.HeaderBuffer), "Header lines (cookies) are erased after the call");
        Assert.True(sent.Disposed);
        Assert.Equal(Encoding.UTF8.GetBytes("hello"), data);
        Assert.Equal(302, response.StatusCode);
        Assert.Equal("https://steamcommunity.com/next", response.Value("location"));
        Assert.Equal("b=2", response.Value("Set-Cookie")); // Swift keeps the last of repeated fields.
        Assert.Equal("", response.Value("X-Empty"));
        Assert.Equal(new Uri("https://steamcommunity.com/login/home/?goto=a%2Fb"), response.Url);
    }

    [Fact]
    public async Task TestAProxiedRequestCarriesTheValidatedRouteAndFailuresNameTheRoute()
    {
        var transfers = new NetglueTransfers { Prepare = transfer => transfer.Code = 7 };
        var network = transfers.Network();
        network.Configure(Proxied(username: "user", password: "pass"));
        Assert.Equal(ProxyError.Connection(7), await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"))));
        var sent = transfers.Last;
        Assert.Equal("socks5h://proxy.example:1080", sent.Proxy);
        Assert.Equal("user", sent.Username); Assert.Equal("pass", sent.Password);
        Assert.True(NetglueFakeTransfer.IsErased(sent.UsernameBuffer) && NetglueFakeTransfer.IsErased(sent.PasswordBuffer));
        network.Configure(new ProxySettings());
        transfers.Prepare = transfer => transfer.Code = 28;
        Assert.Equal(ProxyError.DirectConnection(28), await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"))));
        // An invalid saved endpoint blocks: it never becomes a direct route.
        network.Configure(Proxied(host: "", port: "1"));
        Assert.Equal(ProxyError.InvalidEndpoint, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"))));
        Assert.False(transfers.Last.Sent);
    }

    [Fact]
    public async Task TestUnsafeRequestsAreRefusedBeforeAnyTransfer()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        network.Configure(new ProxySettings());
        foreach (var url in new[] { "http://steamcommunity.com/", "HTTPS://steamcommunity.com/", "https://user@steamcommunity.com/", "https://:secret@steamcommunity.com/" })
        {
            Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => network.Connection().SendAsync(new URLRequest(url))));
        }
        foreach (var (name, value) in new[] { ("Host", "x"), ("proxy-authorization", "Basic x"), ("Bad:Name", "x"), ("Bad\nName", "x"),
                     ("Cookie", "a\r\nInjected: yes"), ("Cookie", "a\nb"), ("Cookie", "a\rb"), ("Cookie", "a\0b") })
        {
            var request = new URLRequest("https://steamcommunity.com/");
            request.SetValue(value, forHTTPHeaderField: name);
            Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => network.Connection().SendAsync(request)));
        }
        Assert.Empty(transfers.Made);
    }

    [Fact]
    public async Task TestEmptyBodiesAreNoBodyAndTimeoutsAreClampedAsInSwift()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        network.Configure(new ProxySettings());
        _ = await network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/") { HttpBody = [] });
        Assert.Null(transfers.Last.BodyBuffer);
        _ = await network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"));
        Assert.Null(transfers.Last.BodyBuffer);
        Assert.Equal("GET", transfers.Last.Method);
        Assert.Equal(20_000, transfers.Last.TimeoutMilliseconds); // Foundation's default 60 s, clamped.
        foreach (var (seconds, milliseconds) in new[] { (0.0, 100), (0.05, 100), (0.5, 500), (19.9999, 19_999), (20.0, 20_000), (1000.0, 20_000),
                     (double.NaN, 20_000), (double.PositiveInfinity, 20_000), (double.NegativeInfinity, 100), (-1.0, 100) })
        {
            _ = await network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/") { TimeoutInterval = seconds });
            Assert.Equal(milliseconds, transfers.Last.TimeoutMilliseconds);
        }
    }

    [Fact]
    public async Task TestARunningRequestBlocksPolicyChangesAndLockCancelsIt()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfers = new NetglueTransfers { Prepare = transfer => transfer.Gate = gate };
        var network = transfers.Network();
        network.Configure(new ProxySettings());
        var old = network.Connection();
        var pending = Task.Run(() => old.SendAsync(new URLRequest("https://steamcommunity.com/")));
        _ = await transfers.StartedAsync(0, Timeout);
        var saved = false;
        Assert.Equal(ProxyError.Busy, Assert.Throws<ProxyError>(() => network.Configure(new ProxySettings(), () => saved = true)));
        Assert.Equal(ProxyError.Busy, Assert.Throws<ProxyError>(() => network.Configure(new CredentialProxySettings(), () => saved = true)));
        Assert.False(saved);
        network.Lock();
        // libcurl reports the aborted transfer (42); Swift surfaces that code, as here.
        Assert.Equal(ProxyError.DirectConnection(42), await Assert.ThrowsAsync<ProxyError>(() => pending.WaitAsync(Timeout)));
        Assert.Equal(1, transfers.Last.CancelCount);
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"))));
        network.Configure(new ProxySettings(), () => saved = true);
        Assert.True(saved);
        Assert.Equal(ProxyError.Changed, await Assert.ThrowsAsync<ProxyError>(() => old.SendAsync(new URLRequest("https://steamcommunity.com/"))));
        // A failed save changes nothing: the policy and the generation stay.
        var current = network.Connection();
        _ = Assert.Throws<IOException>(() => network.Configure(Proxied(), () => throw new IOException("disk full")));
        gate.SetResult();
        var (_, response) = await current.SendAsync(new URLRequest("https://steamcommunity.com/"));
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("", transfers.Last.Proxy);
    }

    [Fact]
    public async Task TestCallerCancellationCancelsTheTransfer()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        // Each kind of request is checked under its own policy (the other kind is Unsupported).
        await CheckCancellation(isCredential: false, configure: () => network.Configure(new ProxySettings()), first: 0);
        await CheckCancellation(isCredential: true, configure: () => network.Configure(new CredentialProxySettings()), first: 4);

        async Task CheckCancellation(bool isCredential, Action configure, int first)
        {
            transfers.Prepare = _ => { };
            configure();
            Task Send(CancellationToken token) => isCredential
                ? network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/")), token)
                : network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"), token);
            // Cancelled before it starts: the transfer is never used.
            using (var cancelled = new CancellationTokenSource())
            {
                await cancelled.CancelAsync();
                _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(cancelled.Token));
                Assert.False(transfers.Made[first].Sent);
                Assert.Equal(1, transfers.Made[first].CancelCount);
                Assert.True(transfers.Made[first].Disposed);
            }
            // Cancelled mid-transfer: the transfer is aborted and reports it.
            var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transfers.Prepare = transfer => transfer.Gate = never;
            using (var cancellation = new CancellationTokenSource())
            {
                var pending = Task.Run(() => Send(cancellation.Token));
                var running = await transfers.StartedAsync(first + 1, Timeout);
                await cancellation.CancelAsync();
                Assert.Equal(ProxyError.DirectConnection(42), await Assert.ThrowsAsync<ProxyError>(() => pending.WaitAsync(Timeout)));
                Assert.Equal(1, running.CancelCount);
            }
            // The transfer finishes even though the caller cancelled: CancellationError, and the reply is dropped.
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transfers.Prepare = transfer => { transfer.Gate = gate; transfer.HonoursCancellation = false; };
            using (var late = new CancellationTokenSource())
            {
                var pending = Task.Run(() => Send(late.Token));
                var running = await transfers.StartedAsync(first + 2, Timeout);
                await late.CancelAsync();
                gate.SetResult();
                _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
                Assert.Equal(1, running.CancelCount);
            }
            // A cancelled request does not poison the next one.
            transfers.Prepare = _ => { };
            await Send(CancellationToken.None);
            Assert.Equal(first + 4, transfers.Made.Count);
        }
    }

    [Fact]
    public async Task TestACredentialRequestReachesTheTransportByteForByteAndEveryCopyIsErased()
    {
        var transfers = new NetglueTransfers
        {
            Prepare = transfer =>
            {
                transfer.ResponseStatus = 201;
                transfer.ResponseBody = [0, 1, 255];
                transfer.ResponseHeaders = Encoding.UTF8.GetBytes("HTTP/1.1 201 Created\r\nSet-Cookie: a=1\r\n\r\n");
            },
        };
        var network = transfers.Network("fixture-ca.pem");
        var proxy = new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 8080, username: Bytes("user"), password: Bytes("pass"));
        network.Configure(new CredentialProxySettings { Enabled = true, Endpoint = proxy });
        proxy.Zeroize(); // The network owns its copy.
        var request = new CredentialHTTPRequest(new Uri("https://steamcommunity.com/mobileconf/getlist"), query: Bytes("p=1&k=%2B"),
            headers: [new("Cookie", Bytes("steamLoginSecure=secret")), new("User-Agent", Bytes(SteamHTTP.MobileUA))]);
        var response = await network.Connection().SendAsync(request);
        var sent = transfers.Last;
        Assert.Equal("https://steamcommunity.com/mobileconf/getlist?p=1&k=%2B", sent.Url);
        Assert.Equal("GET", sent.Method);
        Assert.Equal("Cookie: steamLoginSecure=secret\nUser-Agent: " + SteamHTTP.MobileUA + "\n", sent.HeaderLines);
        Assert.Null(sent.Body);
        Assert.Equal("http://proxy.example:8080", sent.Proxy);
        Assert.Equal("user", sent.Username); Assert.Equal("pass", sent.Password);
        Assert.Equal(30_000, sent.TimeoutMilliseconds);
        Assert.Equal("fixture-ca.pem", sent.CertificateAuthority);
        foreach (var buffer in new[] { sent.UrlBuffer, sent.HeaderBuffer, sent.UsernameBuffer, sent.PasswordBuffer })
        {
            Assert.True(NetglueFakeTransfer.IsErased(buffer), "Every copy lent to the transport is erased after the call");
        }
        Assert.True(sent.Disposed);
        // The reply is an independent copy that outlives the transfer.
        Assert.Equal(201, response.StatusCode);
        Assert.Equal(new byte[] { 0, 1, 255 }, response.Body.WithBytes(span => span.ToArray()));
        Assert.Equal(new[] { "a=1" }, response.HeaderValues(named: "set-cookie").Select(Text));
        // The caller's request is untouched and can be sent again.
        Assert.Contains("p=1", Text(request.UrlBytes), StringComparison.Ordinal);
        // An empty body is still a body; a request body is lent as a copy and erased.
        _ = await network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/"), method: "POST", body: new CredentialBytes([])));
        Assert.Equal(Array.Empty<byte>(), transfers.Last.Body);
        _ = await network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/"), method: "POST", body: Bytes("form"), timeout: 0.01));
        Assert.Equal(Encoding.UTF8.GetBytes("form"), transfers.Last.Body);
        Assert.True(NetglueFakeTransfer.IsErased(transfers.Last.BodyBuffer!.Value));
        Assert.Equal(100, transfers.Last.TimeoutMilliseconds);
    }

    [Fact]
    public async Task TestCredentialRequestsFollowTheirRouteAndFailuresNameIt()
    {
        var transfers = new NetglueTransfers { Prepare = transfer => transfer.Code = 35 };
        var network = transfers.Network();
        Guid direct = Guid.NewGuid(), custom = Guid.NewGuid();
        var settings = new CredentialProxySettings
        {
            Enabled = true,
            Endpoint = new CredentialProxyEndpoint(ProxyEndpointKind.Socks5, "global.example", 1080),
            Accounts = new Dictionary<Guid, CredentialAccountProxyRule>
            {
                [direct] = new CredentialAccountProxyRule.Direct(),
                [custom] = new CredentialAccountProxyRule.Custom(new CredentialProxyEndpoint(ProxyEndpointKind.Https, "own.example", 443, Bytes("u"), Bytes("p"))),
            }.ToValueDictionary(),
        };
        network.Configure(settings);
        var request = new CredentialHTTPRequest(new Uri("https://steamcommunity.com/"));
        Assert.Equal(ProxyError.Connection(35), await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
        Assert.Equal("socks5h://global.example:1080", transfers.Last.Proxy);
        Assert.Equal(ProxyError.Connection(35), await Assert.ThrowsAsync<ProxyError>(() => network.Connection(custom).SendAsync(request)));
        Assert.Equal("https://own.example:443", transfers.Last.Proxy);
        Assert.Equal("u", transfers.Last.Username);
        Assert.Equal(ProxyError.DirectConnection(35), await Assert.ThrowsAsync<ProxyError>(() => network.Connection(direct).SendAsync(request)));
        Assert.Equal("", transfers.Last.Proxy);
        // An erased request never reaches a transfer.
        var count = transfers.Made.Count;
        request.Zeroize();
        Assert.Equal(CredentialHTTPError.Erased, await Assert.ThrowsAsync<CredentialHTTPError>(() => network.Connection().SendAsync(request)));
        Assert.Equal(count, transfers.Made.Count);
    }

    [Fact]
    public async Task TestAReplyForAReplacedPolicyIsRefused()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfers = new NetglueTransfers { Prepare = transfer => { transfer.Gate = gate; transfer.HonoursCancellation = false; } };
        var network = transfers.Network();
        network.Configure(new CredentialProxySettings());
        var pending = Task.Run(() => network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/"))));
        _ = await transfers.StartedAsync(0, Timeout);
        network.Lock(); // The transfer ignores the cancel and still answers 200.
        gate.SetResult();
        Assert.Equal(ProxyError.Changed, await Assert.ThrowsAsync<ProxyError>(() => pending.WaitAsync(Timeout)));
    }

    [Fact]
    public async Task TestLegacyAndCredentialPoliciesExcludeEachOther()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        network.Configure(new CredentialProxySettings());
        Assert.Equal(ProxyError.Unsupported, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new URLRequest("https://steamcommunity.com/"))));
        network.Configure(new ProxySettings());
        Assert.Equal(ProxyError.Unsupported,
            await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/")))));
        // Shared traffic is blocked while only one account has a proxy.
        var id = Guid.NewGuid();
        network.Configure(new CredentialProxySettings
        {
            Accounts = new Dictionary<Guid, CredentialAccountProxyRule> { [id] = new CredentialAccountProxyRule.Custom(new CredentialProxyEndpoint(ProxyEndpointKind.Http, "p.example", 3128)) }.ToValueDictionary(),
        });
        Assert.Equal(ProxyError.SharedTrafficBlocked,
            await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/")))));
        // A failed save keeps the configured credentials in force.
        _ = Assert.Throws<IOException>(() => network.Configure(new CredentialProxySettings(), () => throw new IOException("disk full")));
        _ = await network.Connection(id).SendAsync(new CredentialHTTPRequest(new Uri("https://steamcommunity.com/")));
        Assert.Equal("http://p.example:3128", transfers.Last.Proxy);
        Assert.All(transfers.Made, transfer => Assert.True(transfer.Disposed));
    }

    [Fact]
    public async Task TestOnlyAddedAccountPortsAreAdoptedWithoutAGenerationChange()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        static AccountPorts Ports(params (Guid Id, int Port)[] ports) =>
            new() { Assigned = ports.ToDictionary(pair => pair.Id.UuidString(), pair => pair.Port).ToValueDictionary() };
        var settings = Proxied(host: "gateway.example", port: "1", kind: ProxyEndpointKind.Http) with { AccountPorts = Ports((a, 10000)) };
        Assert.False(network.AdoptNewAccountPorts(settings)); // Locked: nothing to add to.
        network.Configure(settings);
        var waiting = network.Connection(b);
        Assert.Equal(ProxyError.PortUnassigned, await Assert.ThrowsAsync<ProxyError>(() => waiting.SendAsync(new URLRequest("https://steamcommunity.com/"))));
        var added = settings with { AccountPorts = Ports((a, 10000), (b, 10001)) };
        Assert.False(network.AdoptNewAccountPorts(added with { AccountPorts = Ports((a, 2), (b, 10001)) }));
        Assert.False(network.AdoptNewAccountPorts(added with { AccountPorts = Ports((a, 10000), (b, 10001)) with { Last = 30000 } }));
        Assert.False(network.AdoptNewAccountPorts(settings with { AccountPorts = new AccountPorts() }));
        Assert.False(network.AdoptNewAccountPorts(added with { Endpoint = added.Endpoint with { Host = "localhost" } }));
        Assert.False(network.AdoptNewAccountPorts(added with { AccountPorts = null }));
        Assert.True(network.AdoptNewAccountPorts(added));
        _ = await waiting.SendAsync(new URLRequest("https://steamcommunity.com/"));
        Assert.Equal("http://gateway.example:10001", transfers.Last.Proxy);
        network.Configure(new CredentialProxySettings());
        Assert.False(network.AdoptNewAccountPorts(added));
    }

    [Fact]
    public void TestFormEncodingAndTheMobileUserAgent()
    {
        Assert.Equal("Dalvik/2.1.0 (Linux; U; Android 9; Valve Steam App Version/3)", SteamHTTP.MobileUA);
        Assert.Equal("a=b%20c&steamid=0&x=-._~AZaz09&y=%2B%2F%3D%26%3F%25&z=%C3%A9%F0%9F%9A%80&e=",
            SteamHTTP.FormEncode([("a", "b c"), ("steamid", "0"), ("x", "-._~AZaz09"), ("y", "+/=&?%"), ("z", "é🚀"), ("e", "")]));
        Assert.Equal("", SteamHTTP.FormEncode([]));
    }

    [Fact]
    public async Task TestSteamHTTPSendsThroughTheGivenConnection()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        network.Configure(Proxied());
        _ = await SteamHTTP.SendAsync(new URLRequest("https://api.steampowered.com/"), network.Connection());
        Assert.Equal("socks5h://proxy.example:1080", transfers.Last.Proxy);
    }

    [Fact]
    public async Task TestClockSyncStoresSteamsOffsetAndKeepsItOnFailure()
    {
        var transfers = new NetglueTransfers();
        var network = transfers.Network();
        network.Configure(new ProxySettings());
        var clock = new SteamTime();
        Assert.Equal(0, clock.CurrentOffset); Assert.Null(clock.LastSyncedAt);
        var steam = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100;
        transfers.Prepare = transfer => transfer.ResponseBody = Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $$$"""{"response":{"server_time":"{{{steam}}}","skew_tolerance_seconds":"60"}}"""));
        Assert.True(await clock.SyncAsync(network.Connection()));
        var sent = transfers.Last;
        Assert.Equal("https://api.steampowered.com/ITwoFactorService/QueryTime/v1/", sent.Url);
        Assert.Equal("POST", sent.Method);
        Assert.Equal(Encoding.UTF8.GetBytes("steamid=0"), sent.Body);
        Assert.Equal("Content-Type: application/x-www-form-urlencoded", sent.HeaderLines);
        Assert.Equal(8000, sent.TimeoutMilliseconds);
        Assert.InRange(clock.CurrentOffset, 99, 101);
        Assert.InRange(clock.Now() - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 99, 101);
        var synced = clock.LastSyncedAt;
        Assert.NotNull(synced);
        var offset = clock.CurrentOffset;
        string[] failures = ["not json", """{"response":{"server_time":12345}}""", """{"response":{"server_time":"12 345"}}""", """{"response":{}}""", "{}"];
        foreach (var body in failures)
        {
            transfers.Prepare = transfer => transfer.ResponseBody = Encoding.UTF8.GetBytes(body);
            Assert.False(await clock.SyncAsync(network.Connection()), body);
        }
        transfers.Prepare = transfer => { transfer.ResponseStatus = 500; transfer.ResponseBody = Encoding.UTF8.GetBytes("""{"response":{"server_time":"1"}}"""); };
        Assert.False(await clock.SyncAsync(network.Connection()));
        transfers.Prepare = transfer => transfer.Code = 7;
        Assert.False(await clock.SyncAsync(network.Connection()));
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Assert.False(await clock.SyncAsync(network.Connection(), cancelled.Token));
        }
        network.Lock();
        Assert.False(await clock.SyncAsync(network.Connection()));
        Assert.Equal(offset, clock.CurrentOffset);
        Assert.Equal(synced, clock.LastSyncedAt);
        Assert.Same(SteamTime.Shared, SteamTime.Shared);
    }
}

internal static class NetglueTransfersWaiting
{
    /// <summary>Waits for the transfer at <paramref name="index"/> (in the order the network made them) to be sent.</summary>
    internal static async Task<NetglueFakeTransfer> StartedAsync(this NetglueTransfers transfers, int index, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (transfers.Made.Count <= index)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The network made no transfer.");
            await Task.Delay(1);
        }
        var transfer = transfers.Made[index];
        await transfer.Started.Task.WaitAsync(timeout);
        return transfer;
    }
}
