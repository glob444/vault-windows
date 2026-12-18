using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/SteamAuthenticatorTests.swift: the actor AuthenticatorResponses and the class
// SteamAuthenticatorTests. Swift's `request.url?.path` drops a trailing "/"; .NET's AbsolutePath keeps it, so the
// path is compared without it. `XCTAssertNil(request.url?.query)` is "no '?' in the URL".

/// <summary>Swift's <c>private actor AuthenticatorResponses</c>: canned replies in order, every request recorded.</summary>
internal sealed class AuthenticatorResponses
{
    private readonly Lock gate = new();
    private readonly Queue<byte[]> replies;
    private readonly List<URLRequest> requests = [];
    private readonly string result;

    public AuthenticatorResponses(IEnumerable<JsonObject> replies, string result = "1")
    {
        this.replies = new Queue<byte[]>(replies.Select(reply => VaultJson.Serialize(new JsonObject { ["response"] = reply.DeepClone() })));
        this.result = result;
    }

    public IReadOnlyList<URLRequest> Requests
    {
        get { lock (gate) return [.. requests]; }
    }

    public Task<(byte[] Data, HTTPURLResponse Response)> Send(URLRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            requests.Add(request);
            if (replies.Count == 0) throw SteamWebError.BadResponse;
            return Task.FromResult((replies.Dequeue(), new HTTPURLResponse(request.Url, 200, new Dictionary<string, string> { ["x-eresult"] = result })));
        }
    }
}

public class SteamAuthenticatorTests
{
    private readonly WebSession session = new() { SteamID = "76561198000000001", AccessToken = "fixture-access", RefreshToken = "fixture-refresh" };

    internal static JsonObject Added => new()
    {
        ["status"] = 1, ["account_name"] = "fixture", ["shared_secret"] = Convert.ToBase64String(Enumerable.Repeat((byte)1, 20).ToArray()),
        ["identity_secret"] = Convert.ToBase64String(Enumerable.Repeat((byte)2, 20).ToArray()), ["revocation_code"] = "R12345",
        ["serial_number"] = "123", ["token_gid"] = "fixture-token", ["server_time"] = "1800000000",
    };

    /// <summary>
    /// <c>URLComponents(string: "https://fixture.test/?" + body)?.queryItems</c>: "&amp;"-separated items, split at the
    /// first "=", percent-decoded ("+" stays "+").
    /// </summary>
    internal static Dictionary<string, string> Fields(URLRequest request)
    {
        var query = Encoding.UTF8.GetString(request.HttpBody ?? []);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in query.Split('&'))
        {
            var equals = item.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString(equals < 0 ? item : item[..equals]);
            fields.Add(name, equals < 0 ? "" : Uri.UnescapeDataString(item[(equals + 1)..]));
        }
        return fields;
    }

    private static SteamAuthenticator Api(AuthenticatorResponses fixture) => new(fixture.Send);

    [Fact]
    public async Task TestEnrollmentSavesCompleteExportAndFinalizesWithServerClock()
    {
        var fixture = new AuthenticatorResponses([Added, new JsonObject { ["success"] = true, ["want_more"] = true, ["server_time"] = "1800000030" }, new JsonObject { ["success"] = true }]);
        var api = Api(fixture);
        var initial = new SteamGuardSetupRecord();
        var pending = await api.AddAsync(session, "fixture", initial);
        Assert.Equal(initial.DeviceID, pending.DeviceID);
        Assert.Equal(SteamGuardSetupRecordStage.Activation, pending.Stage);
        Assert.Equal("R12345", pending.Secrets?.RevocationCode);
        var secrets = await api.FinalizeAsync(session, pending, "123456");
        var raw = Assert.IsType<JsonObject>(VaultJson.Parse(Assert.IsType<string>(secrets.MaFileJSON)));
        Assert.True(SteamJSONBridge.AsBool(raw["fully_enrolled"]));
        Assert.Equal("123", SteamJSONBridge.AsString(raw["serial_number"]));
        var parsed = MaFile.Parse(Encoding.UTF8.GetBytes(Assert.IsType<string>(secrets.MaFileJSON)));
        Assert.Equal(session.SteamID, parsed.SteamID);
        var requests = fixture.Requests;
        Assert.Equal(3, requests.Count);
        foreach (var request in requests)
        {
            Assert.DoesNotContain('?', request.Url.OriginalString);
            Assert.Equal("api.steampowered.com", request.Url.Host);
            Assert.Equal("POST", request.HttpMethod);
            Assert.Equal(session.AccessToken, Fields(request)["access_token"]);
        }
        Assert.Equal(initial.DeviceID, Fields(requests[0])["device_identifier"]);
        Assert.Equal("1800000060", Fields(requests[2])["authenticator_time"]);
        Assert.Equal(SteamGuard.Code(Enumerable.Repeat((byte)1, 20).ToArray(), 1800000060), Fields(requests[2])["authenticator_code"]);
    }

    [Fact]
    public async Task TestEnrollmentRejectsWrongIdentityAndIncompleteSecrets()
    {
        foreach (var (key, value) in new[] { ("account_name", "someone_else"), ("shared_secret", "AQ=="), ("identity_secret", "invalid"), ("revocation_code", "") })
        {
            var response = Added; response[key] = value;
            var fixture = new AuthenticatorResponses([response]);
            var api = Api(fixture);
            Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => api.AddAsync(session, "fixture", new SteamGuardSetupRecord())));
        }
    }

    [Fact]
    public async Task TestRejectedOrExistingEnrollmentDoesNotRetry()
    {
        foreach (var (status, expected) in new[] { (2, SteamAuthenticatorError.PhoneRequired), (29, SteamAuthenticatorError.AlreadyPresent), (84, SteamAuthenticatorError.Rejected(84)) })
        {
            var fixture = new AuthenticatorResponses([new JsonObject { ["status"] = status }]);
            var api = Api(fixture);
            Assert.Equal(expected, await Assert.ThrowsAsync<SteamAuthenticatorError>(() => api.AddAsync(session, "fixture", new SteamGuardSetupRecord())));
            Assert.Single(fixture.Requests);
        }
    }

    [Fact]
    public async Task TestPendingMaterialCannotBeEnrolledAgainOrActivatedForAnotherAccount()
    {
        var fixture = new AuthenticatorResponses([Added]);
        var api = Api(fixture);
        var pending = await api.AddAsync(session, "fixture", new SteamGuardSetupRecord());
        Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => api.AddAsync(session, "fixture", pending)));
        var other = session with { SteamID = "76561198000000002" };
        Assert.Equal(SteamWebError.BadResponse, await Assert.ThrowsAsync<SteamWebError>(() => api.FinalizeAsync(other, pending, "123456")));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task TestActivationRejectionAndClockChecksAreBounded()
    {
        foreach (var responses in new[]
        {
            new[] { new JsonObject { ["status"] = 89, ["success"] = false } },
            Enumerable.Range(0, 10).Select(_ => new JsonObject { ["success"] = true, ["want_more"] = true }).ToArray(),
        })
        {
            var fixture = new AuthenticatorResponses([Added, .. responses]);
            var api = Api(fixture);
            var pending = await api.AddAsync(session, "fixture", new SteamGuardSetupRecord());
            var error = await Assert.ThrowsAnyAsync<Exception>(() => api.FinalizeAsync(session, pending, "123456"));
            if (responses.Length == 1) Assert.Equal(SteamAuthenticatorError.InvalidCode, Assert.IsType<SteamAuthenticatorError>(error));
            Assert.Equal(responses.Length + 1, fixture.Requests.Count);
            Assert.NotNull(pending.Secrets);
        }
    }

    [Fact]
    public async Task TestEmailSignInCodeUsesBoundProtobufChallengeAndPropagatesRejection()
    {
        foreach (var result in new[] { "1", "65" })
        {
            var auth = new SteamAuth((request, _) =>
            {
                Assert.DoesNotContain('?', request.Url.OriginalString);
                Assert.Equal("/IAuthenticationService/UpdateAuthSessionWithSteamGuardCode/v1", request.Url.AbsolutePath.TrimEnd('/'));
                var encoded = Fields(request).First().Value;
                var body = new ProtobufReader(Assert.IsType<byte[]>(SwiftBase64.Decode(encoded)));
                Assert.Equal(42UL, body.UInt64(1));
                Assert.Equal(76561198000000001UL, body.UInt64(2));
                Assert.Equal("AB123", body.String(3));
                Assert.Equal(2UL, body.UInt64(4));
                return Task.FromResult((Array.Empty<byte>(), new HTTPURLResponse(request.Url, 200, new Dictionary<string, string> { ["x-eresult"] = result })));
            });
            try
            {
                await auth.CompleteEmailChallengeAsync(42, 76561198000000001, "f***@example.test", (hint, _) =>
                {
                    Assert.Equal("f***@example.test", hint); return Task.FromResult("AB123");
                });
                Assert.Equal("1", result);
            }
            catch (SteamWebError error)
            {
                Assert.Equal("65", result); Assert.Contains("email sign-in code", error.Message, StringComparison.Ordinal);
            }
        }
        var blocked = new SteamAuth((_, _) => throw new Xunit.Sdk.XunitException("Unexpected request"));
        Assert.Equal(SteamWebError.NeedsEmailCode(null),
            await Assert.ThrowsAsync<SteamWebError>(() => blocked.CompleteEmailChallengeAsync(1, 1, hint: null, emailCode: null)));
    }
}
