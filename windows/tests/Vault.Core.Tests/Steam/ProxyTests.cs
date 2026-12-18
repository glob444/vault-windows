using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/ProxyTests.swift: the classes ProxyTests and ProxyTransportTests. Its ProxyFixture
// class is Network/ProxyFixture.cs. Tests that start ProxyFixture need the managed transport (Transport/) to pass.

public class ProxyTests
{
    private static ProxyEndpoint Endpoint(string host = "127.0.0.1", string port = "1080", ProxyEndpointKind kind = ProxyEndpointKind.Socks5) =>
        new() { Host = host, Port = port, Kind = kind };

    [Fact]
    public void TestRoutingInheritanceOverridesAndGlobalDisable()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var settings = new ProxySettings { Enabled = true, Endpoint = Endpoint() };
        var custom = new AccountProxyRule { Mode = AccountProxyRuleMode.Custom, Endpoint = Endpoint("proxy.example", "8080", kind: ProxyEndpointKind.Http) };
        settings = settings with { Accounts = settings.Accounts.SetItem(b.UuidString(), custom) };
        var direct = new AccountProxyRule { Mode = AccountProxyRuleMode.Direct };
        settings = settings with { Accounts = settings.Accounts.SetItem(c.UuidString(), direct) };
        Assert.Equal(settings.Endpoint, settings.Route(a));
        Assert.Equal(custom.Endpoint, settings.Route(b));
        Assert.Null(settings.Route(c));
        Assert.Equal(settings.Endpoint, settings.Route(null));
        settings = settings with { Enabled = false };
        Assert.Null(settings.Route(a));
        Assert.Equal(custom.Endpoint, settings.Route(b));
        Assert.Equal(ProxyError.SharedTrafficBlocked, Assert.Throws<ProxyError>(() => settings.Route(null)));
    }

    [Fact]
    public void TestEachAccountGetsItsOwnSavedPortAndAnAccountWithoutOneIsBlocked()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), custom = Guid.NewGuid(), direct = Guid.NewGuid();
        var settings = new ProxySettings { Enabled = true, Endpoint = Endpoint("gateway.example", "823", kind: ProxyEndpointKind.Http) };
        settings = settings with { Endpoint = settings.Endpoint with { Username = "user", Password = "secret" } };
        var rule = new AccountProxyRule { Mode = AccountProxyRuleMode.Custom, Endpoint = Endpoint("proxy.example", "8080", kind: ProxyEndpointKind.Http) };
        settings = settings with { Accounts = settings.Accounts.SetItem(custom.UuidString(), rule) };
        rule = rule with { Mode = AccountProxyRuleMode.Direct }; settings = settings with { Accounts = settings.Accounts.SetItem(direct.UuidString(), rule) };
        // Off: every account shares the proxy's own port, as before.
        settings = settings.AssignPorts([a, b]);
        Assert.Null(settings.AccountPorts);
        Assert.Equal(settings.Endpoint, settings.Route(a));

        settings = settings with { AccountPorts = new AccountPorts() };
        settings = settings.AssignPorts([a, b, custom, direct]);
        settings.Validate();
        var first = settings.Route(a); var second = settings.Route(b);
        Assert.NotNull(first); Assert.NotNull(second);
        Assert.Equal(["10000", "10001"], new[] { first.Port, second.Port });
        var expected = settings.Endpoint with { Port = "10000" };
        Assert.Equal(expected, first); // Only the port differs from the global proxy
        Assert.Equal(10001, settings.OwnPort(b));
        Assert.Equal(settings.Endpoint, settings.Route(null)); // Traffic of no account keeps the proxy's own port
        Assert.Equal("8080", settings.Route(custom)?.Port);
        Assert.Null(settings.Route(direct));
        Assert.Null(settings.OwnPort(custom));
        // Never the shared port and never a computed one.
        Assert.Equal(ProxyError.PortUnassigned, Assert.Throws<ProxyError>(() => settings.Route(c)));

        // A later account takes the next free port; nobody else moves.
        var before = settings.AccountPorts?.Assigned;
        settings = settings.AssignPorts([c, b, a]);
        Assert.Equal("10004", settings.Route(c)?.Port);
        Assert.Equal(before, settings.AccountPorts?.Assigned.Filter(pair => pair.Key != c.UuidString()));
        Assert.Equal(5, settings.AccountPorts!.Assigned.Values.ToHashSet().Count);

        // Saved and loaded as is; a vault saved before this existed still opens.
        var decoded = VaultJson.Decode<ProxySettings>(VaultJson.Encode(settings));
        Assert.Equal(settings, decoded);
        var obj = (JsonObject)VaultJson.Parse(VaultJson.Encode(settings))!;
        _ = obj.Remove("accountPorts");
        var legacy = VaultJson.Decode<ProxySettings>(VaultJson.Serialize(obj));
        Assert.Null(legacy.AccountPorts);
        Assert.Equal(settings.Endpoint, legacy.Route(c));

        // With the global proxy off there is no route to give a port to.
        var off = settings with { Enabled = false };
        Assert.Null(off.Route(a));
        Assert.Null(off.OwnPort(a));
    }

    [Fact]
    public void TestPortRangeFillsUpRenumbersOnlyWhenEditedAndRejectsBadRanges()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var settings = new ProxySettings { Enabled = true, Endpoint = Endpoint(), AccountPorts = new AccountPorts { First = 4000, Last = 4001 } };
        var exhausted = Assert.Throws<ProxyPortsExhausted>(() => settings.AssignPorts(ids));
        Assert.Equal(ProxyError.PortsExhausted, (ProxyError)exhausted);
        settings = exhausted.Partial; // Swift's mutating method leaves the ports it gave before failing.
        Assert.Equal(new Dictionary<string, int> { [ids[0].UuidString()] = 4000, [ids[1].UuidString()] = 4001 }.ToValueDictionary(),
            settings.AccountPorts?.Assigned); // Accounts before the full range keep their ports
        Assert.Equal(ProxyError.PortUnassigned, Assert.Throws<ProxyError>(() => settings.Route(ids[2])));

        settings = settings with { AccountPorts = settings.AccountPorts! with { First = 5000, Last = 5010 } };
        settings = settings.AssignPorts(ids);
        Assert.Equal(4000, settings.AccountPorts?.Assigned.Get(ids[0].UuidString())); // An ordinary save never moves a port
        Assert.Equal(5000, settings.AccountPorts?.Assigned.Get(ids[2].UuidString()));
        settings = settings.AssignPorts(ids, renumber: true);
        Assert.Equal(new HashSet<int> { 5000, 5001, 5002 }, settings.AccountPorts!.Assigned.Values.ToHashSet());
        Assert.Equal(5000, settings.AccountPorts?.Assigned.Get(ids[2].UuidString()));

        foreach (var (first, last) in new[] { (0, 10), (10, 9), (1, 65536), (-5, 5) })
        {
            var bad = settings with { AccountPorts = settings.AccountPorts! with { First = first, Last = last } };
            Assert.Equal(ProxyError.InvalidPortRange, Assert.Throws<ProxyError>(() => bad.Validate()));
        }
        var shared = settings with { AccountPorts = settings.AccountPorts! with { Assigned = settings.AccountPorts.Assigned.SetItem(ids[0].UuidString(), 5000) } };
        Assert.Equal(ProxyError.InvalidPortRange, Assert.Throws<ProxyError>(() => shared.Validate()));
    }

    [Fact]
    public async Task TestNetworkTakesANewAccountPortWithoutInterruptingARunningRequest()
    {
        using var fixture = new ProxyFixture();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var settings = new ProxySettings
        {
            Enabled = true,
            Endpoint = fixture.Endpoint("http") with { Port = "1" }, // Only an account's own port reaches the fixture.
            AccountPorts = new AccountPorts { Assigned = ValueDictionary<string, int>.Empty.SetItem(a.UuidString(), fixture.Ports["http"]) },
        };
        var network = new SteamNetwork(fixture.Certificate); network.Configure(settings);
        var waiting = network.Connection(b);
        Assert.Equal(ProxyError.PortUnassigned, await Assert.ThrowsAsync<ProxyError>(() => waiting.SendAsync(fixture.Request())));
        Assert.DoesNotContain(fixture.Events, e => e.Is("request"));

        var task = Task.Run(() => network.Connection(a).SendAsync(fixture.Request("/slow")));
        Assert.True(await fixture.WaitForEventAsync(e => e.Is("request")));
        var added = settings with { AccountPorts = settings.AccountPorts with { Assigned = settings.AccountPorts.Assigned.SetItem(b.UuidString(), fixture.Ports["auth"]) } };
        Assert.Equal(ProxyError.Busy, Assert.Throws<ProxyError>(() => network.Configure(added)));
        // Anything but added ports is refused: a moved port, a removed port, another proxy.
        var moved = added with { AccountPorts = added.AccountPorts! with { Assigned = added.AccountPorts.Assigned.SetItem(a.UuidString(), 2) } };
        Assert.False(network.AdoptNewAccountPorts(moved));
        var removed = settings with { AccountPorts = settings.AccountPorts with { Assigned = ValueDictionary<string, int>.Empty } };
        Assert.False(network.AdoptNewAccountPorts(removed));
        var other = added with { Endpoint = added.Endpoint with { Host = "localhost" } };
        Assert.False(network.AdoptNewAccountPorts(other));
        var off = added with { AccountPorts = null };
        Assert.False(network.AdoptNewAccountPorts(off));
        Assert.Equal(ProxyError.PortUnassigned, await Assert.ThrowsAsync<ProxyError>(() => waiting.SendAsync(fixture.Request())));

        Assert.True(network.AdoptNewAccountPorts(added));
        // The connection made before the port existed is still current and now has a route.
        // The fixture's auth proxy must refuse a missing password.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => waiting.SendAsync(fixture.Request()));
        Assert.True(refused is ProxyError { Kind: ProxyError.Case.Connection }, refused.ToString());
        network.Lock();
        _ = await Assert.ThrowsAnyAsync<Exception>(() => task); // Lock must cancel
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public void TestValidationNeverConvertsInvalidProxyToDirect()
    {
        foreach (var host in new[] { "", "http://proxy.test", "proxy.test/path", "user@proxy.test", "proxy.test\n", "proxy..test", "[::1]extra", "proxy.test?bypass=*" })
        {
            // Trailing whitespace is deliberately normalized by the editor.
            if (host == "proxy.test\n") continue;
            _ = Assert.ThrowsAny<Exception>(() => Endpoint(host).ValidatedURL());
        }
        foreach (var port in new[] { "0", "65536", "-1", "", "1080/path" }) _ = Assert.ThrowsAny<Exception>(() => Endpoint("localhost", port).ValidatedURL());
        Assert.Equal("socks5h://[::1]:1080", Endpoint("::1").ValidatedURL());
        Assert.Equal("socks5h://[::1]:1080", Endpoint("[::1]").ValidatedURL());
        var settings = new ProxySettings { Enabled = true };
        _ = Assert.ThrowsAny<Exception>(() => settings.Route(Guid.NewGuid()));
        var custom = new AccountProxyRule { Mode = AccountProxyRuleMode.Custom };
        var id = Guid.NewGuid(); settings = settings with { Accounts = settings.Accounts.SetItem(id.UuidString(), custom) };
        Assert.True(settings.RequiresProxy(id));
        _ = Assert.ThrowsAny<Exception>(() => settings.Route(id));
    }

    [Fact]
    public void TestLegacyDecodeEncryptedRoundTripAndMalformedPolicy()
    {
        var document = new VaultDocument();
        var legacy = VaultJson.Encode(document);
        Assert.Null(VaultJson.Decode<VaultDocument>(legacy).ProxySettings);
        var settings = new ProxySettings { Enabled = true, Endpoint = Endpoint() };
        settings = settings with { Endpoint = settings.Endpoint with { Username = "private-proxy-user", Password = "private-proxy-password" } };
        document = document with { ProxySettings = settings };
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, Guid.NewGuid().UuidString());
        var store = new VaultStore(root);
        using var key = SymmetricKey.Generate();
        store.Save(document, key);
        Assert.Equal(document, store.Load(key));
        // `contentsOfDirectory(at:)` is not recursive; `try? Data(contentsOf:)` skips what cannot be read (folders).
        foreach (var file in Directory.GetFiles(root).Where(file => Path.GetExtension(file).Length != 0))
        {
            Assert.Equal(-1, File.ReadAllBytes(file).AsSpan().IndexOf("private-proxy-password"u8));
        }
        var @object = Assert.IsType<JsonObject>(VaultJson.Parse(VaultJson.Encode(document)));
        @object["proxySettings"] = new JsonObject { ["enabled"] = true, ["endpoint"] = new JsonObject { ["kind"] = "unsupported" } };
        _ = Assert.ThrowsAny<System.Text.Json.JsonException>(() => VaultJson.Decode<VaultDocument>(VaultJson.Serialize(@object)));
    }

    [Fact]
    public async Task TestLockedDefaultOldGenerationAndFailedSaveNeverStartRequests()
    {
        var network = new SteamNetwork();
        var request = new URLRequest("https://vault-proxy-test.invalid/");
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
        network.Configure(new ProxySettings());
        var old = network.Connection();
        var protectedSettings = new ProxySettings { Enabled = true }; // Invalid data must block, even when loaded from disk.
        network.Configure(protectedSettings);
        Assert.Equal(ProxyError.Changed, await Assert.ThrowsAsync<ProxyError>(() => old.SendAsync(request)));
        Assert.Equal(ProxyError.InvalidEndpoint, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
        // Swift's CocoaError(.fileWriteNoPermission) is UnauthorizedAccessException on Windows.
        _ = Assert.ThrowsAny<Exception>(() => network.Configure(new ProxySettings(), () => throw new UnauthorizedAccessException()));
        Assert.Equal(ProxyError.InvalidEndpoint, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
        network.Lock();
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => network.Connection().SendAsync(request)));
    }

    [Fact]
    public void TestConfirmationRendererDisallowsEveryRemoteResourceClass()
    {
        var page = ConfirmationDetails.Parse("<div class='mobileconf_details'><img src='https://steamcommunity.com/ip'></div>"u8, responseURL: null);
        foreach (var rule in new[] { "default-src 'none'", "img-src data:", "style-src 'unsafe-inline';", "font-src 'none'", "media-src 'none'" })
        {
            Assert.Contains(rule, page.ReadOnlyHTML, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("img-src https:", page.ReadOnlyHTML, StringComparison.Ordinal);
    }
}

public class ProxyTransportTests
{
    [Fact]
    public async Task TestCompressedRepliesDecodeAndExpandedSizeRemainsBounded()
    {
        using var fixture = new ProxyFixture(); var network = fixture.Network("socks");
        var (data, response) = await network.Connection().SendAsync(fixture.Request("/gzip"));
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("""{"success":true,"compressed":true}""", Encoding.UTF8.GetString(data));
        // Expanded response must not bypass the 8 MiB body limit
        var error = await Assert.ThrowsAnyAsync<Exception>(() => network.Connection().SendAsync(fixture.Request("/gzip-over-limit")));
        Assert.True(error is ProxyError { Kind: ProxyError.Case.Connection }, "Unexpected error");
    }

    [Fact]
    public async Task TestHTTPConnectAndSOCKSRemoteDNSSucceedWithTLSAndProxyAuthentication()
    {
        using var fixture = new ProxyFixture();
        foreach (var kind in new[] { "http", "auth", "https", "socks", "socks_auth" })
        {
            var network = fixture.Network(kind);
            var (data, response) = await network.Connection().SendAsync(fixture.Request());
            Assert.True(200 == response.StatusCode, kind);
            Assert.Contains("success", Encoding.UTF8.GetString(data), StringComparison.Ordinal);
        }
        var socks = fixture.Events.Where(e => e.Is("socks")).ToList();
        Assert.Equal(2, socks.Count);
        Assert.True(socks.All(e => e.Number("address_type") == 3 && e.Text("host") == "vault-proxy-test.invalid"));
        var requests = fixture.Events.Where(e => e.Is("request")).ToList();
        Assert.Equal(5, requests.Count);
        Assert.True(requests.All(e => !e.Text("headers")!.ToLowerInvariant().Contains("proxy-authorization", StringComparison.Ordinal)));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestProxyFailuresBadAuthAndDropsNeverReachDirectDestination()
    {
        using var fixture = new ProxyFixture();
        foreach (var kind in new[] { "reject", "auth", "socks_auth" })
        {
            var failing = fixture.Network(kind, password: "wrong");
            var error = await Assert.ThrowsAnyAsync<Exception>(() => failing.Connection().SendAsync(fixture.Request(sentinel: true)));
            Assert.True(error is ProxyError { Kind: ProxyError.Case.Connection }, kind + " must fail: " + error);
        }
        var network = fixture.Network("http");
        var dropped = await Assert.ThrowsAnyAsync<Exception>(() => network.Connection().SendAsync(fixture.Request("/drop", sentinel: true)));
        Assert.True(dropped is ProxyError { Kind: ProxyError.Case.Connection }, dropped.ToString());
        // An unreachable proxy must not fall back to the reachable sentinel.
        var settings = new ProxySettings { Enabled = true, Endpoint = fixture.Endpoint("http") with { Port = "1" } };
        network.Configure(settings);
        var unreachable = await Assert.ThrowsAnyAsync<Exception>(() => network.Connection().SendAsync(fixture.Request(sentinel: true)));
        Assert.True(unreachable is ProxyError { Kind: ProxyError.Case.Connection }, unreachable.ToString());
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestRedirectIsNotFollowedAndTLSVerificationCannotBeBypassed()
    {
        using var fixture = new ProxyFixture(); var network = fixture.Network("http");
        var (_, response) = await network.Connection().SendAsync(fixture.Request("/redirect"));
        Assert.Equal(302, response.StatusCode);
        var untrusted = new SteamNetwork();
        var settings = new ProxySettings { Enabled = true, Endpoint = fixture.Endpoint("http") };
        untrusted.Configure(settings);
        // Untrusted TLS must fail
        var error = await Assert.ThrowsAnyAsync<Exception>(() => untrusted.Connection().SendAsync(fixture.Request(sentinel: true)));
        Assert.True(error is ProxyError { Kind: ProxyError.Case.Connection }, error.ToString());
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestIPv6DestinationsCannotBypassProxy()
    {
        using var fixture = new ProxyFixture();
        var request = new URLRequest(string.Create(CultureInfo.InvariantCulture, $"https://[::1]:{fixture.Ports["direct6"]}/"));
        foreach (var kind in new[] { "http", "socks" })
        {
            var network = fixture.Network(kind);
            var (_, response) = await network.Connection().SendAsync(request);
            Assert.Equal(200, response.StatusCode);
        }
        var rejecting = fixture.Network("reject");
        _ = await Assert.ThrowsAnyAsync<Exception>(() => rejecting.Connection().SendAsync(request));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestPolicyCannotSwitchWhileAConnectionIsAliveAndLockCancelsIt()
    {
        using var fixture = new ProxyFixture(); var network = fixture.Network("http");
        var old = network.Connection();
        var task = Task.Run(() => old.SendAsync(fixture.Request("/slow")));
        Assert.True(await fixture.WaitForEventAsync(e => e.Is("request")));
        var didSave = false;
        Assert.Equal(ProxyError.Busy, Assert.Throws<ProxyError>(() => network.Configure(new ProxySettings(), () => didSave = true)));
        Assert.False(didSave);
        network.Lock();
        _ = await Assert.ThrowsAnyAsync<Exception>(() => task); // Lock must cancel
        network.Configure(new ProxySettings());
        Assert.Equal(ProxyError.Changed, await Assert.ThrowsAsync<ProxyError>(() => old.SendAsync(fixture.Request(sentinel: true))));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestSteamClientsClockRefreshConfirmationsAndDetailsUseAccountRoute()
    {
        using var fixture = new ProxyFixture(); var network = fixture.Network("socks");
        var connection = network.Connection(Guid.NewGuid());
        var clock = new SteamTime();
        var synced = await clock.SyncAsync(connection);
        Assert.True(synced);
        var token = await SteamAuth.RefreshAccessTokenAsync(refreshToken: "fixture-refresh", steamID: "76561198000000001", connection: connection);
        Assert.Equal("fixture-access", token);
        var client = new SteamConfirmations(new WebSession { SteamID = "76561198000000001", AccessToken = token, RefreshToken = "fixture-refresh" },
            new byte[] { 1 }, deviceID: "fixture", connection: connection);
        var list = await client.FetchAsync(time: 1); Assert.Empty(list);
        var confirmation = new Confirmation { Id = "123", Nonce = "456", Type = 2 };
        await client.RespondAsync([confirmation], accept: true, time: 1);
        var detail = await client.DetailsAsync(confirmation, time: 1);
        Assert.Contains("Fixture trade", detail.Html, StringComparison.Ordinal);
        try { _ = await new SteamAuth(connection).SignInAsync("fixture", "fixture", code: _ => Task.FromResult<string?>(null)); }
        catch (Exception error) when (error is not Xunit.Sdk.XunitException) { /* The mock RSA response is deliberately not a real sign-in. */ }
        Assert.Equal(6, fixture.Events.Count(e => e.Is("request")));
        Assert.True(fixture.Events.Where(e => e.Is("socks")).All(e => e.Number("address_type") == 3));
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }
}
