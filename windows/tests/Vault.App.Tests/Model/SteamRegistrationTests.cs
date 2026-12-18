using System.Globalization;
using System.Text.Json.Nodes;
using Vault.App.Tests.Services;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>Port of Tests/VaultAppTests/SteamRegistrationTests.swift, test for test.</summary>
[Collection(WpfCollection.Name)]
public sealed class SteamRegistrationTests
{
    private static VaultModel Fixture(TempDirectory root, out SymmetricKey key)
    {
        var document = new VaultDocument
        {
            Accounts = [new Account { DisplayName = "Existing", Login = "existing", Password = "original", SteamID = "76561198000000002" }],
        };
        return BrowserTestSupport.Model(root, document, out key);
    }

    private static Task<JsonObject> Send(VaultModel model, string token, JsonObject request) => BrowserTestSupport.Send(model, token, request);

    private static Account? Find(VaultModel model, Guid id) => model.Accounts.FirstOrDefault(account => account.Id == id);

    private static Guid Unwrap(Guid? id)
    {
        Assert.NotNull(id);
        return id.Value;
    }

    [Fact]
    public void TestNativeSignupSavesAcrossPagesAndPromotesOnlyMatchingSubmittedAccount() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var id = Unwrap(model.CreateSteamRegistrationDraft());
            model.SelectedID = model.Accounts[0].Id;
            var token = model.Browser.RegistrationGrants.Issue(id);
            var request = new JsonObject
            {
                ["accountID"] = id.UuidString(), ["action"] = "signupCapture", ["pageURL"] = SteamRegistrationPolicy.Url.OriginalString,
                ["registration"] = new JsonObject { ["email"] = "fixture@example.test", ["country"] = "TR" },
            };
            var unarmed = await Send(model, token, request);
            Assert.Equal(false, unarmed.Flag("ok"));
            var launch = model.Browser.LaunchGrants.Issue(id, lifetime: 120);
            var armed = await Send(model, token, new JsonObject { ["accountID"] = id.UuidString(), ["action"] = "prepareSignup", ["launchToken"] = launch });
            Assert.Equal(true, armed.Flag("ok"));
            var email = await Send(model, token, request);
            Assert.Equal(true, email.Flag("ok"));
            Assert.Null(email["registration"]);
            Assert.Null(email["password"]);
            request["pageURL"] = "https://store.steampowered.com/join/completesignup?creationid=fixture";
            request["registration"] = new JsonObject { ["login"] = "fresh_fixture", ["password"] = "fixture-password", ["submitted"] = true };
            var saved = await Send(model, token, request);
            Assert.Equal(true, saved.Flag("ok"));
            var draftAccount = Find(model, id);
            Assert.NotNull(draftAccount);
            Assert.Equal("", draftAccount.Login);
            Assert.Equal("fixture@example.test", draftAccount.SteamRegistration?.Email);
            Assert.Equal("fixture-password", draftAccount.SteamRegistration?.Password);
            var reloaded = model.Store.Load(key).Accounts.FirstOrDefault(account => account.Id == id);
            Assert.NotNull(reloaded);
            Assert.Equal(draftAccount.SteamRegistration?.Email, reloaded.SteamRegistration?.Email);
            Assert.Equal(draftAccount.SteamRegistration?.Password, reloaded.SteamRegistration?.Password);
            Assert.Equal(true, reloaded.SteamRegistration?.Submitted);
            var context = await Send(model, token, new JsonObject { ["action"] = "context" });
            Assert.Null(context["password"]);
            Assert.Null(context["email"]);
            Assert.Null(context["registration"]);
            var complete = new JsonObject
            {
                ["accountID"] = id.UuidString(), ["action"] = "signupComplete", ["pageURL"] = "https://store.steampowered.com/",
                ["observedSteamID"] = "76561198000000001", ["observedAccountName"] = "wrong_account",
            };
            var mismatch = await Send(model, token, complete);
            Assert.Equal(false, mismatch.Flag("ok"));
            Assert.True(Find(model, id)!.SteamRegistration!.Pending);
            complete["observedAccountName"] = "FRESH_FIXTURE";
            var finished = await Send(model, token, complete);
            Assert.Equal(true, finished.Flag("complete"));
            Assert.Null(finished["capture"]); // signup still completes when no capture grant can be issued
            var account = Find(model, id);
            Assert.NotNull(account);
            Assert.Equal("fresh_fixture", account.Login);
            Assert.Equal("fixture-password", account.Password);
            Assert.Equal("76561198000000001", account.SteamID);
            Assert.Equal("fixture@example.test", account.Fields.FirstOrDefault(field => field.Label == "Email")?.Value);
            Assert.Equal("TR", account.Fields.FirstOrDefault(field => field.Label == "Country of residence")?.Value);
            Assert.Equal("", account.SteamRegistration?.Password);
            Assert.Equal(true, account.SteamRegistration?.Verified);
            Assert.Equal("original", model.Accounts[0].Password);
            var replay = await Send(model, token, request);
            Assert.Equal(false, replay.Flag("ok"));
            Assert.DoesNotContain("fixture-password", AccountDiff.Summary(draftAccount, account), StringComparison.Ordinal);
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestFinishedSignupGetsACaptureGrantForTheSameBrowser() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var tokens = new BrowserCaptureTokens(new string('a', 32));
            model.Browser.CaptureTokens = tokens;
            var port = await model.Browser.Server.StartAsync();
            var id = Unwrap(model.CreateSteamRegistrationDraft());
            var token = model.Browser.RegistrationGrants.Issue(id);
            var launch = model.Browser.LaunchGrants.Issue(id, lifetime: 120);
            var armed = await Send(model, token, new JsonObject { ["accountID"] = id.UuidString(), ["action"] = "prepareSignup", ["launchToken"] = launch });
            Assert.Equal(true, armed.Flag("ok"));
            var saved = await Send(model, token, new JsonObject
            {
                ["accountID"] = id.UuidString(), ["action"] = "signupCapture",
                ["pageURL"] = "https://store.steampowered.com/join/completesignup?creationid=fixture",
                ["registration"] = new JsonObject { ["email"] = "fixture@example.test", ["login"] = "fresh_fixture", ["password"] = "fixture-password", ["submitted"] = true },
            });
            Assert.Equal(true, saved.Flag("ok"));
            Assert.Null(saved["capture"]); // no grant before Steam shows the new account signed in
            const string steamID = "76561198000000001";
            var finished = await Send(model, token, new JsonObject
            {
                ["accountID"] = id.UuidString(), ["action"] = "signupComplete", ["pageURL"] = "https://store.steampowered.com/",
                ["observedSteamID"] = steamID, ["observedAccountName"] = "FRESH_FIXTURE",
            });
            Assert.Equal(true, finished.Flag("complete"));
            var capture = finished["capture"] as JsonObject;
            Assert.NotNull(capture);
            Assert.Equal(new HashSet<string> { "accountID", "accountName", "steamid64", "targetUrl", "endpoint", "token", "expiresAt", "selected" },
                capture.Select(pair => pair.Key).ToHashSet());
            Assert.Equal(id.UuidString(), capture.Text("accountID"));
            Assert.Equal("fresh_fixture", capture.Text("accountName")); // the login as Vault saved it, which later saves compare exactly
            Assert.Equal(steamID, capture.Text("steamid64"));
            Assert.Equal(BrowserAction.Steam.Url().OriginalString, capture.Text("targetUrl"));
            Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/api/browser/capture"), capture.Text("endpoint"));
            Assert.Equal(SwiftEnum.AllCases<SteamDetail>().Select(detail => detail.RawValue()).ToHashSet(),
                ((capture["selected"] as JsonArray) ?? []).Select(node => node!.GetValue<string>()).ToHashSet());
            Assert.NotNull(capture["expiresAt"]);
            var expires = capture["expiresAt"]!.GetValue<double>() / 1000;
            Assert.True(expires > DateTimeOffset.UtcNow.ToUnixSeconds());
            Assert.True(expires <= DateTimeOffset.UtcNow.ToUnixSeconds() + BrowserCaptureTokens.Lifetime);
            // The grant survives the revocation that saving the new login triggers, and is bound to this account only.
            var grant = capture.Text("token");
            Assert.NotNull(grant);
            var binding = new AssistBinding(id, "fresh_fixture", steamID, BrowserAction.Steam.Url().OriginalString);
            tokens.Validate(grant, binding, tokens.ExtensionOrigin, steamID, BrowserAction.ApiKey.Url().OriginalString);
            var other = new AssistBinding(model.Accounts[0].Id, "existing", "76561198000000002", binding.PageURL);
            _ = Assert.ThrowsAny<Exception>(() => tokens.Validate(grant, other, tokens.ExtensionOrigin, "76561198000000002", BrowserAction.ApiKey.Url().OriginalString));
            // Vault's capture endpoint accepts a save from the API key page for the account it just created,
            // sent exactly as the extension builds it from the grant.
            const string apiKey = "0123456789ABCDEF0123456789ABCDEF";
            (int Status, JsonObject Body) Save(string page, string? name = null)
            {
                var body = new JsonObject
                {
                    ["token"] = grant, ["accountID"] = capture["accountID"]!.DeepClone(), ["accountName"] = name ?? capture.Text("accountName"),
                    ["steamid64"] = capture["steamid64"]!.DeepClone(), ["targetUrl"] = capture["targetUrl"]!.DeepClone(), ["pageUrl"] = page,
                    ["detail"] = "apiKey", ["observedSteamid64"] = steamID, ["value"] = apiKey, ["redemptionConfirmed"] = false,
                };
                var response = model.Browser.HandleCapture(new BrowserHTTPRequest("POST", "/api/browser/capture",
                    new Dictionary<string, string> { ["origin"] = tokens.ExtensionOrigin, ["content-type"] = "application/json" }, VaultJson.Serialize(body)));
                return (response.Status, VaultJson.ParseObject(response.Body) ?? []);
            }
            Assert.Equal(403, Save(BrowserAction.ApiKey.Url().OriginalString, name: "FRESH_FIXTURE").Status); // the login must match Vault's exactly
            Assert.Equal(403, Save("https://steamcommunity.com/").Status); // only a page that shows this detail may save it
            var stored = Save(BrowserAction.ApiKey.Url().OriginalString);
            Assert.Equal(200, stored.Status);
            Assert.Equal(true, stored.Body.Flag("ok"));
            Assert.Equal("saved", stored.Body.Text("outcome"));
            var created = Find(model, id);
            Assert.NotNull(created);
            Assert.Equal(apiKey, created.Fields.FirstOrDefault(field => SteamDetail.ApiKey.Matches(field))?.Value.ToUpperInvariant());
            Assert.Empty(model.Accounts[0].Fields); // the other account is untouched
            model.Browser.Revoke(id);
            Assert.Equal(403, Save(BrowserAction.ApiKey.Url().OriginalString).Status);
            _ = Assert.ThrowsAny<Exception>(() => tokens.Validate(grant, binding, tokens.ExtensionOrigin, steamID, BrowserAction.ApiKey.Url().OriginalString));
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestWrongPageAccountAndCredentialReadsAreRejectedAndLockKeepsEncryptedDraft() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var id = Unwrap(model.CreateSteamRegistrationDraft());
            var token = model.Browser.RegistrationGrants.Issue(id);
            var launch = model.Browser.LaunchGrants.Issue(id);
            _ = await Send(model, token, new JsonObject { ["accountID"] = id.UuidString(), ["action"] = "prepareSignup", ["launchToken"] = launch });
            var request = new JsonObject
            {
                ["accountID"] = id.UuidString(), ["action"] = "signupCapture", ["pageURL"] = SteamRegistrationPolicy.Url.OriginalString,
                ["registration"] = new JsonObject { ["login"] = "fixture", ["password"] = "fixture-only-password", ["email"] = "fixture@example.test" },
            };
            JsonObject[] changes =
            [
                new() { ["accountID"] = model.Accounts[0].Id.UuidString() }, new() { ["pageURL"] = "https://evil.test/join/" },
                new() { ["pageURL"] = "https://steamcommunity.com/join/" }, new() { ["pageURL"] = "https://store.steampowered.com/login/" },
                new() { ["pageURL"] = "https://store.steampowered.com/join/#other" }, new() { ["action"] = "login" }, new() { ["action"] = "guardCode" },
            ];
            foreach (var change in changes)
            {
                var rejected = await Send(model, token, request.Merging(change));
                Assert.Equal(false, rejected.Flag("ok"));
                Assert.Null(rejected["password"]);
            }
            _ = await Send(model, token, request);
            var complete = await Send(model, token, new JsonObject
            {
                ["accountID"] = id.UuidString(), ["action"] = "signupComplete", ["pageURL"] = "https://store.steampowered.com/",
                ["observedAccountName"] = "fixture", ["observedSteamID"] = "76561198000000001",
            });
            Assert.Equal(false, complete.Flag("ok")); // Typing without submitting must not verify a signup
            model.Lock();
            var locked = await Send(model, token, request);
            Assert.Equal(false, locked.Flag("ok"));
            Assert.Equal("fixture-only-password", model.Store.Load(key).Accounts.FirstOrDefault(account => account.Id == id)?.SteamRegistration?.Password);
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestDuplicateAndEditedAccountsKeepDraftAndNeverOverwriteExistingCredentials() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var id = Unwrap(model.CreateSteamRegistrationDraft());
            model.CaptureSteamRegistration(id, new SteamRegistrationInput { Login = "existing", Password = "new-password", Email = "test@example.test", Submitted = true });
            _ = Assert.ThrowsAny<Exception>(() => model.FinishSteamRegistration(id));
            Assert.Equal("original", model.Accounts[0].Password);
            Assert.Equal("new-password", Find(model, id)?.SteamRegistration?.Password);
            model.CaptureSteamRegistration(id, new SteamRegistrationInput { Login = "fresh_fixture" });
            Assert.Equal(false, Find(model, id)?.SteamRegistration?.Submitted);
            var account = Find(model, id)!;
            account = account with { Password = "manually-edited" };
            model.Update(account);
            _ = Assert.ThrowsAny<Exception>(() => model.FinishSteamRegistration(id));
            Assert.Equal("manually-edited", Find(model, id)?.Password);
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestPasswordTypedIntoAccountFillsMissedCaptureForSteamGuardSetup() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var id = Unwrap(model.CreateSteamRegistrationDraft());
            // Capture saved the login, then disconnected before the password was typed.
            model.CaptureSteamRegistration(id, new SteamRegistrationInput { Login = "fresh_fixture", Email = "test@example.test" });
            var account = Find(model, id);
            Assert.NotNull(account);
            Assert.Equal("", account.SignupCredentials.Password);
            account = account with { Login = "Fresh_Fixture", Password = "typed-by-hand" };
            model.Update(account);
            account = Find(model, id);
            Assert.NotNull(account);
            Assert.Equal("fresh_fixture", account.SignupCredentials.Login);
            Assert.Equal("typed-by-hand", account.SignupCredentials.Password);
            model.FinishSteamRegistration(id);
            var finished = Find(model, id);
            Assert.NotNull(finished);
            Assert.Equal("fresh_fixture", finished.Login);
            Assert.Equal("typed-by-hand", finished.Password);
            Assert.Equal(false, finished.SteamRegistration?.Pending);
            Assert.Equal(false, finished.SteamRegistration?.Verified);
            Assert.Equal("", finished.SteamRegistration?.Password);
            Assert.Equal("original", model.Accounts[0].Password);
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestDifferentLoginTypedIntoAccountStillBlocksFinishing() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var id = Unwrap(model.CreateSteamRegistrationDraft());
            model.CaptureSteamRegistration(id, new SteamRegistrationInput { Login = "fresh_fixture" });
            var account = Find(model, id);
            Assert.NotNull(account);
            account = account with { Login = "other_fixture", Password = "typed-by-hand" };
            model.Update(account);
            _ = Assert.ThrowsAny<Exception>(() => model.FinishSteamRegistration(id));
            Assert.Equal(true, Find(model, id)?.SteamRegistration?.Pending);
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestDraftMergingBoundsAndExactSignupPages()
    {
        var previous = new SteamRegistration { Email = "kept@example.test", Password = "kept password", Login = "fixture", Submitted = true };
        var changed = new SteamRegistrationInput { Password = "  new password  " }.Applying(previous);
        Assert.Equal("  new password  ", changed.Password);
        Assert.Equal(previous.Email, changed.Email);
        Assert.False(changed.Submitted);
        _ = Assert.ThrowsAny<Exception>(() => new SteamRegistrationInput { Password = new string('a', 257) }.Applying(previous));
        _ = Assert.ThrowsAny<Exception>(() => new SteamRegistrationInput { Country = "bad" }.Applying(previous));
        foreach (var page in new[]
        {
            "http://store.steampowered.com/join/", "https://store.steampowered.com:444/join/", "https://store.steampowered.com.evil.test/join/",
            "https://store.steampowered.com/join/createaccount/", "https://steamcommunity.com/join/",
        })
        {
            Assert.False(SteamRegistrationPolicy.IsSignupPage(page));
        }
        Assert.True(SteamRegistrationPolicy.IsSignupPage("https://store.steampowered.com/join/completesignup?creationid=fixture"));
    }
}
