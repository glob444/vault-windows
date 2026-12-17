using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vault.Core.Tests;

/// <summary>
/// Tests of the Steam package beyond the Swift suite, none of which touch the network: the exact bytes of every
/// request (through the real SteamNetwork over a recording transfer, or SteamAuth's injected send), the parsing
/// of malformed and hostile replies, each error mapping, RSA, and confirmation keys computed independently
/// (Python's hmac/hashlib/base64).
/// </summary>
public class SteamProtocolTests
{
    private const string SteamID = "76561198000000001";
    private const string MobileUA = "Dalvik/2.1.0 (Linux; U; Android 9; Valve Steam App Version/3)";
    private static CredentialBytes Bytes(string value) => new(Encoding.UTF8.GetBytes(value));
    private static string Text(CredentialBytes value) => value.WithBytes(span => Encoding.UTF8.GetString(span));

    // MARK: - SteamAuth over an injected send

    private sealed class SteamFakeServer
    {
        private readonly Lock gate = new();
        private readonly List<URLRequest> requests = [];
        public Func<string, URLRequest, (byte[] Data, int Status, Dictionary<string, string> Headers)> Answer { get; set; } =
            (_, _) => ([], 200, new() { ["x-eresult"] = "1" });
        public Action<string>? OnSend { get; set; }

        public IReadOnlyList<URLRequest> Requests
        {
            get { lock (gate) return [.. requests]; }
        }

        public static string Method(URLRequest request)
        {
            var path = request.Url.OriginalString[SteamAuth.Base.Length..];
            return path[..path.IndexOf('/', StringComparison.Ordinal)];
        }

        public Task<(byte[] Data, HTTPURLResponse Response)> Send(URLRequest request, CancellationToken cancellationToken)
        {
            lock (gate) requests.Add(request);
            var method = Method(request);
            OnSend?.Invoke(method);
            var (data, status, headers) = Answer(method, request);
            return Task.FromResult((data, new HTTPURLResponse(request.Url, status, headers)));
        }

        public SteamAuth Auth() => new(Send);
    }

    private static Dictionary<string, string> Eresult(string value, string? message = null)
    {
        var headers = new Dictionary<string, string> { ["x-eresult"] = value };
        if (message is not null) headers["x-error_message"] = message;
        return headers;
    }

    /// <summary>The protobuf of a call's form body: "input_protobuf_encoded=" and percent-encoded standard base64.</summary>
    private static ProtobufReader Body(URLRequest request)
    {
        var text = Encoding.UTF8.GetString(request.HttpBody!);
        Assert.StartsWith("input_protobuf_encoded=", text, StringComparison.Ordinal);
        return new ProtobufReader(SwiftBase64.Decode(Uri.UnescapeDataString(text["input_protobuf_encoded=".Length..]))!);
    }

    private static byte[] RsaReply(RSA key, ulong timestamp)
    {
        var parameters = key.ExportParameters(false);
        var w = new ProtobufWriter();
        w.String(1, Convert.ToHexString(parameters.Modulus!));
        w.String(2, Convert.ToHexString(parameters.Exponent!));
        w.Varint(3, timestamp);
        return w.Data;
    }

    private static byte[] BeginReply(ulong clientID, byte[] requestID, ulong steamID, float? interval, params ulong[] allowed)
    {
        var head = new ProtobufWriter();
        head.Varint(1, clientID);
        head.Bytes(2, requestID);
        // Field 3 is a float: fixed32, wire type 5 (tag 0x1D), which ProtobufWriter does not write.
        byte[] middle = interval is { } seconds ? [0x1D, .. BitConverter.GetBytes(seconds)] : [];
        var tail = new ProtobufWriter();
        foreach (var type in allowed) { var m = new ProtobufWriter(); m.Varint(1, type); m.String(2, "f***@example.test"); tail.Message(4, m); }
        tail.Varint(5, steamID);
        return [.. head.Data, .. middle, .. tail.Data];
    }

    private static byte[] PollReply(ulong? newClientID = null, string? refresh = null, string? access = null, string? account = null)
    {
        var w = new ProtobufWriter();
        if (newClientID is { } id) w.Varint(1, id);
        if (refresh is not null) w.String(3, refresh);
        if (access is not null) w.String(4, access);
        if (account is not null) w.String(6, account);
        return w.Data;
    }

    [Fact]
    public async Task TestRsaKeyRequestEncodesTheQueryAsFoundationDoes()
    {
        var server = new SteamFakeServer();
        var reply = new ProtobufWriter(); reply.String(1, "C0FFEE"); reply.String(2, "010001"); reply.Varint(3, 12345);
        server.Answer = (_, _) => (reply.Data, 200, Eresult("1"));
        var info = await server.Auth().RsaKeyAsync("???>?");
        Assert.Equal(new SteamAuth.RSAInfo("C0FFEE", "010001", 12345), info);
        // protobuf 0A 05 "???>?" is base64 "CgU/Pz8+Pw==": "+" -> %2B, "=" -> %3D, "/" stays.
        var request = server.Requests.Single();
        Assert.Equal("https://api.steampowered.com/IAuthenticationService/GetPasswordRSAPublicKey/v1/?input_protobuf_encoded=CgU/Pz8%2BPw%3D%3D&origin=SteamMobile",
            request.Url.OriginalString);
        Assert.Equal("GET", request.HttpMethod);
        Assert.Null(request.HttpBody);
        Assert.Equal(new Dictionary<string, string>
        {
            ["User-Agent"] = "okhttp/4.9.2",
            ["Cookie"] = "mobileClient=android; mobileClientVersion=777777 3.10.3",
            ["Accept"] = "application/json, text/plain, */*",
        }, request.AllHTTPHeaderFields.ToDictionary());
        Assert.Equal("https://api.steampowered.com/IAuthenticationService/GetPasswordRSAPublicKey/v1/?input_protobuf_encoded=CgdmaXh0dXJl&origin=SteamMobile",
            SteamAuth.RsaKeyURL("CgdmaXh0dXJl"));

        foreach (var missing in new[] { 1, 2, 3 })
        {
            var partial = new ProtobufWriter();
            if (missing != 1) partial.String(1, "C0FFEE");
            if (missing != 2) partial.String(2, "010001");
            if (missing != 3) partial.Varint(3, 1);
            server.Answer = (_, _) => (partial.Data, 200, Eresult("1"));
            Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => server.Auth().RsaKeyAsync("a")));
        }
    }

    [Fact]
    public async Task TestCallPostsAPercentEncodedBase64Form()
    {
        var server = new SteamFakeServer();
        var body = new ProtobufWriter(); body.Varint(1, 7); // 08 07 = "CAc="
        _ = await server.Auth().CallAsync("PollAuthSessionStatus", body);
        var request = server.Requests.Single();
        Assert.Equal("https://api.steampowered.com/IAuthenticationService/PollAuthSessionStatus/v1/", request.Url.OriginalString);
        Assert.Equal("POST", request.HttpMethod);
        Assert.Equal("input_protobuf_encoded=CAc%3D", Encoding.UTF8.GetString(request.HttpBody!));
        Assert.Equal(new Dictionary<string, string>
        {
            ["Content-Type"] = "application/x-www-form-urlencoded",
            ["User-Agent"] = "okhttp/4.9.2",
            ["Cookie"] = "mobileClient=android; mobileClientVersion=777777 3.10.3",
            ["Accept"] = "application/json, text/plain, */*",
        }, request.AllHTTPHeaderFields.ToDictionary());
        // "+" and "/" in the base64 are percent-encoded in a form body: FA 01 03 FB FF BF is "+gED+/+/".
        server = new SteamFakeServer();
        var binary = new ProtobufWriter(); binary.Bytes(31, new byte[] { 0xFB, 0xFF, 0xBF });
        _ = await server.Auth().CallAsync("X", binary);
        Assert.Equal("input_protobuf_encoded=%2BgED%2B%2F%2B%2F", Encoding.UTF8.GetString(server.Requests.Single().HttpBody!));
    }

    [Fact]
    public void TestParseMapsEresultHeaderAndStatus()
    {
        static (byte[], HTTPURLResponse) Reply(int status, Dictionary<string, string>? headers = null, byte[]? data = null) =>
            (data ?? [], new HTTPURLResponse(new Uri("https://api.steampowered.com/"), status, headers));
        var seen = new List<long>();
        void Record(long value) => seen.Add(value);
        // No header: 200 is success, anything else is eresult 2.
        Assert.Empty(SteamAuth.Parse(Reply(200), Record).Fields);
        Assert.Equal(SteamWebError.Eresult(2, null), Assert.Throws<SteamWebError>(() => SteamAuth.Parse(Reply(500), Record)));
        Assert.Equal(SteamWebError.Eresult(2, null), Assert.Throws<SteamWebError>(() => SteamAuth.Parse(Reply(204), Record)));
        // A header that Int() cannot read falls back the same way.
        Assert.Equal(SteamWebError.Eresult(2, null), Assert.Throws<SteamWebError>(() => SteamAuth.Parse(Reply(500, Eresult(" 1")), Record)));
        _ = SteamAuth.Parse(Reply(200, Eresult("x")), Record);
        _ = SteamAuth.Parse(Reply(200, Eresult("+1")), Record);
        // eresult 1 with a failing status is an HTTP error; the eresult wins over the status otherwise.
        Assert.Equal(SteamWebError.Http(503), Assert.Throws<SteamWebError>(() => SteamAuth.Parse(Reply(503, Eresult("1")), Record)));
        Assert.Equal(SteamWebError.Eresult(84, "Rate"), Assert.Throws<SteamWebError>(() => SteamAuth.Parse(Reply(200, Eresult("84", "Rate")), Record)));
        Assert.Equal(SteamWebError.Eresult(int.MaxValue, null), Assert.Throws<SteamWebError>(() => SteamAuth.Parse(Reply(200, Eresult("99999999999")), Record)));
        Assert.Equal(new long[] { 2, 2, 2, 84, 99999999999 }, seen);
        // Header lookup ignores case, as Foundation's does.
        Assert.Equal(SteamWebError.Eresult(5, "m"), Assert.Throws<SteamWebError>(() =>
            SteamAuth.Parse(Reply(200, new() { ["X-ERESULT"] = "5", ["X-Error_Message"] = "m" }), Record)));
        // The handler's own error replaces the generic one.
        Assert.Equal(SteamWebError.InvalidPassword, Assert.Throws<SteamWebError>(() =>
            SteamAuth.Parse(Reply(200, Eresult("5")), r => { if (r == 5) throw SteamWebError.InvalidPassword; })));
        _ = Assert.Throws<ProtobufError>(() => SteamAuth.Parse(Reply(200, Eresult("1"), [0x0A, 0x05, 0x01]), Record));
    }

    [Fact]
    public async Task TestSignInSendsTheMobileAppsProtobufAndReturnsTokens()
    {
        using var key = RSA.Create(2048);
        var server = new SteamFakeServer();
        var requestID = new byte[] { 9, 8, 7 };
        server.Answer = (method, _) => method switch
        {
            "GetPasswordRSAPublicKey" => (RsaReply(key, 98765), 200, Eresult("1")),
            "BeginAuthSessionViaCredentials" => (BeginReply(111, requestID, 76561198000000001, 0.25f, 3), 200, Eresult("1")),
            "UpdateAuthSessionWithSteamGuardCode" => ([], 200, Eresult("1")),
            "PollAuthSessionStatus" => (PollReply(newClientID: 0, refresh: "refresh-token", access: "access-token", account: "steam_name"), 200, Eresult("1")),
            _ => throw new InvalidOperationException(method),
        };
        var codes = 0;
        var tokens = await server.Auth().SignInAsync("login name", "pässword", code: _ => { codes++; return Task.FromResult<string?>("AB2CD"); });
        Assert.Equal(new SteamAuth.Tokens { SteamID = SteamID, AccessToken = "access-token", RefreshToken = "refresh-token", AccountName = "steam_name" }, tokens);
        Assert.Equal(1, codes);
        var requests = server.Requests;
        Assert.Equal(["GetPasswordRSAPublicKey", "BeginAuthSessionViaCredentials", "UpdateAuthSessionWithSteamGuardCode", "PollAuthSessionStatus"],
            requests.Select(SteamFakeServer.Method));

        var begin = Body(requests[1]);
        Assert.Equal("login name", begin.String(2));
        var cipher = SwiftBase64.Decode(begin.String(3))!;
        Assert.Equal(256, cipher.Length);
        Assert.Equal("pässword", Encoding.UTF8.GetString(key.Decrypt(cipher, RSAEncryptionPadding.Pkcs1)));
        Assert.Equal(98765UL, begin.UInt64(4));
        Assert.True(begin.Bool(5));
        Assert.Equal(1UL, begin.UInt64(7));
        Assert.Equal("Mobile", begin.String(8));
        var details = begin.Messages(9).Single();
        Assert.Equal("Galaxy S25", details.String(1));
        Assert.Equal(3UL, details.UInt64(2));
        Assert.Equal(unchecked((ulong)-500L), details.UInt64(3));
        Assert.Equal(528UL, details.UInt64(4));
        Assert.Equal(new long[] { 2, 3, 4, 5, 7, 8, 9 }, begin.Fields.Keys.Order());
        Assert.IsType<ProtobufValue.Varint>(begin.Fields[4][0]);

        var update = Body(requests[2]);
        Assert.Equal(111UL, update.UInt64(1));
        Assert.IsType<ProtobufValue.Fixed64>(update.Fields[2][0]);
        Assert.Equal(76561198000000001UL, update.UInt64(2));
        Assert.Equal("AB2CD", update.String(3));
        Assert.Equal(3UL, update.UInt64(4));

        var poll = Body(requests[3]);
        Assert.Equal(111UL, poll.UInt64(1));
        Assert.Equal(requestID, poll.Data(2));
    }

    [Fact]
    public async Task TestSignInErrorsKeepSteamsMeaning()
    {
        using var key = RSA.Create(2048);
        async Task<Exception> Fail(Func<string, URLRequest, (byte[] Data, int Status, Dictionary<string, string> Headers)?> answer,
            Func<CancellationToken, Task<string?>>? code = null, Func<string?, CancellationToken, Task<string>>? emailCode = null)
        {
            var server = new SteamFakeServer
            {
                Answer = (method, request) => answer(method, request) ?? (method switch
                {
                    "GetPasswordRSAPublicKey" => (RsaReply(key, 1), 200, Eresult("1")),
                    "BeginAuthSessionViaCredentials" => (BeginReply(1, [1], 2, null, 3), 200, Eresult("1")),
                    _ => ([], 200, Eresult("1")),
                }),
            };
            return await Assert.ThrowsAnyAsync<Exception>(() =>
                server.Auth().SignInAsync("a", "b", emailCode, code ?? (_ => Task.FromResult<string?>("CODE"))));
        }
        const string rate = "Steam is rate limiting sign-ins for this account. Try again in a few minutes.";
        Assert.Equal(SteamWebError.InvalidPassword, await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? ([], 200, Eresult("5")) : null));
        Assert.Equal(SteamWebError.Steam(rate), await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? ([], 200, Eresult("84")) : null));
        Assert.Equal(SteamWebError.Steam(rate), await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? ([], 200, Eresult("87")) : null));
        Assert.Equal(SteamWebError.Eresult(65, "nope"), await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? ([], 200, Eresult("65", "nope")) : null));
        Assert.Equal(SteamWebError.Eresult(5, null), await Fail((m, _) => m == "GetPasswordRSAPublicKey" ? ([], 200, Eresult("5")) : null));
        // A started session without its ids: Steam's own text (field 8), else Vault's.
        var withText = new ProtobufWriter(); withText.Varint(1, 1); withText.String(8, "Steam says no");
        Assert.Equal(SteamWebError.Steam("Steam says no"), await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? (withText.Data, 200, Eresult("1")) : null));
        Assert.Equal(SteamWebError.Steam("Steam did not start a sign-in session."),
            await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? ([], 200, Eresult("1")) : null));
        // Device code.
        Assert.Equal(SteamWebError.Steam("This account has no Guard secret in the vault."),
            await Fail((_, _) => null, code: _ => Task.FromResult<string?>(null)));
        Assert.Equal(SteamWebError.GuardCodeRejected, await Fail((m, _) => m == "UpdateAuthSessionWithSteamGuardCode" ? ([], 200, Eresult("88")) : null));
        Assert.Equal(SteamWebError.Eresult(65, null), await Fail((m, _) => m == "UpdateAuthSessionWithSteamGuardCode" ? ([], 200, Eresult("65")) : null));
        // Email code: no handler is needsEmailCode with Steam's hint.
        Assert.Equal(SteamWebError.NeedsEmailCode("f***@example.test"),
            await Fail((m, _) => m == "BeginAuthSessionViaCredentials" ? (BeginReply(1, [1], 2, null, 2), 200, Eresult("1")) : null));
        // An RSA key that is not hex.
        var bad = new ProtobufWriter(); bad.String(1, "XYZ"); bad.String(2, "010001"); bad.Varint(3, 1);
        Assert.Equal(SteamWebError.BadResponse, await Fail((m, _) => m == "GetPasswordRSAPublicKey" ? (bad.Data, 200, Eresult("1")) : null));
        // An interval Swift cannot turn into nanoseconds (it traps) is refused.
        Assert.Equal(SteamWebError.BadResponse, await Fail((m, _) => m switch
        {
            "BeginAuthSessionViaCredentials" => (BeginReply(1, [1], 2, 1e30f), 200, Eresult("1")),
            _ => null,
        }));
    }

    [Fact]
    public async Task TestPollFollowsANewClientIDAndMintsAMissingAccessTokenOverTheConnection()
    {
        using var key = RSA.Create(2048);
        var server = new SteamFakeServer();
        var polls = 0;
        server.Answer = (method, request) => method switch
        {
            "GetPasswordRSAPublicKey" => (RsaReply(key, 1), 200, Eresult("1")),
            "BeginAuthSessionViaCredentials" => (BeginReply(10, [4], 76561198000000001, 0.1f), 200, Eresult("1")),
            _ => ++polls == 1 ? (PollReply(newClientID: 20), 200, Eresult("1")) : (PollReply(refresh: "r", access: ""), 200, Eresult("1")),
        };
        // The injected send has no SteamConnection, so the mint goes to the blocked one, as in Swift.
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() =>
            server.Auth().SignInAsync("a", "b", code: _ => Task.FromResult<string?>(null))));
        var pollBodies = server.Requests.Where(r => SteamFakeServer.Method(r) == "PollAuthSessionStatus").Select(Body).ToList();
        Assert.Equal([10UL, 20UL], pollBodies.Select(p => p.UInt64(1)!.Value));
    }

    [Fact]
    public async Task TestCancellationStopsThePollAndTheEmailChallenge()
    {
        using var key = RSA.Create(2048);
        using var cancel = new CancellationTokenSource();
        var server = new SteamFakeServer
        {
            Answer = (method, _) => method switch
            {
                "GetPasswordRSAPublicKey" => (RsaReply(key, 1), 200, Eresult("1")),
                "BeginAuthSessionViaCredentials" => (BeginReply(1, [1], 2, 60f), 200, Eresult("1")),
                _ => (PollReply(), 200, Eresult("1")),
            },
            OnSend = method => { if (method == "PollAuthSessionStatus") cancel.Cancel(); },
        };
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            server.Auth().SignInAsync("a", "b", code: _ => Task.FromResult<string?>(null), cancellationToken: cancel.Token));

        using var second = new CancellationTokenSource();
        var email = new SteamFakeServer();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => email.Auth().CompleteEmailChallengeAsync(1, 2, null, (_, _) =>
        {
            second.Cancel(); return Task.FromResult("CODE");
        }, second.Token));
        Assert.Empty(email.Requests);
    }

    [Fact]
    public async Task TestEmailChallengeChecksTheCodeAndMapsRejection()
    {
        var server = new SteamFakeServer();
        Task Run(string value) => server.Auth().CompleteEmailChallengeAsync(42, 76561198000000001, "hint", (hint, _) =>
        {
            Assert.Equal("hint", hint); return Task.FromResult(value);
        });
        Assert.Equal(SteamWebError.GuardCodeRejected, await Assert.ThrowsAsync<SteamWebError>(() => Run("")));
        Assert.Equal(SteamWebError.GuardCodeRejected, await Assert.ThrowsAsync<SteamWebError>(() => Run(new string('A', 33))));
        Assert.Empty(server.Requests);
        await Run(new string('A', 32));
        // Swift counts Characters: 32 accented letters written with combining marks are 32, not 64.
        await Run(string.Concat(Enumerable.Repeat("é", 32)));
        var body = Body(server.Requests[0]);
        Assert.Equal(42UL, body.UInt64(1));
        Assert.IsType<ProtobufValue.Fixed64>(body.Fields[2][0]);
        Assert.Equal(76561198000000001UL, body.UInt64(2));
        Assert.Equal(new string('A', 32), body.String(3));
        Assert.Equal(2UL, body.UInt64(4));
        foreach (var result in new[] { "65", "88" })
        {
            server.Answer = (_, _) => ([], 200, Eresult(result));
            Assert.Equal(SteamWebError.Steam("Steam rejected the email sign-in code. Start setup again for a fresh code."),
                await Assert.ThrowsAsync<SteamWebError>(() => Run("CODE")));
        }
        server.Answer = (_, _) => ([], 200, Eresult("2"));
        Assert.Equal(SteamWebError.Eresult(2, null), await Assert.ThrowsAsync<SteamWebError>(() => Run("CODE")));
    }

    // MARK: - RSA

    [Fact]
    public void TestRSAValidatesTheKeyAndPlaintext()
    {
        using var key = RSA.Create(1024);
        var parameters = key.ExportParameters(false);
        var modulus = Convert.ToHexString(parameters.Modulus!);
        // Leading zeros and odd length are accepted; upper and lower case alike.
        var cipher = SteamRSA.EncryptPKCS1("hi"u8, "0000" + modulus.ToLowerInvariant(), "10001");
        Assert.Equal("hi", Encoding.UTF8.GetString(key.Decrypt(cipher, RSAEncryptionPadding.Pkcs1)));
        Assert.Equal(128, cipher.Length);
        // PKCS#1 v1.5 is randomized.
        Assert.NotEqual(cipher, SteamRSA.EncryptPKCS1("hi"u8, modulus, "010001"));
        Assert.Equal(SteamWebError.BadResponse, Assert.Throws<SteamWebError>(() => SteamRSA.EncryptPKCS1("x"u8, "zz", "010001")));
        Assert.Equal(SteamWebError.BadResponse, Assert.Throws<SteamWebError>(() => SteamRSA.EncryptPKCS1("x"u8, modulus, "01 0001")));
        var empty = Assert.Throws<SteamWebError>(() => SteamRSA.EncryptPKCS1("x"u8, "", "010001"));
        Assert.StartsWith("Could not build Steam's RSA key: ", empty.Message, StringComparison.Ordinal);
        // At most k - 11 bytes fit a PKCS#1 v1.5 block.
        _ = SteamRSA.EncryptPKCS1(new byte[117], modulus, "010001");
        var tooLong = Assert.Throws<SteamWebError>(() => SteamRSA.EncryptPKCS1(new byte[118], modulus, "010001"));
        Assert.StartsWith("RSA encryption failed: ", tooLong.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TestHexAndDERHelpersMatchSwift()
    {
        Assert.Equal(new byte[] { 0x0F }, SteamHex.Data("f"));
        Assert.Equal(new byte[] { 0x00, 0xAB }, SteamHex.Data("0aB"));
        Assert.Equal(Array.Empty<byte>(), SteamHex.Data(""));
        // UInt8(_:radix:) accepts a sign; "-0" is zero.
        Assert.Equal(new byte[] { 0x0F, 0x00 }, SteamHex.Data("+f-0"));
        Assert.Null(SteamHex.Data("-1"));
        Assert.Null(SteamHex.Data("+"));
        Assert.Null(SteamHex.Data("0g"));
        Assert.Null(SteamHex.Data("０１")); // Full-width digits are not hex digits.
        Assert.Equal(new byte[] { 0x7F }, SteamRSA.DerLength(0x7F));
        Assert.Equal(new byte[] { 0x81, 0x80 }, SteamRSA.DerLength(0x80));
        Assert.Equal(new byte[] { 0x82, 0x01, 0x00 }, SteamRSA.DerLength(256));
        Assert.Equal(new byte[] { 0x02, 0x01, 0x00 }, SteamRSA.DerInteger([]));
        Assert.Equal(new byte[] { 0x02, 0x01, 0x00 }, SteamRSA.DerInteger([0, 0]));
        Assert.Equal(new byte[] { 0x02, 0x02, 0x00, 0x80 }, SteamRSA.DerInteger([0, 0, 0x80]));
        Assert.Equal(new byte[] { 0x02, 0x01, 0x7F }, SteamRSA.DerInteger([0x7F]));
        Assert.Equal(new byte[] { 0x30, 0x06, 0x02, 0x01, 0x01, 0x02, 0x01, 0x03 }, SteamRSA.DerSequence([SteamRSA.DerInteger([1]), SteamRSA.DerInteger([3])]));
        using var key = RSA.Create(2048);
        var p = key.ExportParameters(false);
        Assert.Equal(key.ExportRSAPublicKey(), SteamRSA.DerSequence([SteamRSA.DerInteger(p.Modulus), SteamRSA.DerInteger(p.Exponent)]));
    }

    // MARK: - Confirmation keys

    [Fact]
    public void TestConfirmationKeyVectorsComputedIndependently()
    {
        var steam = SwiftBase64.Decode("AAECAwQFBgcICQoLDA0ODxAREhMU")!;
        // Python: base64(hmac.new(secret, struct.pack(">Q", t) + tag.encode()[:32], sha1).digest())
        Assert.Equal("ZRgtMw1KI1oGgyWj8Uvm0aCWsPg=", SteamGuard.ConfirmationKey(steam, 1_700_000_000, "reject"));
        Assert.Equal("ZXr43fWJWomPZdMztf88q2fW4h0=", SteamGuard.ConfirmationKey(steam, 1_700_000_000, "détails"));
        Assert.Equal("1YuXzjMvZZ57sh2c8hSrjU3VzdA=", SteamGuard.ConfirmationKey([1], 0, "details"));
        Assert.Equal("tA7J63D2L2hiDi9tX+qxk+m1zNs=", SteamGuard.ConfirmationKey(new byte[] { 1, 2, 3, 4, 128, 255 }, 1_700_000_000, new string('x', 40)));
        using var secret = Bytes("fixture-identity");
        using var key = SteamGuard.ConfirmationKey(secret, 1, "conf");
        Assert.Equal("hMgVSZehEt6pBAgGQQga2XVdRow=", Text(key));
        using var truncated = SteamGuard.ConfirmationKey(new CredentialBytes(new byte[] { 1, 2, 3, 4, 128, 255 }), 1_700_000_000, new string('x', 32));
        Assert.Equal("tA7J63D2L2hiDi9tX+qxk+m1zNs=", Text(truncated));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => SteamGuard.ConfirmationKey(secret, -1, "conf")));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => SteamGuard.ConfirmationKey(new CredentialBytes(new byte[1025]), 1, "conf")));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => SteamGuard.ConfirmationKey(new CredentialBytes([]), 1, "conf")));
        using var largest = SteamGuard.ConfirmationKey(new CredentialBytes(new byte[1024]), long.MaxValue, "");
        Assert.Equal(28, largest.Count);
    }

    // MARK: - Confirmation list parsing

    [Fact]
    public void TestConfirmationListParsingFollowsFoundationsCasts()
    {
        static ValueList<Confirmation> Parse(string json) => Confirmation.ParseList(Encoding.UTF8.GetBytes(json));
        _ = Assert.ThrowsAny<JsonException>(() => Parse("not json"));
        _ = Assert.ThrowsAny<JsonException>(() => Parse("true"));
        Assert.Equal(SteamWebError.BadResponse, Assert.Throws<SteamWebError>(() => Parse("[]")));
        // `as? Bool` takes the numbers 0 and 1.
        Assert.Equal(SteamWebError.SessionExpired, Assert.Throws<SteamWebError>(() => Parse("""{"needauth":1,"success":true}""")));
        Assert.Empty(Parse("""{"success":1}"""));
        Assert.Empty(Parse("""{"success":1.0,"needauth":2}"""));
        Assert.Equal(SteamWebError.Steam("Could not load confirmations."), Assert.Throws<SteamWebError>(() => Parse("""{"success":"true"}""")));
        Assert.Equal(SteamWebError.Steam("Could not load confirmations."), Assert.Throws<SteamWebError>(() => Parse("""{"success":2,"message":5}""")));
        Assert.Equal(SteamWebError.Steam("Detail"), Assert.Throws<SteamWebError>(() => Parse("""{"success":false,"detail":"Detail"}""")));
        Assert.Equal(SteamWebError.Steam("Message"), Assert.Throws<SteamWebError>(() => Parse("""{"success":false,"message":"Message","detail":"Detail"}""")));
        // `conf as? [[String: Any]]` fails as a whole for one element that is not an object.
        Assert.Empty(Parse("""{"success":true,"conf":{"id":"1","nonce":"2"}}"""));
        Assert.Empty(Parse("""{"success":true,"conf":[{"id":"1","nonce":"2"},3]}"""));
        // An element without id or nonce is skipped.
        Assert.Equal(["3"], Parse("""{"success":true,"conf":[{"id":"1"},{"nonce":"2"},{"id":"3","nonce":"4"},{"id":null,"nonce":"5"}]}""").Select(c => c.Id));

        var list = Parse("""
            {"success":true,"conf":[
              {"id":true,"nonce":18446744073709551615,"type":"3","creation_time":"1700000000","summary":["a",1]},
              {"id":1.5,"nonce":1e3,"type":2.9,"creation_time":true,"type_name":7,"headline":null,"icon":false},
              {"id":"x","nonce":"y","type":true,"creation_time":1e300,"accept":"Yes","cancel":"No","icon":"i"},
              {"id":"x","nonce":"y","type":" 3","creation_time":-1e300},
              {"id":"x","nonce":"y","type":-1,"creation_time":1.5},
              {"id":100000000000000000000,"nonce":-0,"type":18446744073709551615}
            ]}
            """);
        Assert.Equal(6, list.Count);
        Assert.Equal(new Confirmation { Id = "1", Nonce = "18446744073709551615", Type = 3, TypeName = "Confirm" }, list[0]);
        Assert.Equal(ConfirmationKind.MarketListing, list[0].Kind);
        Assert.Equal(new Confirmation { Id = "1.5", Nonce = "1000", Type = 2, TypeName = "Confirm", CreationTime = SwiftDate.FromUnixSeconds(1) }, list[1]);
        Assert.Equal(new Confirmation
        {
            Id = "x", Nonce = "y", Type = 1, TypeName = "Confirm", AcceptLabel = "Yes", CancelLabel = "No", Icon = "i", CreationTime = DateTimeOffset.MaxValue,
        }, list[2]);
        Assert.Equal(ConfirmationKind.Test, list[2].Kind);
        Assert.Equal(0, list[3].Type);
        Assert.Equal(DateTimeOffset.MinValue, list[3].CreationTime);
        Assert.Equal(ConfirmationKind.Invalid, list[4].Kind);
        Assert.Equal(SwiftDate.FromUnixSeconds(1.5), list[4].CreationTime);
        Assert.Equal("100000000000000000000", list[5].Id);
        Assert.Equal("0", list[5].Nonce);
        Assert.Equal(-1, list[5].Type); // NSNumber.intValue of UInt64.max
    }

    // MARK: - mobileconf requests over the real SteamNetwork

    private static (SteamConnection Connection, NetglueTransfers Transfers) Direct(int status = 200, string body = """{"success":true,"conf":[]}""",
        string headers = "")
    {
        var transfers = new NetglueTransfers
        {
            Prepare = transfer =>
            {
                transfer.ResponseStatus = status;
                transfer.ResponseBody = Encoding.UTF8.GetBytes(body);
                transfer.ResponseHeaders = Encoding.UTF8.GetBytes($"HTTP/1.1 {status} X\r\n{headers}\r\n");
            },
        };
        var network = transfers.Network();
        network.Configure(new ProxySettings());
        return (network.Connection(), transfers);
    }

    private static readonly WebSession Session = new() { SteamID = SteamID, AccessToken = "eyJ.abc.def", RefreshToken = "r", SessionID = "0123456789abcdef01234567" };
    private const string Cookie = "steamLoginSecure=76561198000000001%7C%7CeyJ.abc.def; sessionid=0123456789abcdef01234567; mobileClient=android; mobileClientVersion=777777 3.6.4; Steam_Language=english";
    private const string ConfQuery = "p=android%3Aca748b58-133d-73d0-adcd-109baa02c0fa&a=76561198000000001&k=%2BDG%2F1Un4IQLxCSbXJx7blqbyeaI%3D&t=1700000000&m=react&tag=conf";

    private static SteamConfirmations Client(SteamConnection connection) =>
        new(Session, SwiftBase64.Decode("AAECAwQFBgcICQoLDA0ODxAREhMU")!, "android:ca748b58-133d-73d0-adcd-109baa02c0fa", connection);

    [Fact]
    public async Task TestMobileconfRequestsAreExact()
    {
        var (connection, transfers) = Direct();
        Assert.Empty(await Client(connection).FetchAsync(1_700_000_000));
        var fetch = transfers.Last;
        Assert.Equal("https://steamcommunity.com/mobileconf/getlist?" + ConfQuery, fetch.Url);
        Assert.Equal("GET", fetch.Method);
        Assert.Null(fetch.Body);
        Assert.Equal($"User-Agent: {MobileUA}\nCookie: {Cookie}\nAccept: application/json, text/javascript, */*; q=0.01", fetch.HeaderLines);
        Assert.Equal("", fetch.Proxy);

        var one = new Confirmation { Id = "15000000001", Nonce = "12 34+&", Type = 2 };
        var two = new Confirmation { Id = "15000000002", Nonce = "222", Type = 3 };
        await Client(connection).RespondAsync([one], accept: true, time: 1_700_000_000);
        var accept = transfers.Last;
        Assert.Equal("https://steamcommunity.com/mobileconf/ajaxop?op=allow&p=android%3Aca748b58-133d-73d0-adcd-109baa02c0fa&a=76561198000000001"
            + "&k=vifPm7tFKRT76KU8XYP%2BRoYINGA%3D&t=1700000000&m=react&tag=accept&cid=15000000001&ck=12%2034%2B%26", accept.Url);
        Assert.Equal("GET", accept.Method);
        Assert.Null(accept.Body);

        await Client(connection).RespondAsync([one, two], accept: false, time: 1_700_000_000);
        var reject = transfers.Last;
        Assert.Equal("https://steamcommunity.com/mobileconf/multiajaxop", reject.Url);
        Assert.Equal("POST", reject.Method);
        Assert.Equal("op=cancel&p=android%3Aca748b58-133d-73d0-adcd-109baa02c0fa&a=76561198000000001&k=ZRgtMw1KI1oGgyWj8Uvm0aCWsPg%3D&t=1700000000&m=react&tag=reject"
            + "&cid[]=15000000001&ck[]=12%2034%2B%26&cid[]=15000000002&ck[]=222", Encoding.UTF8.GetString(reject.Body!));
        Assert.Equal($"Content-Type: application/x-www-form-urlencoded; charset=UTF-8\nOrigin: https://steamcommunity.com\nUser-Agent: {MobileUA}\nCookie: {Cookie}"
            + "\nAccept: application/json, text/javascript, */*; q=0.01", reject.HeaderLines);

        var count = transfers.Made.Count;
        await Client(connection).RespondAsync([], accept: true, time: 1);
        Assert.Equal(count, transfers.Made.Count); // Nothing to send.

        var details = Client(connection).DetailsRequest(one, 1_700_000_000);
        Assert.Equal("https://steamcommunity.com/mobileconf/detailspage/15000000001?" + ConfQuery.Replace("tag=conf", "tag=details")
            .Replace("%2BDG%2F1Un4IQLxCSbXJx7blqbyeaI%3D", Uri.EscapeDataString(SteamGuard.ConfirmationKey(SwiftBase64.Decode("AAECAwQFBgcICQoLDA0ODxAREhMU")!, 1_700_000_000, "details"))),
            details.Url.OriginalString);
        Assert.Equal(new Dictionary<string, string> { ["User-Agent"] = MobileUA, ["Cookie"] = Cookie, ["Accept"] = "text/html, application/json" },
            details.AllHTTPHeaderFields.ToDictionary());
        foreach (var id in new[] { "", "12a", "123\n", "١٢٣", "-1", "1 2" })
        {
            Assert.Equal(SteamWebError.BadResponse, Assert.Throws<SteamWebError>(() => Client(connection).DetailsRequest(one with { Id = id }, 1)));
        }
    }

    [Fact]
    public async Task TestMobileconfErrorsMapAsInSwift()
    {
        async Task<Exception> Fetch(int status, string body = "{}", string headers = "") =>
            await Assert.ThrowsAnyAsync<Exception>(() => Client(Direct(status, body, headers).Connection).FetchAsync(1));
        async Task<Exception> Respond(int status, string body = "{}", string headers = "") =>
            await Assert.ThrowsAnyAsync<Exception>(() => Client(Direct(status, body, headers).Connection).RespondAsync([new Confirmation { Id = "1", Nonce = "2", Type = 2 }], true, 1));
        foreach (var call in new[] { Fetch, Respond })
        {
            Assert.Equal(SteamWebError.SessionExpired, await call(302, "{}", "Location: https://steamcommunity.com/login/home/?goto=x\r\n"));
            Assert.Equal(SteamWebError.Http(302), await call(302, "{}", "Location: https://steamcommunity.com/elsewhere\r\n"));
            Assert.Equal(SteamWebError.Http(301), await call(301));
            Assert.Equal(SteamWebError.SessionExpired, await call(401));
            Assert.Equal(SteamWebError.SessionExpired, await call(403));
            Assert.Equal(SteamWebError.Http(500), await call(500, """{"success":true}"""));
            Assert.Equal(SteamWebError.SessionExpired, await call(200, """{"needauth":true}"""));
        }
        Assert.Equal(SteamWebError.Steam("Could not load confirmations."), await Fetch(200, """{"success":false}"""));
        _ = Assert.IsAssignableFrom<JsonException>(await Fetch(200, "<html>"));
        Assert.Equal(SteamWebError.BadResponse, await Respond(200, "<html>"));
        Assert.Equal(SteamWebError.BadResponse, await Respond(200, "[true]"));
        Assert.Equal(SteamWebError.Steam("Gone"), await Respond(200, """{"success":false,"message":"Gone"}"""));
        Assert.Equal(SteamWebError.Steam("Steam refused the confirmation. It may already be gone; refresh the list."), await Respond(200, """{"success":0,"detail":"x"}"""));
        await Client(Direct(200, """{"success":1}""").Connection).RespondAsync([new Confirmation { Id = "1", Nonce = "2", Type = 2 }], true, 1);
    }

    [Fact]
    public async Task TestLegacyRefreshPostsTheSDAFormAndReadsTheToken()
    {
        var (connection, transfers) = Direct(200, """{"response":{"access_token":"new-access"}}""");
        Assert.Equal("new-access", await SteamAuth.RefreshAccessTokenAsync("a+b/c=", SteamID, connection));
        var sent = transfers.Last;
        Assert.Equal("https://api.steampowered.com/IAuthenticationService/GenerateAccessTokenForApp/v1/", sent.Url);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("refresh_token=a%2Bb%2Fc%3D&steamid=76561198000000001&renewal_type=0", Encoding.UTF8.GetString(sent.Body!));
        Assert.Equal($"Content-Type: application/x-www-form-urlencoded\nUser-Agent: {MobileUA}", sent.HeaderLines);
        foreach (var body in new[] { """{"response":{"access_token":""}}""", """{"response":{}}""", """{"response":{"access_token":null}}""",
                     """{"response":{"access_token":1}}""", """{"access_token":"x"}""", """{"response":[]}""", "nope", "" })
        {
            Assert.Equal(SteamWebError.SessionExpired, await Assert.ThrowsAsync<SteamWebError>(() => SteamAuth.RefreshAccessTokenAsync("r", SteamID, Direct(200, body).Connection)));
        }
        Assert.Equal(SteamWebError.Http(401), await Assert.ThrowsAsync<SteamWebError>(() => SteamAuth.RefreshAccessTokenAsync("r", SteamID, Direct(401).Connection)));
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => SteamAuth.RefreshAccessTokenAsync("r", SteamID)));
    }

    // MARK: - Confirmation details

    [Fact]
    public async Task TestDetailsParsingRefusesWhatSwiftRefuses()
    {
        static ConfirmationDetails Parse(string text, Uri? url = null) => ConfirmationDetails.Parse(Encoding.UTF8.GetBytes(text), url);
        Assert.Equal("<b>MOBILECONF</b>", Parse(" \n\t<b>MOBILECONF</b>\r\n ").Html);
        Assert.Equal("<i>TradeOffer</i>", Parse("""{"success":true,"html":"<i>TradeOffer</i>","needauth":false}""").Html);
        Assert.Equal(SteamWebError.SessionExpired, Assert.Throws<SteamWebError>(() => Parse("""{"success":true,"html":"mobileconf","needauth":1}""")));
        Assert.Equal(SteamWebError.SessionExpired, Assert.Throws<SteamWebError>(() => Parse("mobileconf", new Uri("https://steamcommunity.com/%6Cogin/x"))));
        Assert.Equal(SteamWebError.SessionExpired, Assert.Throws<SteamWebError>(() => Parse("mobileconf", new Uri("https://steamcommunity.com/loginx"))));
        Assert.Equal("mobileconf", Parse("mobileconf", new Uri("https://steamcommunity.com/mobileconf/login")).Html);
        const string missing = "Steam could not load this confirmation’s details. Refresh the list and try again.";
        Assert.Equal(SteamWebError.Steam(missing), Assert.Throws<SteamWebError>(() => Parse("""{"success":true}""")));
        Assert.Equal(SteamWebError.Steam(missing), Assert.Throws<SteamWebError>(() => Parse("""{"success":true,"html":5}""")));
        Assert.Equal(SteamWebError.Steam("No"), Assert.Throws<SteamWebError>(() => Parse("""{"success":false,"html":"mobileconf","message":"No"}""")));
        // A JSON object whose html lacks the markers is still Steam's error page.
        const string notDetails = "Steam did not return confirmation details. Refresh the list or sign in again.";
        Assert.Equal(SteamWebError.Steam(notDetails), Assert.Throws<SteamWebError>(() => Parse("""{"success":true,"html":"<p>Sign in</p>"}""")));
        // JSON that is not an object is read as a page.
        Assert.Equal("[\"tradeoffer\"]", Parse("[\"tradeoffer\"]").Html);
        Assert.Equal(SteamWebError.BadResponse, Assert.Throws<SteamWebError>(() => ConfirmationDetails.Parse(new byte[] { 0x6D, 0xFF }, null)));
        var large = Encoding.UTF8.GetBytes("mobileconf" + new string(' ', 4_000_000 - 10));
        Assert.Equal("mobileconf", ConfirmationDetails.Parse(large, null).Html);
        Assert.Equal(SteamWebError.BadResponse, Assert.Throws<SteamWebError>(() => ConfirmationDetails.Parse([.. large, 0x20], null)));

        var page = Parse("<div class=\"mobileconf_details\">x</div>");
        var lines = page.ReadOnlyHTML.Split('\n');
        Assert.Equal(29, lines.Length);
        Assert.Equal("<!doctype html><html><head><meta charset=\"utf-8\">", lines[0]);
        Assert.Equal("</head><body><div class=\"mobileconf_details\">x</div>", lines[4]);
        Assert.Equal("</style></body></html>", lines[^1]);
        Assert.DoesNotContain('\r', page.ReadOnlyHTML);

        // Over the network: the reply's URL decides "signed out", and the status is checked first.
        var (connection, _) = Direct(200, "<div class=\"mobileconf_details\">Fixture trade</div>");
        var details = await Client(connection).DetailsAsync(new Confirmation { Id = "1", Nonce = "2", Type = 2 }, 1);
        Assert.Equal("<div class=\"mobileconf_details\">Fixture trade</div>", details.Html);
        Assert.Equal(SteamWebError.SessionExpired, await Assert.ThrowsAsync<SteamWebError>(() =>
            Client(Direct(403).Connection).DetailsAsync(new Confirmation { Id = "1", Nonce = "2", Type = 2 }, 1)));
    }

    // MARK: - Credential variants

    [Fact]
    public void TestCredentialFormLimits()
    {
        Assert.Equal("a=&b=%7F%20~", Text(CredentialForm.Encode([("a", Bytes("")), ("b", new CredentialBytes(new byte[] { 0x7F, 0x20, 0x7E }))])));
        Assert.Equal("cid[]=1", Text(CredentialForm.Encode([("cid[]", Bytes("1"))])));
        foreach (var name in new[] { "", "é", "a b", "a=b", "a%", new string('n', 257) })
        {
            Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => CredentialForm.Encode([(name, Bytes("v"))])));
        }
        _ = CredentialForm.Encode([(new string('n', 256), Bytes("v"))]);
        Assert.Equal(1024 * 2 + 1023, CredentialForm.Encode(Enumerable.Range(0, 1024).Select(_ => ("a", Bytes(""))).ToList()).Count);
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() =>
            CredentialForm.Encode(Enumerable.Range(0, 1025).Select(_ => ("a", Bytes(""))).ToList())));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() =>
            CredentialForm.Encode([("a", new CredentialBytes(new byte[8 * 1024 * 1024 + 1]))])));
        // Each value fits, the encoded total does not.
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() =>
            CredentialForm.Encode([("a", new CredentialBytes(new byte[3 * 1024 * 1024]))])));
        Assert.Equal(8 * 1024 * 1024, CredentialForm.Encode([("a", new CredentialBytes(Enumerable.Repeat((byte)'x', 8 * 1024 * 1024 - 2).ToArray()))]).Count);
    }

    [Fact]
    public void TestCredentialWebSessionValidation()
    {
        foreach (var id in new[] { "7656119800000000", "765611980000000012", "7656119800000000a", "７6561198000000001", "" })
        {
            Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => new CredentialWebSession(id, Bytes("token"))));
        }
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => new CredentialWebSession(SteamID, Bytes("t"), sessionID: Bytes("bad id"))));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => new CredentialWebSession(SteamID, Bytes(new string('a', 32769)))));
        using var session = new CredentialWebSession(SteamID, Bytes(new string('a', 32768)));
        var id1 = Text(session.SessionID());
        Assert.Matches("^[0-9a-f]{24}$", id1);
        Assert.Matches("^[0-9a-f]{24}$", Text(CredentialWebSession.NewSessionID()));
        Assert.NotEqual(id1, Text(CredentialWebSession.NewSessionID()));
        // A refused replacement leaves the old value.
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => session.ReplaceAccessToken(Bytes("a;b"))));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => session.ReplaceSessionID(Bytes(""))));
        Assert.Equal(id1, Text(session.SessionID()));
        Assert.Contains(new string('a', 32768), Text(session.CookieHeader(mobile: false)));
        Assert.Equal("<CredentialWebSession: redacted>", session.ToString());
        session.Dispose();
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(() => session.SessionID()));
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(() => session.CookieHeader(mobile: true)));
        Assert.Equal(CredentialSteamError.InvalidInput, Assert.Throws<CredentialSteamError>(() => session.ReplaceSessionID(Bytes("x"))));
    }

    [Fact]
    public void TestCredentialErrorsCarryNoInput()
    {
        Assert.Equal("Invalid Steam session input.", CredentialSteamError.InvalidInput.Message);
        Assert.Equal("Unexpected reply from Steam.", CredentialSteamError.BadResponse.Message);
        Assert.Equal("The Steam session expired. Grant the account again in Vault.", CredentialSteamError.SessionExpired.Message);
        Assert.Equal("Steam refused the confirmation.", CredentialSteamError.Rejected.Message);
        Assert.Equal("Steam returned HTTP 418.", CredentialSteamError.Http(418).Message);
        Assert.NotEqual(CredentialSteamError.Http(418), CredentialSteamError.Http(419));
        Assert.NotEqual(CredentialSteamError.BadResponse, CredentialSteamError.Rejected);
    }

    private static (SteamConnection Connection, NetglueTransfers Transfers) CredentialDirect(int status = 200, string body = """{"success":true,"conf":[]}""",
        string headers = "")
    {
        var transfers = new NetglueTransfers
        {
            Prepare = transfer =>
            {
                transfer.ResponseStatus = status;
                transfer.ResponseBody = Encoding.UTF8.GetBytes(body);
                transfer.ResponseHeaders = Encoding.UTF8.GetBytes($"HTTP/1.1 {status} X\r\n{headers}\r\n");
            },
        };
        var network = transfers.Network();
        network.Configure(new CredentialProxySettings());
        return (network.Connection(), transfers);
    }

    [Fact]
    public async Task TestCredentialMintRequestIsExactAndChecksItsInput()
    {
        var (connection, transfers) = CredentialDirect(200, """{"response":{"access_token":"minted.Token-1_x"}}""");
        using var token = await SteamAuth.RefreshAccessTokenAsync(Bytes("é+/ ="), SteamID, connection);
        Assert.Equal("minted.Token-1_x", Text(token));
        var sent = transfers.Last;
        Assert.Equal("https://api.steampowered.com/IAuthenticationService/GenerateAccessTokenForApp/v1/", sent.Url);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("refresh_token=%C3%A9%2B%2F%20%3D&steamid=76561198000000001&renewal_type=0", Encoding.UTF8.GetString(sent.Body!));
        Assert.Equal($"Content-Type: application/x-www-form-urlencoded\nUser-Agent: {MobileUA}\n", sent.HeaderLines);
        Assert.True(NetglueFakeTransfer.IsErased(sent.BodyBuffer!.Value));
        var count = transfers.Made.Count;
        foreach (var (refresh, id) in new[] { ("", SteamID), (new string('r', 32769), SteamID), ("r", "7656119800000000"), ("r", "7656119800000000x") })
        {
            Assert.Equal(CredentialSteamError.InvalidInput, await Assert.ThrowsAsync<CredentialSteamError>(() => SteamAuth.RefreshAccessTokenAsync(Bytes(refresh), id, connection)));
        }
        Assert.Equal(count, transfers.Made.Count);
        Assert.Equal(CredentialSteamError.Http(302), await Assert.ThrowsAsync<CredentialSteamError>(() => SteamAuth.RefreshAccessTokenAsync(Bytes("r"), SteamID, CredentialDirect(302).Connection)));
        foreach (var body in new[] { """{"response":{"access_token":"a b"}}""", """{"response":{"access_token":"a%b"}}""", """{"response":null}""", """{}""" })
        {
            Assert.Equal(CredentialSteamError.SessionExpired, await Assert.ThrowsAsync<CredentialSteamError>(() =>
                SteamAuth.RefreshAccessTokenAsync(Bytes("r"), SteamID, CredentialDirect(200, body).Connection)));
        }
        // A byte request over a network configured with the string policy is refused before sending.
        Assert.Equal(ProxyError.Unsupported, await Assert.ThrowsAsync<ProxyError>(() => SteamAuth.RefreshAccessTokenAsync(Bytes("r"), SteamID, Direct().Connection)));
    }

    [Fact]
    public async Task TestCredentialConfirmationRequestsAreExact()
    {
        var (connection, transfers) = CredentialDirect(200, """{"success":true,"conf":[{"id":"7","nonce":"8"}]}""");
        using var session = new CredentialWebSession(SteamID, Bytes("fixture-access"), sessionID: Bytes("fixture-session"));
        using var client = new CredentialSteamConfirmations(session, Bytes("fixture-identity"), "fixture-list", connection);
        var list = await client.FetchAsync(1);
        Assert.Equal("7", Assert.Single(list).Id);
        var fetch = transfers.Last;
        Assert.Equal("https://steamcommunity.com/mobileconf/getlist?p=fixture-list&a=76561198000000001&k=hMgVSZehEt6pBAgGQQga2XVdRow%3D&t=1&m=react&tag=conf", fetch.Url);
        Assert.Equal("GET", fetch.Method);
        Assert.Null(fetch.Body);
        const string cookie = "steamLoginSecure=76561198000000001%7C%7Cfixture-access; sessionid=fixture-session; mobileClient=android; mobileClientVersion=777777 3.6.4; Steam_Language=english";
        Assert.Equal($"User-Agent: {MobileUA}\nCookie: {cookie}\nAccept: application/json, text/javascript, */*; q=0.01\n", fetch.HeaderLines);
        Assert.True(NetglueFakeTransfer.IsErased(fetch.UrlBuffer) && NetglueFakeTransfer.IsErased(fetch.HeaderBuffer));

        using var nonce = new CredentialBytes(new byte[] { 0, 0xFF, (byte)'+' });
        await client.RespondAsync([new CredentialConfirmation("9", nonce, 2), new CredentialConfirmation("10", Bytes("11"), "creator", 3)], accept: true, time: 2);
        var batch = transfers.Last;
        Assert.Equal("https://steamcommunity.com/mobileconf/multiajaxop", batch.Url);
        Assert.Equal("POST", batch.Method);
        Assert.StartsWith("op=allow&p=fixture-list&a=76561198000000001&k=", Encoding.UTF8.GetString(batch.Body!), StringComparison.Ordinal);
        Assert.EndsWith("&t=2&m=react&tag=accept&cid[]=9&ck[]=%00%FF%2B&cid[]=10&ck[]=11", Encoding.UTF8.GetString(batch.Body!), StringComparison.Ordinal);
        Assert.Equal($"User-Agent: {MobileUA}\nCookie: {cookie}\nAccept: application/json, text/javascript, */*; q=0.01\n"
            + "Content-Type: application/x-www-form-urlencoded; charset=UTF-8\nOrigin: https://steamcommunity.com\n", batch.HeaderLines);
        Assert.Equal(3, nonce.Count); // The caller's nonce is copied, not consumed.

        await client.RespondAsync([], accept: false, time: 3);
        var count = transfers.Made.Count;
        Assert.Equal(CredentialSteamError.InvalidInput, await Assert.ThrowsAsync<CredentialSteamError>(() =>
            client.RespondAsync([new CredentialConfirmation("", Bytes("1"), 2)], accept: false, time: 3)));
        Assert.Equal(CredentialSteamError.InvalidInput, await Assert.ThrowsAsync<CredentialSteamError>(() =>
            client.RespondAsync([new CredentialConfirmation("1", Bytes(""), 2)], accept: false, time: 3)));
        Assert.Equal(CredentialSteamError.InvalidInput, await Assert.ThrowsAsync<CredentialSteamError>(() => client.FetchAsync(-1)));
        Assert.Equal(count, transfers.Made.Count);
        Assert.Equal("<CredentialSteamConfirmations: redacted>", client.ToString());
        Assert.True(NetglueRedaction.MirrorIsEmpty(client));
    }

    [Fact]
    public async Task TestCredentialConfirmationDecodingIsStrict()
    {
        static async Task<IReadOnlyList<CredentialConfirmation>> Fetch(string body)
        {
            using var session = new CredentialWebSession(SteamID, Bytes("access"));
            using var client = new CredentialSteamConfirmations(session, Bytes("identity"), "device", CredentialDirect(200, body).Connection);
            return await client.FetchAsync(1);
        }
        var list = await Fetch("""
            {"success":true,"needauth":false,"conf":[
              {"id":"00012","nonce":0,"creator_id":null,"type":"3"},
              {"id":18446744073709551615,"nonce":"né","creator_id":12,"type":1e0},
              {"id":"1","nonce":"2","type":"x"},
              {"id":"1","nonce":"2","type":" 3"},
              {"id":"1","nonce":"2"}
            ]}
            """);
        Assert.Equal(["00012", "18446744073709551615", "1", "1", "1"], list.Select(c => c.Id));
        Assert.Equal(["0", "né", "2", "2", "2"], list.Select(c => Text(c.Nonce)));
        Assert.Equal(["", "12", "", "", ""], list.Select(c => c.CreatorID));
        Assert.Equal([3L, 1, 0, 0, 0], list.Select(c => c.Type));
        Assert.Equal(ConfirmationKind.MarketListing, list[0].Kind);
        Assert.Equal("<CredentialConfirmation: redacted>", list[0].ToString());
        Assert.True(NetglueRedaction.MirrorIsEmpty(list[0]));
        Assert.Empty(await Fetch("""{"success":true}"""));
        Assert.Empty(await Fetch("""{"success":true,"conf":null}"""));
        foreach (var body in new[]
                 {
                     """{"success":true,"conf":[{"id":"12a","nonce":"1"}]}""", """{"success":true,"conf":[{"id":"","nonce":"1"}]}""",
                     """{"success":true,"conf":[{"id":"123456789012345678901","nonce":"1"}]}""", """{"success":true,"conf":[{"id":-1,"nonce":"1"}]}""",
                     """{"success":true,"conf":[{"id":1.5,"nonce":"1"}]}""", """{"success":true,"conf":[{"id":18446744073709551616,"nonce":"1"}]}""",
                     """{"success":true,"conf":[{"nonce":"1"}]}""", """{"success":true,"conf":[{"id":"1"}]}""", """{"success":true,"conf":[{"id":"1","nonce":-1}]}""",
                     """{"success":true,"conf":[{"id":"1","nonce":null}]}""", """{"success":true,"conf":[{"id":"1","nonce":"2","creator_id":"x"}]}""",
                     """{"success":true,"conf":[{"id":"1","nonce":"2","creator_id":true}]}""", """{"success":true,"conf":{}}""", """{"success":"true"}""",
                     """{"success":true,"success":true}""", """{"success":true,"conf":[{"id":"1","nonce":"2"}],}""", "",
                 })
        {
            Assert.Equal(CredentialSteamError.BadResponse, await Assert.ThrowsAsync<CredentialSteamError>(() => Fetch(body)));
        }
        Assert.Equal(CredentialSteamError.Rejected, await Assert.ThrowsAsync<CredentialSteamError>(() => Fetch("""{"success":false,"conf":[{"id":"1","nonce":"2"}]}""")));
        Assert.Equal(CredentialSteamError.Rejected, await Assert.ThrowsAsync<CredentialSteamError>(() => Fetch("{}")));
        Assert.Equal(CredentialSteamError.SessionExpired, await Assert.ThrowsAsync<CredentialSteamError>(() => Fetch("""{"needauth":true,"success":true}""")));
    }

    [Fact]
    public async Task TestCredentialConfirmationAuthChecks()
    {
        static async Task<Exception> Fetch(int status, string headers = "")
        {
            using var session = new CredentialWebSession(SteamID, Bytes("access"));
            using var client = new CredentialSteamConfirmations(session, Bytes("identity"), "device", CredentialDirect(status, "{}", headers).Connection);
            return await Assert.ThrowsAnyAsync<Exception>(() => client.FetchAsync(1));
        }
        Assert.Equal(CredentialSteamError.SessionExpired, await Fetch(302, "Location: https://steamcommunity.com/login/home\r\n"));
        Assert.Equal(CredentialSteamError.SessionExpired, await Fetch(303, "location: /x\r\nLocation: /login\r\n"));
        Assert.Equal(CredentialSteamError.Http(302), await Fetch(302, "Location: https://steamcommunity.com/Login\r\n"));
        Assert.Equal(CredentialSteamError.Http(307), await Fetch(307));
        Assert.Equal(CredentialSteamError.SessionExpired, await Fetch(401));
        Assert.Equal(CredentialSteamError.SessionExpired, await Fetch(403));
        Assert.Equal(CredentialSteamError.Http(500), await Fetch(500));
    }

    [Fact]
    public void TestCredentialConfirmationOwnsItsNonce()
    {
        var source = Bytes("nonce");
        var confirmation = new CredentialConfirmation("1", source, 99);
        source.Zeroize();
        Assert.Equal("nonce", Text(confirmation.Nonce));
        Assert.Equal(ConfirmationKind.Invalid, confirmation.Kind);
        Assert.Equal("", confirmation.CreatorID);
        confirmation.Zeroize();
        Assert.Equal(0, confirmation.Nonce.Count);
        Assert.Equal(ConfirmationKind.AccountRecovery, new CredentialConfirmation("1", Bytes("n"), 6).Kind);
    }
}
