using System.Text;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/CredentialHTTPTests.swift. Tests that start ProxyFixture need the managed
// transport (Transport/) to pass.

public class CredentialHTTPTests
{
    private static CredentialBytes Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
    private static string Decoded(CredentialBytes bytes) => bytes.WithBytes(span => Encoding.UTF8.GetString(span));

    private static CredentialProxyEndpoint Endpoint(ProxyFixture fixture, string kind, string password = "fixture-password")
    {
        var legacy = fixture.Endpoint(kind, password);
        return new CredentialProxyEndpoint(legacy.Kind, legacy.Host, ushort.Parse(legacy.Port, System.Globalization.CultureInfo.InvariantCulture),
            username: Bytes(legacy.Username), password: Bytes(legacy.Password));
    }

    private static SteamNetwork Network(ProxyFixture fixture, string kind, string password = "fixture-password")
    {
        var network = new SteamNetwork(fixture.Certificate);
        var settings = new CredentialProxySettings { Enabled = true, Endpoint = Endpoint(fixture, kind, password) };
        network.Configure(settings); return network;
    }

    [Fact]
    public void TestRejectsCredentialSmugglingAndInjectionBeforeNetwork()
    {
        foreach (var url in new[] { "http://example.test/", "https://user:password@example.test/", "https://example.test/?token=secret", "https://example.test/#secret" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(new Uri(url)));
        }
        var address = new Uri("https://example.test/");
        foreach (var query in new[] { "x=secret#fragment", "x=bad\r\nHeader: secret", "x=bad\0tail", "x=bad value", "x=é" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, query: Bytes(query)));
        }
        foreach (var name in new[] { "Host", "Proxy-Authorization", "Content-Length", "Transfer-Encoding", "bad:name", "bad name", "", "bad\nname" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, headers: [new(name, Bytes("secret"))]));
        }
        foreach (var value in new[] { "bad\rvalue", "bad\nvalue", "bad\0value" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, headers: [new("Cookie", Bytes(value))]));
        }
        foreach (var method in new[] { "", "GET\r\n", "GET /" }) _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, method: method));
        foreach (var timeout in new[] { double.NaN, double.PositiveInfinity, 0, -1 }) _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, timeout: timeout));
        _ = Assert.ThrowsAny<Exception>(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "x", 80, username: Bytes("a:b")));
        _ = Assert.ThrowsAny<Exception>(() => new CredentialProxyEndpoint(ProxyEndpointKind.Socks5, "x", 80, username: Bytes("a"), password: Bytes("b\0c")));
        _ = Assert.ThrowsAny<Exception>(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "x", 80, password: Bytes("secret")));
        _ = Assert.ThrowsAny<Exception>(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "x", 0));
    }

    [Fact]
    public void TestOwnedRequestSnapshotAndRedactedDescriptions()
    {
        CredentialBytes query = Bytes("access_token=fixture-secret"), cookie = Bytes("sessionid=fixture-cookie"), body = Bytes("fixture-body");
        var request = new CredentialHTTPRequest(new Uri("https://example.test/"), query: query, headers: [new("Cookie", cookie)], body: body);
        query.Zeroize(); cookie.Zeroize(); body.Zeroize();
        Assert.Contains("fixture-secret", Decoded(request.UrlBytes));
        var copy = request.Snapshot(); request.Zeroize();
        Assert.Equal(0, request.UrlBytes.Count); Assert.Equal(0, request.HeaderBytes.Count); Assert.Equal(0, request.BodyBytes.Count);
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(() => request.Snapshot()));
        Assert.Contains("fixture-cookie", Decoded(copy.HeaderBytes)); Assert.Equal("fixture-body", Decoded(copy.BodyBytes));
        Assert.DoesNotContain("fixture", NetglueRedaction.Reflecting(copy)); Assert.True(NetglueRedaction.MirrorIsEmpty(copy));
        copy.Zeroize(); Assert.Equal(0, copy.BodyBytes.Count);
    }

    [Fact]
    public async Task TestRoutingMatchesLegacyAndNetworkOwnsItsCredentials()
    {
        using var fixture = new ProxyFixture();
        var network = new SteamNetwork(fixture.Certificate);
        var request = new CredentialHTTPRequest(fixture.Request().Url);
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
        Guid customID = Guid.NewGuid(), directID = Guid.NewGuid(), inheritedID = Guid.NewGuid();
        var proxy = Endpoint(fixture, "auth");
        var settings = new CredentialProxySettings
        {
            Accounts = new Dictionary<Guid, CredentialAccountProxyRule>
            {
                [customID] = new CredentialAccountProxyRule.Custom(proxy), [directID] = new CredentialAccountProxyRule.Direct(),
            }.ToValueDictionary(),
        };
        Assert.Null(settings.Route(inheritedID)); Assert.Null(settings.Route(directID));
        Assert.Equal(ProxyError.SharedTrafficBlocked, Assert.Throws<ProxyError>(() => settings.Route(null)));
        network.Configure(settings);
        proxy.Zeroize(); // Network must retain the explicitly configured authenticated route.
        var response = await network.Connection(customID).SendAsync(request);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal(ProxyError.SharedTrafficBlocked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
        var old = network.Connection(customID);
        _ = Assert.Throws<CredentialHTTPError>(() => network.Configure(new CredentialProxySettings(), () => throw CredentialHTTPError.InvalidRequest));
        var afterFailedSave = await old.SendAsync(request);
        Assert.Equal(200, afterFailedSave.StatusCode);
        network.Configure(new CredentialProxySettings());
        Assert.Equal(ProxyError.Changed, await Assert.ThrowsAsync<ProxyError>(() => old.SendAsync(request)));
        network.Lock();
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
    }

    [Fact]
    public async Task TestByteRequestsKeepCookiesQueryAndBodyIntactAcrossAllProxyKinds()
    {
        using var fixture = new ProxyFixture();
        foreach (var kind in new[] { "http", "auth", "https", "socks", "socks_auth" })
        {
            var network = Network(fixture, kind);
            var body = new CredentialBytes([0, 1, 2, 128, 255]);
            var request = new CredentialHTTPRequest(fixture.Request("/byte-echo").Url, query: Bytes("access_token=fixture%2Btoken"),
                method: "POST", headers: [new("Cookie", Bytes("sessionid=fixture-session"))], body: body);
            var response = await network.Connection(Guid.NewGuid()).SendAsync(request);
            Assert.Equal(200, response.StatusCode);
            Assert.Equal(new byte[] { 0, 1, 2, 128, 255 }, response.Body.WithBytes(span => span.ToArray()));
            var cookies = response.HeaderValues(named: "set-cookie");
            Assert.Equal(new[] { "browserid=fixture-browser; Path=/", "steamCountry=fixture-country; Path=/" }, cookies.Select(Decoded));
            response.Zeroize(); Assert.Equal(0, response.Body.Count); Assert.Equal(0, response.Headers.Count);
            Assert.Equal(2, cookies.Count); foreach (var cookie in cookies) cookie.Zeroize();
        }
        var requests = fixture.Events.Where(e => e.Is("request")).ToList();
        Assert.Equal(5, requests.Count);
        Assert.All(requests, e => Assert.True(e.Text("request")?.Contains("access_token=fixture%2Btoken", StringComparison.Ordinal) == true));
        Assert.All(requests, e => Assert.True(e.Text("headers")?.Contains("sessionid=fixture-session", StringComparison.Ordinal) == true));
        Assert.All(requests, e => Assert.DoesNotContain("proxy-authorization", (e.Text("headers") ?? "").ToLowerInvariant()));
        Assert.All(fixture.Events.Where(e => e.Is("socks")), e => Assert.Equal(3, e.Number("address_type")));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestTransportBoundsCompressionRedirectTLSAndNoDirectFallback()
    {
        using var fixture = new ProxyFixture();
        var network = Network(fixture, "http");
        var compressed = await network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request("/gzip").Url));
        Assert.Equal("""{"success":true,"compressed":true}""", Decoded(compressed.Body));
        foreach (var path in new[] { "/gzip-over-limit", "/headers-over-limit", "/drop" })
        {
            var error = await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request(path).Url)));
            Assert.Equal(ProxyError.Case.Connection, error.Kind);
        }
        var redirect = await network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request("/redirect").Url));
        Assert.Equal(302, redirect.StatusCode);
        foreach (var kind in new[] { "reject", "auth", "socks_auth" })
        {
            var failed = Network(fixture, kind, password: "wrong");
            _ = await Assert.ThrowsAnyAsync<Exception>(() => failed.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request(sentinel: true).Url)));
        }
        var untrusted = new SteamNetwork();
        untrusted.Configure(new CredentialProxySettings { Enabled = true, Endpoint = Endpoint(fixture, "http") });
        _ = await Assert.ThrowsAnyAsync<Exception>(() => untrusted.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request().Url)));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestCancellationLockAndLegacyIsolation()
    {
        using var fixture = new ProxyFixture();
        var network = Network(fixture, "http");
        var old = network.Connection();
        var request = new CredentialHTTPRequest(fixture.Request("/slow").Url);
        var task = Task.Run(() => old.SendAsync(request));
        Assert.True(await fixture.WaitForEventAsync(e => e.Is("request")));
        request.Zeroize(); // The active transfer owns its snapshot.
        var saved = false;
        Assert.Equal(ProxyError.Busy, Assert.Throws<ProxyError>(() => network.Configure(new CredentialProxySettings(), () => saved = true)));
        Assert.False(saved);
        network.Lock();
        _ = await Assert.ThrowsAnyAsync<Exception>(() => task);
        network.Configure(new CredentialProxySettings());
        Assert.Equal(ProxyError.Unsupported, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(fixture.Request())));
        network.Configure(new ProxySettings());
        Assert.Equal(ProxyError.Unsupported,
            await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request().Url))));
    }

    [Fact]
    public async Task TestBoundsHeaderBlocksAndCallerCancellation()
    {
        var address = new Uri("https://example.test/");
        _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, query: new CredentialBytes(Enumerable.Repeat((byte)97, 65_537).ToArray())));
        _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, body: new CredentialBytes(Enumerable.Repeat((byte)97, 8 * 1024 * 1024 + 1).ToArray())));
        _ = Assert.ThrowsAny<Exception>(() => new CredentialHTTPRequest(address, headers: [new("Cookie", new CredentialBytes(Enumerable.Repeat((byte)97, 128 * 1024).ToArray()))]));
        var response = new CredentialHTTPResponse(200, Bytes(""), Bytes("HTTP/1.1 200 OK\r\nSet-Cookie: accepted=yes\r\n\r\nSet-Cookie: trailer=no\r\n"));
        Assert.Equal(new[] { "accepted=yes" }, response.HeaderValues(named: "Set-Cookie").Select(Decoded));
        var malformed = new CredentialHTTPResponse(200, Bytes(""), Bytes("HTTP/1.1 200 OK\r\nSet-Cookie: secret-without-terminator"));
        Assert.Equal(CredentialHTTPError.InvalidResponse, Assert.Throws<CredentialHTTPError>(() => malformed.HeaderValues(named: "Set-Cookie")));
        using var fixture = new ProxyFixture();
        var network = Network(fixture, "http");
        var request = new CredentialHTTPRequest(fixture.Request("/slow").Url);
        using var cancellation = new CancellationTokenSource();
        var task = Task.Run(() => network.Connection().SendAsync(request, cancellation.Token));
        Assert.True(await fixture.WaitForEventAsync(e => e.Is("request")));
        await cancellation.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<Exception>(() => task);
        var next = await network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request().Url));
        Assert.Equal(200, next.StatusCode); // Cancellation must not poison another request.
    }

    [Fact]
    public async Task TestByteRelayCredentialsAndAllowList()
    {
        using var fixture = new ProxyFixture();
        foreach (var kind in new[] { "auth", "socks_auth", "https" })
        {
            var proxy = Endpoint(fixture, kind);
            using var relay = new BrowserProxy(credentialEndpoint: proxy, certificateAuthority: fixture.Certificate, allowedHosts: ["vault-proxy-test.invalid"]);
            proxy.Zeroize();
            Assert.Null(relay.Endpoint);
            var network = new SteamNetwork(fixture.Certificate);
            network.Configure(new CredentialProxySettings { Enabled = true, Endpoint = new CredentialProxyEndpoint(ProxyEndpointKind.Socks5, "127.0.0.1", relay.Port) });
            var response = await network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request().Url));
            Assert.Equal(200, response.StatusCode);
            _ = await Assert.ThrowsAnyAsync<Exception>(() => network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request(sentinel: true).Url)));
            relay.Stop();
            _ = await Assert.ThrowsAnyAsync<Exception>(() => network.Connection().SendAsync(new CredentialHTTPRequest(fixture.Request().Url)));
        }
        _ = Assert.ThrowsAny<Exception>(() => new BrowserProxy(credentialEndpoint: null, allowedHosts: ["steamcommunity.com\nother.test"]));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }
}
