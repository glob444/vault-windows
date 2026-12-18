using System.IO;
using System.Text.Json.Nodes;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// Port of Tests/VaultAppTests/BrowserPasswordManagerTests.swift, test for test. The last test drives the
/// compiled bridge as Chrome on Windows starts it; see the note on it.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class BrowserPasswordManagerTests
{
    private static VaultModel Fixture(TempDirectory root, out SymmetricKey key)
    {
        var a = new Account
        {
            DisplayName = "First", Login = "fixture_first", Password = "fixture-first-password", SteamID = "76561198000000001",
            GuardSecrets = new GuardSecrets { SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "" },
        };
        var b = new Account { DisplayName = "Second", Login = "fixture_second", Password = "fixture-second-password", SteamID = "76561198000000002" };
        return BrowserTestSupport.Model(root, new VaultDocument { Accounts = [a, b] }, out key);
    }

    [Fact]
    public void TestReceiptsReturnPersistedValuesForTheBoundAccountOnlyAndClearOnLock() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var a = model.Accounts[0];
            // No opt-in: autosave is always on.
            a = a with { SteamDetailsOptions = null };
            model.Update(a);
            model.SelectedID = model.Accounts[1].Id;
            const string value = "0123456789ABCDEF0123456789ABCDEF";
            _ = model.CaptureSteamDetail(a.Id, a.SteamID!, "https://steamcommunity.com/dev/apikey", SteamDetail.ApiKey, value);
            var token = model.Browser.CredentialGrants.Issue(a.Id);
            Task<JsonObject> Send(JsonObject request) => BrowserTestSupport.Send(model, token, request);
            var request = new JsonObject { ["action"] = "captureReceipts", ["accountID"] = a.Id.UuidString(), ["accountName"] = a.Login };
            var result = await Send(request);
            Assert.Equal(a.Login, result.Text("accountName"));
            Assert.Equal(a.DisplayName, result.Text("displayName"));
            var receipt = (result["receipts"] as JsonArray)?.FirstOrDefault() as JsonObject;
            Assert.Equal(value, receipt?.Text("value"));
            Assert.Equal("saved", receipt?.Text("outcome"));
            Assert.Null(result["password"]);
            Assert.Null(result["code"]);
            var context = await Send(new JsonObject { ["action"] = "context" });
            Assert.Null(context["receipts"]);
            var wrong = await Send(request.Merging(new JsonObject { ["accountID"] = model.Accounts[1].Id.UuidString() }));
            Assert.Equal(false, wrong.Flag("ok"));
            Assert.Null(wrong["receipts"]);
            model.Lock();
            Assert.True(model.BrowserCaptureReceipts.IsEmpty);
            var locked = await Send(request);
            Assert.Equal(false, locked.Flag("ok"));
            Assert.Null(locked["receipts"]);
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestAutomaticLoginRequiresAOneTimeLaunchForTheBoundAccount() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var a = model.Accounts[0];
            var b = model.Accounts[1];
            model.SelectedID = b.Id;
            var token = model.Browser.CredentialGrants.Issue(a.Id);
            Task<JsonObject> Send(JsonObject request) => BrowserTestSupport.Send(model, token, request);
            var request = new JsonObject
            {
                ["action"] = "autoLogin", ["accountID"] = a.Id.UuidString(), ["accountName"] = a.Login,
                ["pageURL"] = BrowserAction.Login.Url().OriginalString,
            };
            var missing = await Send(request);
            Assert.Equal(false, missing.Flag("ok"));
            var otherLaunch = model.Browser.LaunchGrants.Issue(b.Id, lifetime: 120);
            var wrong = await Send(new JsonObject { ["action"] = "prepareLogin", ["accountID"] = a.Id.UuidString(), ["accountName"] = a.Login, ["launchToken"] = otherLaunch });
            Assert.Equal(false, wrong.Flag("ok"));
            var launch = model.Browser.LaunchGrants.Issue(a.Id, lifetime: 120);
            var preparation = new JsonObject { ["action"] = "prepareLogin", ["accountID"] = a.Id.UuidString(), ["accountName"] = a.Login, ["launchToken"] = launch };
            var prepared = await Send(preparation);
            Assert.Equal(true, prepared.Flag("ok"));
            Assert.Null(prepared["password"]);
            var replayedLaunch = await Send(preparation);
            Assert.Equal(false, replayedLaunch.Flag("ok"));
            request["launchToken"] = prepared["fillToken"]?.DeepClone();
            var filled = await Send(request);
            Assert.Equal(a.Password, filled.Text("password"));
            var repeated = await Send(request);
            Assert.Equal(false, repeated.Flag("ok"));
            Assert.Null(repeated["password"]);
            var revoked = model.Browser.AutomaticFillGrants.Issue(a.Id, lifetime: 120);
            model.Browser.Revoke(a.Id);
            _ = Assert.ThrowsAny<Exception>(() => model.Browser.AutomaticFillGrants.AccountID(revoked));
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestOverlayMetadataIsBoundAndCannotEnableThirdPartyFilling() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var a = model.Accounts[0];
            var token = model.Browser.CredentialGrants.Issue(a.Id);
            Task<JsonObject> Send(JsonObject page, Guid? accountID = null)
            {
                var request = new JsonObject
                {
                    ["action"] = "overlayPoll", ["accountID"] = (accountID ?? a.Id).UuidString(),
                    ["accountName"] = a.Login, ["overlayPage"] = page,
                };
                return BrowserTestSupport.Send(model, token, request);
            }
            var standby = await Send(new JsonObject { ["tabID"] = 1 });
            Assert.Equal(true, standby.Flag("ok"));
            Assert.Null(standby["password"]);
            Assert.Null(standby["code"]);
            Assert.Null(standby["command"]);
            var thirdParty = await Send(new JsonObject { ["tabID"] = 1, ["documentID"] = "doc", ["pageURL"] = "https://next.backpack.tf/", ["screen"] = "login" });
            Assert.Equal(false, thirdParty.Flag("ok"));
            var wrongAccount = await Send(new JsonObject { ["tabID"] = 1 }, accountID: model.Accounts[1].Id);
            Assert.Equal(false, wrongAccount.Flag("ok"));
            model.Lock();
            var locked = await Send(new JsonObject { ["tabID"] = 1 });
            Assert.Equal(false, locked.Flag("ok"));
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    [Fact]
    public void TestRequestsUseBoundAccountAndNeverCurrentSelection() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        try
        {
            var a = model.Accounts[0];
            var b = model.Accounts[1];
            model.SelectedID = b.Id;
            var token = model.Browser.CredentialGrants.Issue(a.Id);
            Task<JsonObject> Send(JsonObject request, string? grant = null) => BrowserTestSupport.Send(model, grant ?? token, request);
            var context = await Send(new JsonObject { ["action"] = "context" });
            Assert.Equal(a.Id.UuidString(), context.Text("accountID"));
            Assert.Null(context["password"]);
            Assert.Null(context["code"]);
            var request = new JsonObject
            {
                ["action"] = "login", ["accountID"] = a.Id.UuidString(), ["accountName"] = a.Login,
                ["pageURL"] = BrowserAction.Login.Url().OriginalString,
            };
            var filled = await Send(request);
            Assert.Equal(a.Password, filled.Text("password"));
            JsonObject[] allChanges =
            [
                new() { ["accountID"] = b.Id.UuidString() }, new() { ["accountName"] = b.Login }, new() { ["pageURL"] = "https://evil.test/login/" },
                new() { ["pageURL"] = "http://steamcommunity.com/login/" }, new() { ["pageURL"] = "https://steamcommunity.com/login/#other" },
                new() { ["observedSteamID"] = b.SteamID! }, new() { ["observedAccountName"] = b.Login }, new() { ["action"] = "guardCode" },
            ];
            foreach (var changes in allChanges)
            {
                var denied = await Send(request.Merging(changes));
                Assert.Equal(false, denied.Flag("ok"));
                Assert.Null(denied["password"]);
                Assert.Null(denied["code"]);
            }
            request["action"] = "guardCode";
            request["observedAccountName"] = a.Login;
            var guardResult = await Send(request);
            // Near a time boundary the app asks for a fresh click, never a stale code.
            if (guardResult.Flag("ok") == true)
            {
                Assert.Equal(5, guardResult.Text("code")?.CharacterCount());
                Assert.Null(guardResult["password"]);
                Assert.Null(guardResult["sharedSecret"]);
            }
            else
            {
                Assert.True(guardResult.Text("error")?.Contains("about to change", StringComparison.Ordinal) == true);
            }
            model.Browser.Revoke(a.Id);
            var revoked = await Send(new JsonObject { ["action"] = "context" });
            Assert.Equal(false, revoked.Flag("ok"));
            var fresh = model.Browser.CredentialGrants.Issue(a.Id);
            model.Lock();
            var locked = await Send(new JsonObject { ["action"] = "context" }, grant: fresh);
            Assert.Equal(false, locked.Flag("ok"));
        }
        finally
        {
            model.Browser.Lock();
        }
    });

    /// <summary>
    /// Swift installs the bridge into a profile folder and starts the copy with the extension origin as its
    /// only argument. Chrome on Windows starts the registered bridge itself, and the bridge finds its
    /// profile from the <c>--user-data-dir</c> of the process that started it. So this test registers the
    /// host under a registry key of its own (never the user's real key) and checks what
    /// <see cref="BrowserNativeInstallation"/> wrote; the answers of the bridge are then asked for through
    /// the same private pipe the bridge uses, because a test process is not a Chrome that names a profile.
    /// The bridge started by a real Chrome is covered by Vault.Core.Tests (BrowsingChromeTests) and by the
    /// manual check list.
    /// </summary>
    [Fact]
    public void TestCompiledHelperConnectsToPrivateAppSocketAndRejectsOtherOrigins() => AppTest.RunAsync(async () =>
    {
        using var root = new TempDirectory();
        using var model = Fixture(root, out var key);
        using var ownedKey = key;
        using var registry = new BrowserTestSupport.RegistryRoot();
        try
        {
            // The bridge of this build, when there is one; any file stands in for it in the registration.
            var source = Path.Combine(AppContext.BaseDirectory, "VaultBrowserBridge.exe");
            if (!File.Exists(source))
            {
                source = Path.Combine(root.Path, "VaultBrowserBridge.exe");
                File.WriteAllBytes(source, [0x4D, 0x5A]);
            }
            var profile = Path.Combine(root.Path, "profile");
            var manifestDirectory = Path.Combine(root.Path, "host");
            var origin = "chrome-extension://" + new string('a', 32);
            var socket = await model.Browser.NativeServer.StartAsync();
            var config = new BrowserNativeConfiguration
            {
                SocketPath = socket, Token = model.Browser.CredentialGrants.Issue(model.Accounts[0].Id), ExtensionOrigin = origin,
            };
            BrowserNativeInstallation.Install(profile, source, config, manifestDirectory, root.Path, registry.Key, BrowserNativeInstallation.RegistryBases);
            var written = VaultJson.Decode<BrowserNativeConfiguration>(File.ReadAllBytes(BrowserNativeInstallation.ConfigurationPath(profile)));
            Assert.Equal(config, written);
            var host = VaultJson.ParseObject(File.ReadAllBytes(BrowserNativeInstallation.ManifestPath(manifestDirectory)))!;
            Assert.Equal(Path.GetFullPath(source), host.Text("path"));
            Assert.Equal(new[] { origin + "/" }, (host["allowed_origins"] as JsonArray)?.Select(node => node!.GetValue<string>()));
            foreach (var name in BrowserNativeInstallation.RegistryBases)
            {
                using var registered = registry.Key.OpenSubKey(name + @"\NativeMessagingHosts\" + BrowserNativeConfiguration.HostName);
                Assert.Equal(BrowserNativeInstallation.ManifestPath(manifestDirectory), registered?.GetValue(null) as string);
            }

            async Task<(string Ok, string AccountName)> Run(string token)
            {
                // What the bridge sends for a request of the extension: the profile's token and the request.
                var request = VaultJson.Serialize(new JsonObject { ["token"] = token, ["request"] = new JsonObject { ["action"] = "context" } });
                byte[] response;
                try
                {
                    response = await Task.Run(() =>
                    {
                        using var pipe = BrowserNativeFrame.Connect(socket);
                        pipe.Write(BrowserNativeFrame.Encode(request));
                        return BrowserNativeFrame.Read(pipe);
                    }).WaitAsync(TimeSpan.FromSeconds(20));
                }
                catch (Exception error) when (error is IOException or AssistError)
                {
                    // Vault's pipe is gone or closed the connection without a word.
                    return ("false", "");
                }
                var answer = VaultJson.ParseObject(response)!;
                return (answer.Flag("ok") == true ? "true" : "false", answer.Text("accountName") ?? "");
            }
            var valid = await Run(config.Token);
            Assert.Equal("true", valid.Ok);
            Assert.Equal(model.Accounts[0].Login, valid.AccountName);
            // Swift starts the bridge for another extension's origin. Here: a token that is not this profile's.
            var invalid = await Run(model.Browser.LaunchGrants.Issue(model.Accounts[0].Id));
            Assert.Equal("false", invalid.Ok);
            model.Browser.Lock();
            var locked = await Run(config.Token);
            Assert.Equal("false", locked.Ok);
        }
        finally
        {
            model.Browser.Lock();
        }
    });
}
