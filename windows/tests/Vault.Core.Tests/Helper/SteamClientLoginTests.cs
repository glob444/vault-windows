using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/SteamClientLoginTests.swift.
// - These tests use the real relay, as in Swift; a missing runtime fails them instead of skipping.
// - String(reflecting:) and Mirror(reflecting:) are NetglueRedaction.Reflecting and MirrorIsEmpty (Network tests).
// - The Swift Task that is cancelled becomes a CancellationToken passed to SignInAsync.
[Collection(HelperCollection.Name)]
public sealed class SteamClientLoginTests : IAsyncLifetime
{
    private const string SteamID = "76561198000000000";

    private static string Runtime => HelperTestSupport.Runtime;

    private static TempDirectory Fixture(string source)
    {
        _ = Runtime;
        var root = new TempDirectory();
        _ = HelperTestSupport.Script(root, "login.cjs", source);
        return root;
    }

    internal static string Token(string? subject = null, string[]? audience = null)
    {
        var data = VaultJson.Serialize(new JsonObject
        {
            ["sub"] = subject ?? SteamID,
            ["aud"] = new JsonArray([.. (audience ?? ["client", "web"]).Select(item => (JsonNode?)item)]),
            ["exp"] = 2_000_000_000,
        });
        return "e30." + Convert.ToBase64String(data).Replace("+", "-", StringComparison.Ordinal).Replace("/", "_", StringComparison.Ordinal)
            .Replace("=", "", StringComparison.Ordinal) + ".fixture";
    }

    private static Task<RefreshToken> SignIn(string script, double timeout = 3, CancellationToken cancellationToken = default) =>
        new SteamClientLogin(Runtime, script, SteamID, timeout: timeout)
            .SignInAsync("testaccount", "synthetic-password", "BCDFG", cancellationToken);

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => HelperTestSupport.AssertNoHelperLeftAsync();

    [Fact]
    public Task TestCannedTokenTravelsOnlyThroughPipeAndHasValidatedClaims() => HelperTestSupport.OnMainActor(async () =>
    {
        var canned = Token();
        using var root = Fixture($$"""
            require('node:readline').createInterface({input:process.stdin}).once('line',line=>{
              const r=JSON.parse(line);
              if(r.operation!=='login'||r.password!=='synthetic-password'||r.code!=='BCDFG'||!r.relayPort)process.exit(1);
              process.stdout.write(JSON.stringify({event:'result',refreshToken:'{{canned}}'})+'\n');
            });
            """);
        var result = await SignIn(root.File("login.cjs"));
        Assert.Equal(SteamID, result.SteamID);
        Assert.Equal(["client", "web"], result.Audiences);
        Assert.Equal(SwiftDate.FromUnixSeconds(2_000_000_000), result.ExpiresAt);
        Assert.True(result.WithBytes(bytes => bytes.SequenceEqual(Encoding.UTF8.GetBytes(canned))));
        Assert.DoesNotContain(canned, NetglueRedaction.Reflecting(result), StringComparison.Ordinal);
        Assert.True(NetglueRedaction.MirrorIsEmpty(result));
        result.Zeroize();
        Assert.True(result.WithBytes(bytes => bytes.IsEmpty));
    });

    [Fact]
    public Task TestMismatchedSubjectAndMissingClientAudienceRejected() => HelperTestSupport.OnMainActor(async () =>
    {
        foreach (var canned in new[] { Token(subject: "76561198000000001"), Token(audience: ["web"]), "malformed" })
        {
            using var root = Fixture($$"""process.stdin.once('data',()=>process.stdout.write(JSON.stringify({event:'result',refreshToken:'{{canned}}'})+'\n'));""");
            var error = await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => SignIn(root.File("login.cjs")));
            Assert.Contains(error, new[] { SteamClientLogin.Failure.AccountMismatch, SteamClientLogin.Failure.InvalidToken });
        }
    });

    [Fact]
    public Task TestHelperErrorsAreMappedAndUnknownDetailsDiscarded() => HelperTestSupport.OnMainActor(async () =>
    {
        foreach (var (code, expected) in new[]
        {
            ("ACCOUNT_MISMATCH", SteamClientLogin.Failure.AccountMismatch), ("EMAIL_GUARD", SteamClientLogin.Failure.EmailGuard),
            ("GUARD_REJECTED", SteamClientLogin.Failure.GuardRejected), ("TIMEOUT", SteamClientLogin.Failure.TimedOut),
            ("synthetic-secret", SteamClientLogin.Failure.ConnectionFailed),
        })
        {
            using var root = Fixture($$"""process.stdin.once('data',()=>process.stdout.write(JSON.stringify({event:'error',code:'{{code}}'})+'\n'));""");
            var error = await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => SignIn(root.File("login.cjs")));
            Assert.Equal(expected, error);
            Assert.DoesNotContain("synthetic-secret", NetglueRedaction.Reflecting(error), StringComparison.Ordinal);
        }
    });

    [Fact]
    public Task TestRealLoginScriptLoadsInsideSandboxWithoutStartingLogin() => HelperTestSupport.OnMainActor(async () =>
    {
        var script = HelperTestSupport.UtilityScript("login.cjs");
        var error = await Assert.ThrowsAsync<SteamClientLogin.Failure>(() =>
            new SteamClientLogin(Runtime, script, SteamID, timeout: 5).SignInAsync("", "", ""));
        Assert.Equal(SteamClientLogin.Failure.InvalidRequest, error);
    });

    [Fact]
    public Task TestSilentHelperTimesOutAndCancellationReturnsPromptly() => HelperTestSupport.OnMainActor(async () =>
    {
        using var root = Fixture("process.stdin.resume();");
        var script = root.File("login.cjs");
        Assert.Equal(SteamClientLogin.Failure.TimedOut, await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => SignIn(script, timeout: 0.2)));
        using var cancellation = new CancellationTokenSource();
        var task = SignIn(script, cancellationToken: cancellation.Token);
        await Task.Delay(100);
        await cancellation.CancelAsync();
        Assert.Equal(SteamClientLogin.Failure.Cancelled, await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => task));
    });

    [Fact]
    public Task TestMalformedAndDuplicateRepliesRejectedWithoutLeakingOutput() => HelperTestSupport.OnMainActor(async () =>
    {
        foreach (var reply in new[] { """{"event":"result","refreshToken":"synthetic-secret","refreshToken":"another"}""", """{"event":"result","refreshToken":null}""", "synthetic-secret" })
        {
            var jsArray = VaultJson.SerializeToString(new JsonArray(reply));
            using var root = Fixture($"process.stdin.once('data',()=>process.stdout.write({jsArray}[0]+'\\n'));");
            Assert.Equal(SteamClientLogin.Failure.InvalidResponse, await Assert.ThrowsAsync<SteamClientLogin.Failure>(() => SignIn(root.File("login.cjs"))));
        }
    });
}
