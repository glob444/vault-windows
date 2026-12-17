using System.Text;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/CredentialSteamTests.swift. The tests that start ProxyFixture need the managed
// transport (Transport/) to pass.

public class CredentialSteamTests
{
    private const string SteamID = "76561198000000001";
    private static CredentialBytes Bytes(string value) => new(Encoding.UTF8.GetBytes(value));
    private static string Text(CredentialBytes value) => value.WithBytes(span => Encoding.UTF8.GetString(span));

    private static SteamNetwork Network(ProxyFixture fixture)
    {
        var network = new SteamNetwork(fixture.Certificate);
        var settings = new CredentialProxySettings
        {
            Enabled = true,
            Endpoint = new CredentialProxyEndpoint(ProxyEndpointKind.Socks5, "127.0.0.1", (ushort)fixture.Ports["socks"]),
        };
        network.Configure(settings); return network;
    }

    [Fact]
    public void TestPercentEncodingPreservesBinaryAndRepeatedFormKeys()
    {
        var body = CredentialForm.Encode([("refresh_token", Bytes("a+b c/=&é")), ("ck[]", Bytes("one")), ("ck[]", new CredentialBytes(new byte[] { 0, 255 }))]);
        Assert.Equal("refresh_token=a%2Bb%20c%2F%3D%26%C3%A9&ck[]=one&ck[]=%00%FF", Text(body));
        _ = Assert.ThrowsAny<Exception>(() => CredentialForm.Encode([("x&injected", Bytes("test"))]));
        Assert.True(CredentialForm.Encode([]).Count == 0);
    }

    [Fact]
    public void TestCookieCompatibilityCSRFReplacementIsolationAndErasure()
    {
        CredentialBytes token = Bytes("fixture-access"), csrf = Bytes("fixture-session");
        var session = new CredentialWebSession(SteamID, accessToken: token, sessionID: csrf);
        token.Zeroize(); csrf.Zeroize();
        var legacy = new WebSession { SteamID = SteamID, AccessToken = "fixture-access", RefreshToken = "never-in-cookies", SessionID = "fixture-session" };
        Assert.Equal(legacy.CookieHeaderFor(mobile: false), Text(session.CookieHeader(mobile: false)));
        Assert.Equal(legacy.CookieHeaderFor(mobile: true), Text(session.CookieHeader(mobile: true)));
        var before = session.CookieHeader(mobile: false);
        session.ReplaceAccessToken(Bytes("replacement-access")); session.ReplaceSessionID(Bytes("replacement-session"));
        Assert.Equal("replacement-session", Text(session.SessionID()));
        Assert.Contains("replacement-access", Text(session.CookieHeader(mobile: false)));
        Assert.DoesNotContain("replacement", Text(before));
        var other = new CredentialWebSession("76561198000000002", accessToken: Bytes("other-access"));
        Assert.DoesNotContain("replacement-access", Text(other.CookieHeader(mobile: false)));
        session.Zeroize();
        _ = Assert.ThrowsAny<Exception>(() => session.CookieHeader(mobile: false)); _ = Assert.ThrowsAny<Exception>(() => session.SessionID());
        _ = Assert.ThrowsAny<Exception>(() => session.ReplaceAccessToken(Bytes("new")));
        Assert.DoesNotContain("other-access", NetglueRedaction.Reflecting(other)); Assert.True(NetglueRedaction.MirrorIsEmpty(other));
        Assert.Equal(24, other.SessionID().Count);
        foreach (var invalid in new[] { "", "bad;cookie", "bad\nvalue", "bad%value" })
        {
            _ = Assert.ThrowsAny<Exception>(() => new CredentialWebSession(SteamID, accessToken: Bytes(invalid)));
        }
    }

    [Fact]
    public async Task TestMintUsesExistingProtocolWithoutRenewalAndReturnsOwnedBytes()
    {
        using var fixture = new ProxyFixture(); var network = Network(fixture);
        var token = await SteamAuth.RefreshAccessTokenAsync(refreshToken: Bytes("fixture+refresh token"), steamID: SteamID, connection: network.Connection(Guid.NewGuid()));
        Assert.Equal("fixture-access", Text(token));
        var form = fixture.Events.FirstOrDefault(e => e.Is("fixture_form"))?.Text("body");
        Assert.Equal("refresh_token=fixture%2Brefresh%20token&steamid=76561198000000001&renewal_type=0", form);
        token.Zeroize(); Assert.Equal(0, token.Count);
        Assert.DoesNotContain(fixture.Events, e => e.Is("DIRECT_LEAK"));
    }

    [Fact]
    public async Task TestMintRejectsInvalidAndRefusedResponsesWithoutEchoingSecrets()
    {
        using var fixture = new ProxyFixture(); var network = Network(fixture);
        foreach (var mode in new[] { "empty", "missing", "null", "wrong-type", "duplicate", "malformed", "control", "error", "oversized", "http" })
        {
            try
            {
                _ = await SteamAuth.RefreshAccessTokenAsync(refreshToken: Bytes("fixture-" + mode), steamID: SteamID, connection: network.Connection());
                Assert.Fail(mode);
            }
            catch (Exception error) when (error is not Xunit.Sdk.XunitException)
            {
                Assert.Equal(mode == "http" ? CredentialSteamError.Http(403) : CredentialSteamError.SessionExpired, error as CredentialSteamError);
                Assert.DoesNotContain("FIXTURE_SECRET_CANARY", error.ToString());
            }
        }
    }

    [Fact]
    public void TestByteConfirmationSigningMatchesExistingMathAndRejectsErasedSecret()
    {
        var data = new byte[] { 1, 2, 3, 4, 128, 255 };
        var secret = new CredentialBytes(data);
        foreach (var tag in new[] { "conf", "accept", "reject", new string('x', 40) })
        {
            var signature = SteamGuard.ConfirmationKey(secret, time: 1_700_000_000, tag: tag);
            Assert.Equal(SteamGuard.ConfirmationKey(data, time: 1_700_000_000, tag: tag), Text(signature));
            signature.Zeroize(); Assert.Equal(0, signature.Count);
        }
        secret.Zeroize();
        _ = Assert.ThrowsAny<Exception>(() => SteamGuard.ConfirmationKey(secret, time: 1, tag: "conf"));
    }

    [Fact]
    public async Task TestConfirmationListSingleAndBatchRequestsPreserveCorrelationAndNonceBytes()
    {
        using var fixture = new ProxyFixture(); var network = Network(fixture);
        var session = new CredentialWebSession(SteamID, accessToken: Bytes("fixture-access"), sessionID: Bytes("fixture-session"));
        var client = new CredentialSteamConfirmations(session, identitySecret: Bytes("fixture-identity"), deviceID: "fixture-list", connection: network.Connection(Guid.NewGuid()));
        var list = await client.FetchAsync(time: 1);
        Assert.Equal(["123", "124"], list.Select(c => c.Id)); Assert.Equal(["789", "790"], list.Select(c => c.CreatorID));
        Assert.True(list.All(c => c.Kind == ConfirmationKind.Trade));
        Assert.Equal(["456", "18446744073709551615"], list.Select(c => Text(c.Nonce)));
        await client.RespondAsync([list[0]], accept: true, time: 2);
        await client.RespondAsync(list, accept: false, time: 3);
        var requests = fixture.Events.Where(e => e.Is("request")).ToList();
        Assert.Equal(3, requests.Count);
        Assert.StartsWith("GET /mobileconf/ajaxop?op=allow&", requests[1].Text("request") ?? "", StringComparison.Ordinal);
        Assert.Contains("tag=accept&cid=123&ck=456", requests[1].Text("request") ?? "", StringComparison.Ordinal);
        Assert.StartsWith("POST /mobileconf/multiajaxop ", requests[2].Text("request") ?? "", StringComparison.Ordinal);
        var form = fixture.Events.LastOrDefault(e => e.Is("fixture_form"))?.Text("body");
        Assert.StartsWith("op=cancel&", form ?? "", StringComparison.Ordinal);
        Assert.Contains("tag=reject&cid[]=123&ck[]=456&cid[]=124&ck[]=18446744073709551615", form ?? "", StringComparison.Ordinal);
        Assert.True(requests.All(e => e.Text("headers")?.Contains("mobileClient=android", StringComparison.Ordinal) == true));
        foreach (var confirmation in list) confirmation.Zeroize();
        Assert.True(list.All(c => c.Nonce.Count == 0));
        client.Zeroize();
        Assert.Equal(CredentialSteamError.InvalidInput, await Assert.ThrowsAsync<CredentialSteamError>(() => client.FetchAsync(time: 4)));
    }

    [Fact]
    public async Task TestConfirmationErrorsRemainFixedAndNeedAuthDoesNotRequireSuccessField()
    {
        using var fixture = new ProxyFixture(); var network = Network(fixture);
        var session = new CredentialWebSession(SteamID, accessToken: Bytes("fixture-access"));
        foreach (var (mode, expected) in new[] { ("needauth", CredentialSteamError.SessionExpired), ("login", CredentialSteamError.SessionExpired),
                     ("forbidden", CredentialSteamError.SessionExpired), ("error", CredentialSteamError.Rejected), ("malformed", CredentialSteamError.BadResponse) })
        {
            var client = new CredentialSteamConfirmations(session, identitySecret: Bytes("fixture-identity"), deviceID: "fixture-" + mode, connection: network.Connection());
            try { _ = await client.FetchAsync(time: 1); Assert.Fail(mode); }
            catch (Exception error) when (error is not Xunit.Sdk.XunitException)
            {
                Assert.Equal(expected, error as CredentialSteamError); Assert.DoesNotContain("FIXTURE_SECRET_CANARY", error.Message);
            }
            try { await client.RespondAsync([new CredentialConfirmation(id: "123", nonce: Bytes("456"), type: 2)], accept: true, time: 2); Assert.Fail(mode); }
            catch (Exception error) when (error is not Xunit.Sdk.XunitException)
            {
                Assert.Equal(expected, error as CredentialSteamError); Assert.DoesNotContain("FIXTURE_SECRET_CANARY", error.Message);
            }
        }
    }
}
