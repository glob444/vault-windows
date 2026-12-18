using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Tests added on Windows (no Swift original): the exact request of every enrollment and phone step, and every
// failure branch of SteamAuthenticator against a fake send function.

/// <summary>A fake transport that answers each request with the next scripted reply and records the request.</summary>
internal sealed class AuthenticatorWire
{
    private readonly Lock gate = new();
    private readonly Queue<(int Status, byte[] Body, Dictionary<string, string> Headers)> replies = new();
    private readonly List<URLRequest> requests = [];

    public IReadOnlyList<URLRequest> Requests
    {
        get { lock (gate) return [.. requests]; }
    }

    public AuthenticatorWire Reply(JsonObject response, string? eresult = "1", int status = 200) =>
        Raw(VaultJson.Serialize(new JsonObject { ["response"] = response.DeepClone() }), eresult, status);

    public AuthenticatorWire Raw(byte[] body, string? eresult = "1", int status = 200)
    {
        var headers = new Dictionary<string, string>();
        if (eresult is not null) headers["x-eresult"] = eresult;
        lock (gate) replies.Enqueue((status, body, headers));
        return this;
    }

    public SteamAuthenticator Api() => new(Send);

    private Task<(byte[] Data, HTTPURLResponse Response)> Send(URLRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            requests.Add(request);
            if (replies.Count == 0) throw new Xunit.Sdk.XunitException("Unexpected request to " + request.Url.OriginalString);
            var (status, body, headers) = replies.Dequeue();
            return Task.FromResult((body, new HTTPURLResponse(request.Url, status, headers)));
        }
    }
}

public class SteamAuthenticatorWireTests
{
    private const string MobileUA = "Dalvik/2.1.0 (Linux; U; Android 9; Valve Steam App Version/3)";
    private static readonly WebSession Session = new()
    {
        SteamID = "76561198000000001", AccessToken = "fixture-access", RefreshToken = "fixture-refresh", SessionID = "0123456789abcdef01234567",
    };

    private static string Body(URLRequest request) => Encoding.UTF8.GetString(request.HttpBody ?? []);

    private static void AssertRequest(URLRequest request, string method, string body)
    {
        Assert.Equal("https://api.steampowered.com/" + method + "/v1/", request.Url.OriginalString);
        Assert.Equal("POST", request.HttpMethod);
        Assert.Equal("application/x-www-form-urlencoded", request.Value(forHTTPHeaderField: "Content-Type"));
        Assert.Equal(MobileUA, request.Value(forHTTPHeaderField: "User-Agent"));
        Assert.Equal(2, request.AllHTTPHeaderFields.Count);
        Assert.Equal(body, Body(request));
    }

    private static async Task<SteamGuardSetupRecord> Pending(SteamGuardSetupRecord? record = null)
    {
        var wire = new AuthenticatorWire().Reply(SteamAuthenticatorTests.Added);
        return await wire.Api().AddAsync(Session, "fixture", record ?? new SteamGuardSetupRecord { DeviceID = "android:0000-fixture" });
    }

    [Fact]
    public async Task TestAuthenticatorAddRequestAndPendingRecordAreExact()
    {
        var wire = new AuthenticatorWire().Reply(SteamAuthenticatorTests.Added);
        var started = SwiftDate.FromUnixSeconds(1_700_000_000);
        var record = new SteamGuardSetupRecord { DeviceID = "android:0d6e4079-e4ab-4d1f-8a5e-5f3b3c1f0a7e", StartedAt = started, EmailHint = "f***@example.test" };
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var pending = await wire.Api().AddAsync(Session, "fixture", record);
        var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        AssertRequest(Assert.Single(wire.Requests), "ITwoFactorService/AddAuthenticator",
            "access_token=fixture-access&steamid=76561198000000001&authenticator_type=1&device_identifier=android%3A0d6e4079-e4ab-4d1f-8a5e-5f3b3c1f0a7e&sms_phone_id=1&version=2");
        // Only the stage, the secrets and the clock offset change; everything else the caller saved is kept.
        Assert.Equal(record with { Stage = SteamGuardSetupRecordStage.Activation, Secrets = pending.Secrets, ServerTimeOffset = pending.ServerTimeOffset }, pending);
        Assert.InRange(pending.ServerTimeOffset, 1_800_000_000 - after, 1_800_000_000 - before);
        var secrets = Assert.IsType<GuardSecrets>(pending.Secrets);
        Assert.Equal("AQEBAQEBAQEBAQEBAQEBAQEBAQE=", secrets.SharedSecret);
        Assert.Equal("AgICAgICAgICAgICAgICAgICAgI=", secrets.IdentitySecret);
        Assert.Equal("R12345", secrets.RevocationCode);
        Assert.Equal(record.DeviceID, secrets.DeviceID);
        // JSONSerialization with .sortedKeys on macOS 14 (JsonKeyOrder.LegacyFoundation): "Session" sorts case-insensitively.
        Assert.Equal(
            "{\"account_name\":\"fixture\",\"device_id\":\"android:0d6e4079-e4ab-4d1f-8a5e-5f3b3c1f0a7e\",\"fully_enrolled\":false," +
            "\"identity_secret\":\"AgICAgICAgICAgICAgICAgICAgI=\",\"revocation_code\":\"R12345\",\"serial_number\":\"123\",\"server_time\":\"1800000000\"," +
            "\"Session\":{\"AccessToken\":\"fixture-access\",\"RefreshToken\":\"fixture-refresh\",\"SessionID\":\"0123456789abcdef01234567\",\"SteamID\":\"76561198000000001\"}," +
            "\"shared_secret\":\"AQEBAQEBAQEBAQEBAQEBAQEBAQE=\",\"status\":1,\"token_gid\":\"fixture-token\"}",
            secrets.MaFileJSON);
        // A pending authenticator is never written out with its secrets.
        Assert.DoesNotContain("AQEB", pending.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("R12345", secrets.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestAuthenticatorFinalizeRequestsFollowTheServerClock()
    {
        var pending = await Pending();
        var refreshed = Session with { AccessToken = "fixture-access-2", RefreshToken = "fixture-refresh-2" };
        var wire = new AuthenticatorWire()
            .Reply(new JsonObject { ["success"] = true, ["want_more"] = true, ["server_time"] = 1_800_000_100 })
            .Reply(new JsonObject { ["success"] = 1, ["status"] = 1 });
        var secrets = await wire.Api().FinalizeAsync(refreshed, pending, "a b&c+");
        var requests = wire.Requests;
        Assert.Equal(2, requests.Count);
        var firstTime = long.Parse(SteamAuthenticatorTests.Fields(requests[0])["authenticator_time"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(firstTime - pending.ServerTimeOffset - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), -2, 0);
        var secret = Enumerable.Repeat((byte)1, 20).ToArray();
        AssertRequest(requests[0], "ITwoFactorService/FinalizeAddAuthenticator",
            $"access_token=fixture-access-2&steamid=76561198000000001&authenticator_code={SteamGuard.Code(secret, firstTime)}&authenticator_time={firstTime}&activation_code=a%20b%26c%2B&validate_sms_code=1");
        AssertRequest(requests[1], "ITwoFactorService/FinalizeAddAuthenticator",
            $"access_token=fixture-access-2&steamid=76561198000000001&authenticator_code={SteamGuard.Code(secret, 1_800_000_130)}&authenticator_time=1800000130&activation_code=a%20b%26c%2B&validate_sms_code=1");
        // The result keeps every pending secret and records the enrolment and the session it finished with.
        Assert.Equal(pending.Secrets! with { MaFileJSON = secrets.MaFileJSON }, secrets);
        var raw = Assert.IsType<JsonObject>(VaultJson.Parse(secrets.MaFileJSON!));
        var before = Assert.IsType<JsonObject>(VaultJson.Parse(pending.Secrets!.MaFileJSON!));
        Assert.True(SteamJSONBridge.AsBool(raw["fully_enrolled"]));
        Assert.Equal("fixture-access-2", SteamJSONBridge.AsString(raw["Session"]!["AccessToken"]));
        Assert.Equal("fixture-refresh-2", SteamJSONBridge.AsString(raw["Session"]!["RefreshToken"]));
        _ = before.Remove("fully_enrolled"); _ = before.Remove("Session"); _ = raw.Remove("fully_enrolled"); _ = raw.Remove("Session");
        Assert.True(JsonNode.DeepEquals(before, raw));
        Assert.StartsWith("{\"account_name\":\"fixture\",\"device_id\":\"android:0000-fixture\",\"fully_enrolled\":true,", secrets.MaFileJSON, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestAuthenticatorFinalizeFailureBranches()
    {
        var pending = await Pending();
        async Task<Exception> Fail(params JsonObject[] replies)
        {
            var wire = new AuthenticatorWire();
            foreach (var reply in replies) _ = wire.Reply(reply);
            var error = await Assert.ThrowsAnyAsync<Exception>(() => wire.Api().FinalizeAsync(Session, pending, "123456"));
            Assert.Equal(replies.Length, wire.Requests.Count);
            return error;
        }
        Assert.Equal(SteamAuthenticatorError.InvalidCode, await Fail(new JsonObject { ["status"] = 89, ["success"] = true }));
        Assert.Equal(SteamAuthenticatorError.InvalidCode, await Fail(new JsonObject { ["status"] = "89" }));
        Assert.Equal(SteamAuthenticatorError.Rejected(7), await Fail(new JsonObject { ["status"] = 7, ["success"] = false }));
        Assert.Equal(SteamAuthenticatorError.Rejected(0), await Fail(new JsonObject()));
        Assert.Equal(SteamAuthenticatorError.Rejected(0), await Fail(new JsonObject { ["success"] = "true" }));
        Assert.Equal(SteamAuthenticatorError.Rejected(0), await Fail(new JsonObject { ["success"] = 2 }));
        Assert.Equal(SteamWebError.BadResponse, await Fail(new JsonObject { ["success"] = true, ["want_more"] = true, ["server_time"] = 946_684_799 }));
        Assert.Equal(SteamWebError.BadResponse, await Fail(new JsonObject { ["success"] = true, ["want_more"] = true, ["server_time"] = "4102444801" }));
        Assert.Equal(SteamWebError.Steam("Steam requested too many clock checks. Your pending authenticator is saved; try activation again."),
            await Fail([.. Enumerable.Range(0, 10).Select(_ => new JsonObject { ["success"] = true, ["want_more"] = true, ["server_time"] = 1_800_000_000 })]));
        // Cancellation is checked before each request.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var idle = new AuthenticatorWire();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle.Api().FinalizeAsync(Session, pending, "123456", cancelled.Token));
        Assert.Empty(idle.Requests);
    }

    [Fact]
    public async Task TestAuthenticatorFinalizeRefusesBadRecordsWithoutARequest()
    {
        var pending = await Pending();
        var secrets = pending.Secrets!;
        async Task<Exception> Refused(SteamGuardSetupRecord record, string code = "123456", WebSession? session = null)
        {
            var wire = new AuthenticatorWire();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => wire.Api().FinalizeAsync(session ?? Session, record, code));
            Assert.Empty(wire.Requests);
            return error;
        }
        foreach (var record in new[]
        {
            pending with { Stage = SteamGuardSetupRecordStage.Requesting },
            pending with { Stage = SteamGuardSetupRecordStage.PhoneSMS },
            pending with { Secrets = null },
            pending with { Secrets = secrets with { SharedSecret = Convert.ToBase64String(new byte[19]) } },
            pending with { Secrets = secrets with { SharedSecret = "not base64" } },
            pending with { Secrets = secrets with { DeviceID = "android:other" } },
            pending with { Secrets = secrets with { DeviceID = null } },
            pending with { Secrets = secrets with { MaFileJSON = null } },
            pending with { Secrets = secrets with { MaFileJSON = "[]" } },
            pending with { Secrets = secrets with { MaFileJSON = "{}" } },
            pending with { Secrets = secrets with { MaFileJSON = "{\"Session\":{\"SteamID\":76561198000000001}}" } },
        })
        {
            Assert.Equal(SteamWebError.BadResponse, await Refused(record));
        }
        // `try JSONSerialization.jsonObject(...)`: a damaged export throws the parser's error.
        _ = Assert.IsAssignableFrom<JsonException>(await Refused(pending with { Secrets = secrets with { MaFileJSON = "{" } }));
        Assert.Equal(SteamWebError.BadResponse, await Refused(pending, code: ""));
        Assert.Equal(SteamWebError.BadResponse, await Refused(pending, code: new string('1', 33)));
        Assert.Equal(SteamWebError.BadResponse, await Refused(pending, session: Session with { SteamID = "76561198000000002" }));
        // Characters, not UTF-16 units: 32 emoji are 32 Characters.
        var wire = new AuthenticatorWire().Reply(new JsonObject { ["success"] = true });
        _ = await wire.Api().FinalizeAsync(Session, pending, string.Concat(Enumerable.Repeat("👍", 32)));
        Assert.Single(wire.Requests);
    }

    [Fact]
    public async Task TestAuthenticatorAddValidatesTheRecordAndSteamsAnswer()
    {
        async Task<Exception> Refused(SteamGuardSetupRecord record, string login = "fixture")
        {
            var wire = new AuthenticatorWire();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => wire.Api().AddAsync(Session, login, record));
            Assert.Empty(wire.Requests);
            return error;
        }
        var fresh = new SteamGuardSetupRecord();
        Assert.Equal(SteamWebError.BadResponse, await Refused(fresh with { Stage = SteamGuardSetupRecordStage.Phone }));
        Assert.Equal(SteamWebError.BadResponse, await Refused(fresh with { Secrets = new GuardSecrets { SharedSecret = "", IdentitySecret = "" } }));
        Assert.Equal(SteamWebError.BadResponse, await Refused(fresh with { DeviceID = "ios:" + Guid.NewGuid() }));
        Assert.Equal(SteamWebError.BadResponse, await Refused(fresh with { DeviceID = "Android:x" }));
        foreach (var login in new[] { "", "bad login", "fixture\n", "fïxture", new string('a', 65) })
            Assert.Equal(SteamWebError.BadResponse, await Refused(fresh, login));

        async Task<SteamGuardSetupRecord> Add(JsonObject response, string login = "fixture")
        {
            var wire = new AuthenticatorWire().Reply(response);
            var result = await wire.Api().AddAsync(Session, login, new SteamGuardSetupRecord());
            Assert.Single(wire.Requests);
            return result;
        }
        async Task<Exception> AddFails(JsonObject response)
        {
            var wire = new AuthenticatorWire().Reply(response);
            var error = await Assert.ThrowsAnyAsync<Exception>(() => wire.Api().AddAsync(Session, "fixture", new SteamGuardSetupRecord()));
            Assert.Single(wire.Requests);
            return error;
        }
        JsonObject With(string key, JsonNode? value)
        {
            var response = SteamAuthenticatorTests.Added;
            if (value is null) _ = response.Remove(key); else response[key] = value;
            return response;
        }
        // `status` is read as Int64 from a string, or as an NSNumber (a boolean is 1 or 0, a fraction truncates).
        Assert.Equal(SteamAuthenticatorError.PhoneRequired, await AddFails(With("status", "2")));
        Assert.Equal(SteamAuthenticatorError.AlreadyPresent, await AddFails(With("status", 29.5)));
        Assert.Equal(SteamAuthenticatorError.Rejected(0), await AddFails(With("status", null)));
        Assert.Equal(SteamAuthenticatorError.Rejected(0), await AddFails(With("status", "one")));
        Assert.Equal(SteamAuthenticatorError.Rejected(0), await AddFails(With("status", false)));
        Assert.Equal(SteamAuthenticatorError.Rejected(-5), await AddFails(With("status", "-5")));
        Assert.Equal(SteamAuthenticatorError.Rejected(8_000_000_000), await AddFails(With("status", 8_000_000_000)));
        Assert.Equal(SteamGuardSetupRecordStage.Activation, (await Add(With("status", true))).Stage);
        Assert.Equal(SteamGuardSetupRecordStage.Activation, (await Add(With("status", "+1"))).Stage);
        foreach (var (key, value) in new (string, JsonNode?)[]
        {
            ("shared_secret", null), ("shared_secret", 1), ("shared_secret", Convert.ToBase64String(new byte[21])),
            ("shared_secret", "AQEBAQEBAQEBAQEBAQEBAQEBAQE"), ("shared_secret", " AQEBAQEBAQEBAQEBAQEBAQEBAQE="),
            ("identity_secret", null), ("identity_secret", Convert.ToBase64String(new byte[19])),
            ("revocation_code", null), ("revocation_code", 12345), ("account_name", null), ("account_name", "fixture2"), ("account_name", "fixtur"),
        })
        {
            Assert.Equal(SteamWebError.BadResponse, await AddFails(With(key, value)));
        }
        Assert.Equal(SteamGuardSetupRecordStage.Activation, (await Add(With("account_name", "FIXTURE"))).Stage);
        // A server time outside 2000...2100 leaves the offset at zero.
        Assert.Equal(0, (await Add(With("server_time", "946684799"))).ServerTimeOffset);
        Assert.Equal(0, (await Add(With("server_time", 4_102_444_801))).ServerTimeOffset);
        Assert.Equal(0, (await Add(With("server_time", null))).ServerTimeOffset);
        Assert.Equal(0, (await Add(With("server_time", "soon"))).ServerTimeOffset);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.InRange((await Add(With("server_time", 946_684_800))).ServerTimeOffset, 946_684_800 - now - 2, 946_684_800 - now);
    }

    [Fact]
    public async Task TestAuthenticatorTransportFailureBranches()
    {
        async Task<Exception> Fail(Action<AuthenticatorWire> script, WebSession? session = null)
        {
            var wire = new AuthenticatorWire();
            script(wire);
            return await Assert.ThrowsAnyAsync<Exception>(() => wire.Api().PhoneVerifiedAsync(session ?? Session));
        }
        var ok = new JsonObject { ["verified_phone"] = true };
        Assert.Equal(SteamWebError.Http(500), await Fail(wire => wire.Reply(ok, eresult: "2", status: 500)));
        Assert.Equal(SteamWebError.Http(199), await Fail(wire => wire.Reply(ok, status: 199)));
        Assert.Equal(SteamWebError.Http(300), await Fail(wire => wire.Reply(ok, status: 300)));
        Assert.Equal(SteamWebError.Eresult(2, null), await Fail(wire => wire.Reply(ok, eresult: "2")));
        Assert.Equal(SteamWebError.Eresult(int.MaxValue, null), await Fail(wire => wire.Reply(ok, eresult: "99999999999")));
        Assert.Equal(SteamWebError.Eresult(-1, null), await Fail(wire => wire.Reply(ok, eresult: "-1")));
        Assert.Equal(SteamWebError.BadResponse, await Fail(wire => wire.Raw(new byte[65536], eresult: "2")));
        _ = Assert.IsAssignableFrom<JsonException>(await Fail(wire => wire.Raw("not json"u8.ToArray())));
        _ = Assert.IsAssignableFrom<JsonException>(await Fail(wire => wire.Raw("1"u8.ToArray())));
        Assert.Equal(SteamWebError.BadResponse, await Fail(wire => wire.Raw("[]"u8.ToArray())));
        Assert.Equal(SteamWebError.BadResponse, await Fail(wire => wire.Raw("{}"u8.ToArray())));
        Assert.Equal(SteamWebError.BadResponse, await Fail(wire => wire.Raw("{\"response\":[]}"u8.ToArray())));
        Assert.Equal(SteamWebError.BadResponse, await Fail(wire => wire.Reply(new JsonObject())));
        Assert.Equal(SteamWebError.BadResponse, await Fail(wire => wire.Reply(new JsonObject { ["verified_phone"] = "true" })));
        Assert.Equal(SteamWebError.NotSignedIn, await Fail(_ => { }, Session with { AccessToken = "" }));
        Assert.Equal(SteamWebError.NotSignedIn, await Fail(_ => { }, Session with { SteamID = "123" }));
        Assert.Equal(SteamWebError.NotSignedIn, await Fail(_ => { }, Session with { SteamID = "76561198000000001\n" }));
        // Accepted: no x-eresult, a header that is not a number, "+1", a body just under the limit, 2xx statuses.
        foreach (var (eresult, status) in new (string?, int)[] { (null, 200), ("OK", 200), ("+1", 200), (" 2", 204), ("1", 299) })
        {
            var wire = new AuthenticatorWire().Reply(ok, eresult, status);
            Assert.True(await wire.Api().PhoneVerifiedAsync(Session));
        }
        var padding = 65535 - "{\"response\":{\"verified_phone\":false,\"pad\":\"\"}}".Length;
        var large = Encoding.UTF8.GetBytes("{\"response\":{\"verified_phone\":false,\"pad\":\"" + new string('x', padding) + "\"}}");
        Assert.Equal(65535, large.Length);
        Assert.False(await new AuthenticatorWire().Raw(large).Api().PhoneVerifiedAsync(Session));
        Assert.True(await new AuthenticatorWire().Reply(new JsonObject { ["verified_phone"] = 1 }).Api().PhoneVerifiedAsync(Session));
        // The public constructor sends through the account's route; a never-configured network refuses as locked.
        Assert.Equal(ProxyError.Locked, await Assert.ThrowsAsync<ProxyError>(() => new SteamAuthenticator(SteamConnection.Blocked).PhoneVerifiedAsync(Session)));
    }

    [Fact]
    public async Task TestAuthenticatorPhoneStepsRequestsAndValidation()
    {
        var wire = new AuthenticatorWire()
            .Reply(new JsonObject { ["verified_phone"] = false })
            .Reply(new JsonObject { ["confirmation_email_address"] = "f***@example.test" })
            .Reply(new JsonObject { ["awaiting_email_confirmation"] = true })
            .Reply(new JsonObject())
            .Reply(new JsonObject())
            .Reply(new JsonObject { ["verified_phone"] = true });
        var api = wire.Api();
        Assert.False(await api.PhoneVerifiedAsync(Session));
        Assert.Equal("f***@example.test", await api.SetPhoneAsync(Session, "+905551234567", "TR"));
        Assert.True(await api.AwaitingPhoneEmailAsync(Session));
        await api.SendPhoneSMSAsync(Session);
        await api.VerifyPhoneAsync(Session, "AB 12&");
        var requests = wire.Requests;
        Assert.Equal(6, requests.Count);
        AssertRequest(requests[0], "IPhoneService/AccountPhoneStatus", "access_token=fixture-access");
        AssertRequest(requests[1], "IPhoneService/SetAccountPhoneNumber", "access_token=fixture-access&phone_number=%2B905551234567&phone_country_code=TR");
        AssertRequest(requests[2], "IPhoneService/IsAccountWaitingForEmailConfirmation", "access_token=fixture-access");
        AssertRequest(requests[3], "IPhoneService/SendPhoneVerificationCode", "access_token=fixture-access");
        AssertRequest(requests[4], "IPhoneService/VerifyAccountPhoneWithCode", "access_token=fixture-access&code=AB%2012%26");
        AssertRequest(requests[5], "IPhoneService/AccountPhoneStatus", "access_token=fixture-access");

        var phoneError = SteamWebError.Steam("Enter a phone number with its country prefix, such as +905551234567, and a two-letter country such as TR.");
        foreach (var (number, country) in new[]
        {
            ("905551234567", "TR"), ("+0555123456", "TR"), ("+123456", "TR"), ("+1234567890123456", "TR"), ("+90555123456\n", "TR"),
            ("+90 5551234567", "TR"), ("+9055512345٦7", "TR"), ("+905551234567", "tr"), ("+905551234567", "TUR"), ("+905551234567", "TR\n"),
            ("+905551234567", "T"), ("+905551234567", "ＴＲ"), ("", ""),
        })
        {
            var idle = new AuthenticatorWire();
            Assert.Equal(phoneError, await Assert.ThrowsAsync<SteamWebError>(() => idle.Api().SetPhoneAsync(Session, number, country)));
            Assert.Empty(idle.Requests);
        }
        foreach (var number in new[] { "+1234567", "+123456789012345" })
            Assert.Equal("x", await new AuthenticatorWire().Reply(new JsonObject { ["confirmation_email_address"] = "x" }).Api().SetPhoneAsync(Session, number, "US"));
        Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() =>
            new AuthenticatorWire().Reply(new JsonObject { ["confirmation_email_address"] = "" }).Api().SetPhoneAsync(Session, "+905551234567", "TR")));
        Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() =>
            new AuthenticatorWire().Reply(new JsonObject()).Api().SetPhoneAsync(Session, "+905551234567", "TR")));
        Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() =>
            new AuthenticatorWire().Reply(new JsonObject { ["awaiting_email_confirmation"] = "no" }).Api().AwaitingPhoneEmailAsync(Session)));
        Assert.False(await new AuthenticatorWire().Reply(new JsonObject { ["awaiting_email_confirmation"] = 0 }).Api().AwaitingPhoneEmailAsync(Session));

        foreach (var code in new[] { "", new string('1', 33) })
        {
            var idle = new AuthenticatorWire();
            Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => idle.Api().VerifyPhoneAsync(Session, code)));
            Assert.Empty(idle.Requests);
        }
        var unverified = new AuthenticatorWire().Reply(new JsonObject()).Reply(new JsonObject { ["verified_phone"] = false });
        Assert.Equal(SteamWebError.Steam("Steam has not verified this phone number. Check the SMS code and try again."),
            await Assert.ThrowsAsync<SteamWebError>(() => unverified.Api().VerifyPhoneAsync(Session, new string('1', 32))));
        Assert.Equal(2, unverified.Requests.Count);
        // A failed verification call stops before the status check.
        var rejected = new AuthenticatorWire().Reply(new JsonObject(), eresult: "88");
        Assert.Equal(SteamWebError.Eresult(88, null), await Assert.ThrowsAsync<SteamWebError>(() => rejected.Api().VerifyPhoneAsync(Session, "12345")));
        Assert.Single(rejected.Requests);
    }

    [Fact]
    public void TestAuthenticatorErrorsHaveSwiftDescriptions()
    {
        Assert.Equal("Steam requires a verified phone number for this account.", SteamAuthenticatorError.PhoneRequired.Message);
        Assert.Equal("Steam reports an existing authenticator. Import its maFile; Vault will not replace it.", SteamAuthenticatorError.AlreadyPresent.Message);
        Assert.Equal("Steam rejected the activation code. Check the email or SMS and try again.", SteamAuthenticatorError.InvalidCode.Message);
        Assert.Equal("Steam could not complete authenticator setup (status 84).", SteamAuthenticatorError.Rejected(84).Message);
        Assert.Equal("Steam could not complete authenticator setup (status -3).", SteamAuthenticatorError.Rejected(-3).Message);
        Assert.Equal(SteamAuthenticatorError.Rejected(84), SteamAuthenticatorError.Rejected(84));
        Assert.NotEqual(SteamAuthenticatorError.Rejected(84), SteamAuthenticatorError.Rejected(85));
        Assert.NotEqual(SteamAuthenticatorError.PhoneRequired, SteamAuthenticatorError.AlreadyPresent);
    }
}
