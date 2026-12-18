using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Step = Vault.App.SteamGuardSetupService.Step;

namespace Vault.App.Tests.Services;

/// <summary>
/// Port of Tests/VaultAppTests/SteamGuardSetupTests.swift, followed by tests of what is new on Windows. Steam is
/// the fake server of the Swift tests (<see cref="EnrollmentFixture"/>); nothing leaves the PC.
/// <para>
/// Swift polls every 10 ms for at most two seconds (<c>wait(_:for:)</c>); here the dispatcher is pumped until the
/// step is reached, with a longer limit, so a slow PC fails no test.
/// </para>
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class SteamGuardSetupTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Swift's <c>private actor EnrollmentFixture</c>: Steam's authenticator methods, answered from memory.</summary>
    private sealed class EnrollmentFixture
    {
        private readonly Lock gate = new();
        private readonly List<string> methods = [];
        private readonly List<ExceptionDispatchInfo> failures = [];
        private bool rejectActivation;
        private bool needsPhone;
        private bool phoneVerified;
        private (string Method, string Backups)? storageFailure;

        /// <summary>Called with the method's name when a request arrives, before it is answered (not in Swift).</summary>
        public Action<string, string>? Arrived { get; set; }

        public void Configure(bool reject = false, bool phone = false)
        {
            lock (gate) (rejectActivation, needsPhone) = (reject, phone);
        }

        public void FailSavingAfter(string method, string backups)
        {
            lock (gate) storageFailure = (method, backups);
        }

        public int Count(string method)
        {
            lock (gate) return methods.Count(item => item == method);
        }

        public IReadOnlyList<string> Methods
        {
            get { lock (gate) return [.. methods]; }
        }

        /// <summary>An assertion that fails inside the fake ends the request; this makes it end the test as well.</summary>
        public void ThrowIfAny()
        {
            lock (gate)
            {
                if (failures.Count > 0) failures[0].Throw();
            }
        }

        public (byte[] Data, HTTPURLResponse Response) Answer(URLRequest request)
        {
            lock (gate)
            {
                try { return AnswerLocked(request); }
                catch (Xunit.Sdk.XunitException error)
                {
                    failures.Add(ExceptionDispatchInfo.Capture(error));
                    throw;
                }
            }
        }

        private (byte[] Data, HTTPURLResponse Response) AnswerLocked(URLRequest request)
        {
            Assert.True(string.IsNullOrEmpty(request.Url.Query), "Tokens and codes must stay out of URLs");
            Assert.Equal("POST", request.HttpMethod);
            Assert.Equal("api.steampowered.com", request.Url.Host);
            // Swift's path drops a trailing "/"; .NET's keeps it.
            var method = request.Url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
            methods.Add(method);
            var body = Encoding.UTF8.GetString(request.HttpBody ?? []);
            Arrived?.Invoke(method, body);
            JsonObject response;
            switch (method)
            {
                case "AddAuthenticator":
                    if (needsPhone && !phoneVerified) response = new JsonObject { ["status"] = 2 };
                    else
                    {
                        response = new JsonObject
                        {
                            ["status"] = 1, ["account_name"] = "setup_fixture",
                            ["shared_secret"] = Convert.ToBase64String(Enumerable.Repeat((byte)1, 20).ToArray()),
                            ["identity_secret"] = Convert.ToBase64String(Enumerable.Repeat((byte)2, 20).ToArray()),
                            ["revocation_code"] = "R12345",
                            ["server_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["serial_number"] = "123456", ["token_gid"] = "fixture-token",
                        };
                    }
                    break;
                case "FinalizeAddAuthenticator":
                    response = rejectActivation
                        ? new JsonObject { ["status"] = 89, ["success"] = false }
                        : new JsonObject { ["status"] = 1, ["success"] = true };
                    break;
                case "AccountPhoneStatus": response = new JsonObject { ["verified_phone"] = phoneVerified }; break;
                case "SetAccountPhoneNumber": response = new JsonObject { ["confirmation_email_address"] = "fixture@example.test" }; break;
                case "IsAccountWaitingForEmailConfirmation": response = new JsonObject { ["awaiting_email_confirmation"] = false }; break;
                case "SendPhoneVerificationCode": response = new JsonObject(); break;
                case "VerifyAccountPhoneWithCode":
                    phoneVerified = true;
                    response = new JsonObject();
                    break;
                default: throw SteamWebError.BadResponse;
            }
            Assert.Contains("access_token=fixture-access", body, StringComparison.Ordinal);
            if (storageFailure is { } failure && failure.Method == method)
            {
                storageFailure = null;
                Directory.Move(failure.Backups, failure.Backups + ".held");
                File.WriteAllBytes(failure.Backups, "storage failure fixture"u8.ToArray());
            }
            return (VaultJson.Serialize(new JsonObject { ["response"] = response }),
                new HTTPURLResponse(request.Url, 200, new Dictionary<string, string> { ["x-eresult"] = "1" }));
        }
    }

    /// <summary>The Swift tests' <c>fixture(draft:requireBackup:)</c>, with the clean-up of their <c>defer</c> in Dispose.</summary>
    private sealed class SetupFixture : IDisposable
    {
        private readonly TempDirectory root = new();
        private readonly SymmetricKey key;
        private readonly VaultStore store;

        public SetupFixture(bool draft = false, bool requireBackup = false)
        {
            store = new VaultStore(root.Path);
            var account = new Account
            {
                DisplayName = draft ? "New Steam account" : "Setup fixture", Login = draft ? "" : "setup_fixture",
                Password = draft ? "" : "fixture-password",
            };
            if (draft)
            {
                account = account with
                {
                    SteamRegistration = new SteamRegistration
                    {
                        Login = "setup_fixture", Password = "fixture-password", Email = "fixture@example.test", Country = "TR", Submitted = true,
                    },
                };
            }
            var document = new VaultDocument { Accounts = [account] };
            // The model erases its key when it locks; this copy reads the store afterwards, as the Swift tests' own key does.
            var modelKey = SymmetricKey.Generate();
            key = new SymmetricKey(modelKey.Span);
            store.Save(document, modelKey);
            Model = new VaultModel(store, modelKey, document, Path.Combine(root.Path, "inbox"));
            Server = new EnrollmentFixture();
            Model.GuardSetup = new SteamGuardSetupService(Model, makeAuthenticator: _ => Authenticator(Server),
                authenticate: (login, password, _, _) =>
                {
                    Assert.Equal("setup_fixture", login);
                    Assert.Equal("fixture-password", password);
                    return Task.FromResult(Tokens(login));
                }, requiresExternalBackup: requireBackup);
        }

        public string Root => root.Path;

        public VaultModel Model { get; }

        public EnrollmentFixture Server { get; }

        public SteamGuardSetupService Service => Model.GuardSetup;

        /// <summary><c>model.accounts[0]</c>.</summary>
        public Account Account => Model.Accounts[0];

        public Guid Id => Account.Id;

        /// <summary><c>try model.store.load(key: key)</c>: the document as it is in the encrypted file now.</summary>
        public VaultDocument Load() => store.Load(key);

        /// <summary><c>try model.store.load(key: key).accounts[0]</c>.</summary>
        public Account Stored() => Load().Accounts[0];

        public void Save(VaultDocument document) => store.Save(document, key);

        public static SteamAuthenticator Authenticator(EnrollmentFixture server) => new(async (request, _) =>
        {
            // The hop to Swift's actor: the answer never arrives inside the call that asked.
            await Task.Yield();
            return server.Answer(request);
        });

        public static SteamAuth.Tokens Tokens(string login) => new()
        {
            SteamID = "76561198000000001", AccessToken = "fixture-access", RefreshToken = "fixture-refresh", AccountName = login,
        };

        public void Dispose()
        {
            try
            {
                Model.GuardSetup.Close();
                Model.Browser.Lock();
            }
            finally
            {
                try { Model.Dispose(); }
                finally
                {
                    key.Dispose();
                    root.Dispose();
                }
            }
            Server.ThrowIfAny();
        }
    }

    private static void Wait(SteamGuardSetupService service, Step step)
    {
        StaTest.PumpUntil(() => service.CurrentStep == step || service.CurrentStep == Step.Failed, Patience, $"the setup to reach {step}");
        if (service.CurrentStep != step) Assert.Fail(service.Message);
    }

    /// <summary>
    /// Swift's <c>snapshot(_:name:)</c>: writes a picture of the view only when <c>VAULT_SDA_SNAPSHOT_DIR</c> names a
    /// folder. The harness window takes the size of the view and is drawn after the dispatcher has been drained
    /// (Swift sleeps 150 ms and then asks for the fitting size).
    /// </summary>
    private static void Snapshot(Func<FrameworkElement> view, VaultModel model, string name)
    {
        if (Environment.GetEnvironmentVariable("VAULT_SDA_SNAPSHOT_DIR") is not { Length: > 0 } destination) return;
        _ = Directory.CreateDirectory(destination);
        ViewHarness.Run(view, model, host =>
        {
            host.Drain();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(ViewHarness.Picture(host.View, 1)));
            using var stream = File.Create(Path.Combine(destination, name + ".png"));
            encoder.Save(stream);
        }, dark: true);
    }

    [Fact]
    public void TestOneClickPromotesSignupAndDurablySavesSecretsBeforeActivation() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture(draft: true);
        var (model, server) = (fixture.Model, fixture.Server);
        var id = fixture.Id;
        Snapshot(() => new Border { Padding = new Thickness(16), Width = 430, Child = new SteamRegistrationCard { AccountID = id } }, model, "signup-card");
        model.GuardSetup.Start(id);
        Wait(model.GuardSetup, Step.Activation);
        Assert.Equal("setup_fixture", fixture.Account.Login);
        Assert.True(fixture.Account.SteamRegistration?.Verified);
        Assert.Equal("76561198000000001", fixture.Account.SteamID);
        Assert.False(fixture.Account.HasGuard);
        var stored = fixture.Stored();
        Assert.Equal("R12345", stored.SteamGuardSetup?.Secrets?.RevocationCode);
        Snapshot(() => new SteamGuardSetupView(model.GuardSetup, id), model, "activation");
        // Closing a rendered sheet also pauses its service, as closing the real sheet does.
        if (Environment.GetEnvironmentVariable("VAULT_SDA_SNAPSHOT_DIR") is { Length: > 0 })
        {
            model.GuardSetup.Start(id);
            Wait(model.GuardSetup, Step.Activation);
        }
        Assert.NotNull(stored.SteamGuardSetup?.Secrets?.SharedSecretData);
        var finalizedBeforeCode = server.Count("FinalizeAddAuthenticator");
        Assert.Equal(0, finalizedBeforeCode);
        var deviceID = stored.SteamGuardSetup?.DeviceID;
        model.GuardSetup.Close();
        model.GuardSetup.Start(id);
        Wait(model.GuardSetup, Step.Activation);
        var adds = server.Count("AddAuthenticator");
        Assert.True(adds == 1, "Resuming must not create a second authenticator");
        Assert.Equal(deviceID, fixture.Account.SteamGuardSetup?.DeviceID);
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Done);
        Assert.True(fixture.Account.HasGuard);
        Assert.Null(fixture.Account.SteamGuardSetup);
        var raw = fixture.Account.GuardSecrets?.MaFileJSON;
        Assert.NotNull(raw);
        Assert.True(VaultJson.ParseObject(raw)?["fully_enrolled"]?.GetValue<bool>());
        var ma = MaFile.Parse(Encoding.UTF8.GetBytes(raw));
        Assert.Equal("setup_fixture", ma.AccountName);
        Assert.Equal("76561198000000001", ma.SteamID);
        Assert.Equal(deviceID, ma.DeviceID);
        Assert.True(fixture.Stored().HasGuard);
    });

    [Fact]
    public void TestRejectedActivationKeepsPendingMaterialAndLockCancelsThePrompt() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        server.Configure(reject: true);
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Activation);
        model.GuardSetup.Submit("bad-code", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Activation);
        Assert.False(fixture.Account.HasGuard);
        Assert.NotNull(fixture.Account.SteamGuardSetup?.Secrets);
        model.Lock();
        Assert.Null(model.GuardSetupPresentation);
        Assert.False(model.GuardSetup.HasActiveOperation);
        Assert.Empty(model.GuardSetup.RecoveryCode);
        Assert.NotNull(fixture.Stored().SteamGuardSetup?.Secrets);
    });

    [Fact]
    public void TestPhoneRequirementContinuesThroughEmailAndSMSBeforeEnrollment() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        server.Configure(phone: true);
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Phone);
        model.GuardSetup.Submit("+905551234567", country: "TR");
        Wait(model.GuardSetup, Step.PhoneEmail);
        Assert.Equal(SteamGuardSetupRecordStage.PhoneEmail, fixture.Account.SteamGuardSetup?.Stage);
        model.GuardSetup.Submit();
        Wait(model.GuardSetup, Step.PhoneCode);
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Activation);
        var sends = server.Count("SendPhoneVerificationCode");
        Assert.Equal(1, sends);
        Assert.False(fixture.Account.HasGuard);
        Assert.Equal("+905551234567", fixture.Account.Fields.FirstOrDefault(field => field.Label == "Phone number")?.Value);
    });

    [Fact]
    public void TestCredentialEditCancelsSetupAndExistingAuthenticatorIsNeverReplaced() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Activation);
        var changed = fixture.Account with { Password = "changed-password" };
        model.Update(changed);
        Assert.Null(model.GuardSetupPresentation);
        Assert.False(model.GuardSetup.HasActiveOperation);
        var finalizes = server.Count("FinalizeAddAuthenticator");
        Assert.Equal(0, finalizes);
        changed = fixture.Account;
        changed = changed with { GuardSecrets = changed.SteamGuardSetup?.Secrets };
        model.Update(changed);
        model.GuardSetup.Start(changed.Id);
        // Swift sleeps 30 ms here; the setup ends as soon as it has looked at the account.
        StaTest.PumpUntil(() => model.GuardSetup.CurrentStep == Step.Failed, Patience, "the setup to refuse an account that has an authenticator");
        Assert.Equal(Step.Failed, model.GuardSetup.CurrentStep);
        var adds = server.Count("AddAuthenticator");
        Assert.Equal(1, adds);
    });

    [Fact]
    public void TestStorageFailureNeverStartsActivationAndRetriesDoNotRepeatEnrollment() => AppTest.Run(() =>
    {
        foreach (var method in new[] { "AddAuthenticator", "FinalizeAddAuthenticator" })
        {
            using var fixture = new SetupFixture();
            var (model, server) = (fixture.Model, fixture.Server);
            var (id, backups) = (fixture.Id, model.Store.BackupsDirectory);
            server.FailSavingAfter(method, backups);
            model.GuardSetup.Start(id);
            if (method == "FinalizeAddAuthenticator")
            {
                Wait(model.GuardSetup, Step.Activation);
                model.GuardSetup.Submit("123456", revocationCode: "R12345");
            }
            Wait(model.GuardSetup, Step.Failed);
            Assert.False(fixture.Account.HasGuard);
            var finalizes = server.Count("FinalizeAddAuthenticator");
            Assert.Equal(method == "AddAuthenticator" ? 0 : 1, finalizes);
            if (method == "FinalizeAddAuthenticator") Assert.NotNull(fixture.Stored().SteamGuardSetup?.Secrets);
            File.Delete(backups);
            Directory.Move(backups + ".held", backups);
            model.GuardSetup.Start(id);
            Wait(model.GuardSetup, method == "AddAuthenticator" ? Step.Activation : Step.Done);
            var (adds, finalizedAfterRetry) = (server.Count("AddAuthenticator"), server.Count("FinalizeAddAuthenticator"));
            Assert.Equal(1, adds);
            Assert.Equal(finalizes, finalizedAfterRetry);
            if (method == "AddAuthenticator") Assert.NotNull(fixture.Stored().SteamGuardSetup?.Secrets);
            else Assert.True(fixture.Stored().HasGuard);
        }
    });

    [Fact]
    public void TestAcceptedPendingDeviceCodeRecoversAnInterruptedActivation() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        var id = fixture.Id;
        model.GuardSetup.Start(id);
        Wait(model.GuardSetup, Step.Activation);
        model.GuardSetup.Close();
        // Recreate the service, discarding all in-memory state as on app restart.
        var askedSteam = 0;
        model.GuardSetup = new SteamGuardSetupService(model,
            makeAuthenticator: _ => new SteamAuthenticator((_, _) =>
            {
                askedSteam += 1;
                Assert.Fail("Recovery must not enroll or finalize again");
                throw SteamWebError.BadResponse;
            }),
            authenticate: async (login, _, code, cancellation) =>
            {
                var deviceCode = await code(cancellation);
                Assert.Equal(5, deviceCode?.Length);
                return SetupFixture.Tokens(login);
            });
        model.GuardSetup.Start(id);
        Wait(model.GuardSetup, Step.Done);
        var stored = fixture.Stored();
        Assert.True(stored.HasGuard);
        Assert.Null(stored.SteamGuardSetup);
        Assert.Equal("R12345", stored.GuardSecrets?.RevocationCode);
        var adds = server.Count("AddAuthenticator");
        Assert.Equal(1, adds);
        Assert.Equal(0, askedSteam);
    });

    [Fact]
    public void TestRevocationConfirmationIsRequiredBeforeAnyActivationRequest() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Activation);
        Assert.True(model.GuardSetup.RecoverySaveVerified);
        Assert.Equal("R12345", model.GuardSetup.RecoveryCode);
        foreach (var confirmation in new[] { "", "R99999" })
        {
            model.GuardSetup.Submit("123456", revocationCode: confirmation);
            Wait(model.GuardSetup, Step.Activation);
            var refused = server.Count("FinalizeAddAuthenticator");
            Assert.Equal(0, refused);
            Assert.Contains("does not match", model.GuardSetup.Message, StringComparison.Ordinal);
        }
        model.GuardSetup.Submit("123456", revocationCode: " r12345 ");
        Wait(model.GuardSetup, Step.Done);
        var requests = server.Count("FinalizeAddAuthenticator");
        Assert.Equal(1, requests);
    });

    [Fact]
    public void TestActivationReadsSavedSecretsAgainAndRejectsAChangedFile() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Activation);
        var stored = fixture.Load();
        var account = stored.Accounts[0];
        var setup = account.SteamGuardSetup!;
        account = account with { SteamGuardSetup = setup with { Secrets = setup.Secrets! with { RevocationCode = "R99999" } } };
        fixture.Save(stored with { Accounts = stored.Accounts.SetItem(0, account) });
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Failed);
        Assert.Contains("could not verify", model.GuardSetup.Message, StringComparison.Ordinal);
        var requests = server.Count("FinalizeAddAuthenticator");
        Assert.Equal(0, requests);
    });

    [Fact]
    public void TestDisposableSetupRequiresAReadableVerifiedBackupBeforeActivation() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture(requireBackup: true);
        var (model, server) = (fixture.Model, fixture.Server);
        var id = fixture.Id;
        model.GuardSetup.Start(id);
        Wait(model.GuardSetup, Step.Activation);
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Failed);
        Assert.Contains("Save a maFile backup", model.GuardSetup.Message, StringComparison.Ordinal);
        var requests = server.Count("FinalizeAddAuthenticator");
        Assert.Equal(0, requests);
        model.GuardSetup.Start(id);
        Wait(model.GuardSetup, Step.Activation);
        var url = Path.Combine(fixture.Root, "backup.maFile");
        model.GuardSetup.SaveBackup(url);
        Assert.Equal(url, model.GuardSetup.BackupURL);
        var before = MaFile.Parse(File.ReadAllBytes(url));
        Assert.Equal("R12345", before.RevocationCode);
        // Swift asserts mode 0600; on Windows the file's access list names the current user alone.
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(url));
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Done);
        var exported = VaultJson.ParseObject(File.ReadAllBytes(url));
        Assert.NotNull(exported);
        Assert.True(exported["fully_enrolled"]?.GetValue<bool>());
        Assert.Equal("R12345", exported["revocation_code"]?.GetValue<string>());
    });

    [Fact]
    public void TestDeletingTheBackupBeforeActivationPreventsTheRequest() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture(requireBackup: true);
        var (model, server) = (fixture.Model, fixture.Server);
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Activation);
        var url = Path.Combine(fixture.Root, "backup.maFile");
        model.GuardSetup.SaveBackup(url);
        File.Delete(url);
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Failed);
        var requests = server.Count("FinalizeAddAuthenticator");
        Assert.Equal(0, requests);
    });

    // ---- Not in Swift ----

    /// <summary>
    /// The rule the whole service is built on, checked from Steam's side: when a request arrives that changes the
    /// account at Steam, what Vault needs to carry on after a crash is in the encrypted file already.
    /// </summary>
    [Fact]
    public void TestEveryRequestThatChangesTheAccountFindsItsStateSavedFirst() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        server.Configure(phone: true);
        var saved = new List<(string Method, string Body, Account Stored)>();
        // Called on whichever thread the request is on; the service is waiting for the answer and saves nothing meanwhile.
        server.Arrived = (method, body) => saved.Add((method, body, fixture.Stored()));
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Phone);
        model.GuardSetup.Submit("+905551234567", country: "tr");
        Wait(model.GuardSetup, Step.PhoneEmail);
        model.GuardSetup.Submit();
        Wait(model.GuardSetup, Step.PhoneCode);
        model.GuardSetup.Submit("123456");
        Wait(model.GuardSetup, Step.Activation);
        model.GuardSetup.Submit("654321", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Done);

        Assert.Equal<string>(
        [
            "AddAuthenticator", "AccountPhoneStatus", "SetAccountPhoneNumber", "IsAccountWaitingForEmailConfirmation",
            "SendPhoneVerificationCode", "VerifyAccountPhoneWithCode", "AccountPhoneStatus", "AddAuthenticator",
            "FinalizeAddAuthenticator",
        ], server.Methods);
        Account At(int index) => saved[index].Stored;

        // The first request to add: the sign-in and the device this authenticator will name are saved.
        var first = At(0);
        Assert.Equal("76561198000000001", first.SteamID);
        Assert.Equal(("fixture-access", "fixture-refresh"), (first.WebSession?.AccessToken, first.WebSession?.RefreshToken));
        Assert.Equal(SteamGuardSetupRecordStage.Requesting, first.SteamGuardSetup?.Stage);
        Assert.Null(first.SteamGuardSetup?.Secrets);
        var deviceID = first.SteamGuardSetup!.DeviceID;
        Assert.StartsWith("android:", deviceID, StringComparison.Ordinal);
        var device = deviceID["android:".Length..];
        Assert.Contains(device, saved[0].Body, StringComparison.Ordinal);
        // Steam wants a phone number first, and each phone step is saved before the request that follows it.
        Assert.Equal(SteamGuardSetupRecordStage.Phone, At(1).SteamGuardSetup?.Stage);
        Assert.Equal(SteamGuardSetupRecordStage.Phone, At(2).SteamGuardSetup?.Stage);
        var awaitingEmail = At(3).SteamGuardSetup!;
        Assert.Equal((SteamGuardSetupRecordStage.PhoneEmail, "+905551234567", "TR", "fixture@example.test"),
            (awaitingEmail.Stage, awaitingEmail.PhoneNumber, awaitingEmail.Country, awaitingEmail.EmailHint));
        Assert.Equal(SteamGuardSetupRecordStage.PhoneEmail, At(4).SteamGuardSetup?.Stage);
        Assert.Equal(SteamGuardSetupRecordStage.PhoneSMS, At(5).SteamGuardSetup?.Stage);
        // Steam is asked whether it took the code before the number counts as verified: nothing is saved in between.
        Assert.Equal(SteamGuardSetupRecordStage.PhoneSMS, At(6).SteamGuardSetup?.Stage);
        Assert.DoesNotContain(At(6).Fields, field => field.Label == "Phone number");
        // The second request to add: the verified phone number is saved, and the device is the one of the first request.
        var second = At(7);
        Assert.Equal(SteamGuardSetupRecordStage.Requesting, second.SteamGuardSetup?.Stage);
        Assert.Equal(deviceID, second.SteamGuardSetup?.DeviceID);
        Assert.Equal("+905551234567", second.Fields.FirstOrDefault(field => field.Label == "Phone number")?.Value);
        Assert.Contains(device, saved[7].Body, StringComparison.Ordinal);
        // Activation: the secrets Steam issued, with the revocation code, are in the file before Steam is asked to switch them on.
        var pending = At(8);
        Assert.False(pending.HasGuard);
        Assert.Equal(SteamGuardSetupRecordStage.Activation, pending.SteamGuardSetup?.Stage);
        Assert.Equal("R12345", pending.SteamGuardSetup?.Secrets?.RevocationCode);
        Assert.NotNull(pending.SteamGuardSetup?.Secrets?.SharedSecretData);
        Assert.NotNull(pending.SteamGuardSetup?.Secrets?.MaFileJSON);
        Assert.Contains("654321", saved[8].Body, StringComparison.Ordinal);
        // And when the sheet says "done", the active authenticator is in the file.
        var done = fixture.Stored();
        Assert.True(done.HasGuard);
        Assert.Null(done.SteamGuardSetup);
        Assert.Equal(pending.SteamGuardSetup?.Secrets?.SharedSecret, done.GuardSecrets?.SharedSecret);
        Assert.Equal("R12345", done.GuardSecrets?.RevocationCode);
        Assert.NotNull(done.GuardAddedAt);
        Assert.Equal("Steam Guard added for setup_fixture", model.StatusMessage);
        Assert.False(model.GuardSetup.HasActiveOperation);
    });

    [Fact]
    public void TestTheBackupIsWrittenOnlyDuringActivationAndReplacesAnOlderFile() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var service = fixture.Service;
        // A folder of the user's own choice, outside the vault: nothing there is private unless Vault makes it so.
        using var outside = new TempDirectory();
        var url = outside.File("backup.maFile");
        // Nothing to back up before the setup has reached activation.
        _ = Assert.ThrowsAny<OperationCanceledException>(() => service.SaveBackup(url));
        service.Start(fixture.Id);
        _ = Assert.ThrowsAny<OperationCanceledException>(() => service.SaveBackup(url));
        Assert.False(File.Exists(url));
        Wait(service, Step.Activation);

        File.WriteAllText(url, "an older file that others may read");
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(url));
        service.SaveBackup(url);
        Assert.Equal(url, service.BackupURL);
        Assert.Equal(fixture.Account.SteamGuardSetup?.Secrets?.MaFileJSON, File.ReadAllText(url, Encoding.UTF8));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(url));
        // No temporary file is left beside it.
        Assert.Equal<string?>(["backup.maFile"], Directory.EnumerateFileSystemEntries(outside.Path).Select(Path.GetFileName));

        // A place that cannot be written keeps the backup that exists.
        var missing = Path.Combine(outside.Path, "no-such-folder", "backup.maFile");
        _ = Assert.ThrowsAny<Exception>(() => service.SaveBackup(missing));
        Assert.Equal(url, service.BackupURL);

        // Closing the sheet forgets the backup with everything else that was shown; the file stays.
        service.Close();
        Assert.Null(service.BackupURL);
        Assert.Equal("", service.RecoveryCode);
        Assert.False(service.RecoverySaveVerified);
        Assert.True(File.Exists(url));
    });

    [Fact]
    public void TestABackupThatCannotBeRefreshedAfterActivationIsSaidAndNeverFailsTheSetup() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture(requireBackup: true);
        var (model, server) = (fixture.Model, fixture.Server);
        using var outside = new TempDirectory();
        var folder = outside.File("exports");
        _ = Directory.CreateDirectory(folder);
        var url = Path.Combine(folder, "backup.maFile");
        model.GuardSetup.Start(fixture.Id);
        Wait(model.GuardSetup, Step.Activation);
        model.GuardSetup.SaveBackup(url);
        // The folder goes away in the moment Steam activates the authenticator.
        server.Arrived = (method, _) =>
        {
            if (method == "FinalizeAddAuthenticator") Directory.Delete(folder, recursive: true);
        };
        model.GuardSetup.Submit("123456", revocationCode: "R12345");
        Wait(model.GuardSetup, Step.Done);
        Assert.True(fixture.Stored().HasGuard);
        Assert.EndsWith(" The backup could not be updated after activation. Export a fresh maFile before quitting.",
            model.GuardSetup.Message, StringComparison.Ordinal);
        Assert.Null(model.GuardSetup.BackupURL);
        Assert.False(model.GuardSetup.HasActiveOperation);
    });

    [Fact]
    public void TestInputIsTrimmedAndOnlyTakenWhenAsked() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        server.Configure(phone: true);
        var bodies = new List<(string Method, string Body)>();
        server.Arrived = (method, body) => bodies.Add((method, body));
        var service = model.GuardSetup;
        // Nobody asked yet: nothing happens.
        service.Submit("ignored");
        Assert.Equal(Step.Working, service.CurrentStep);
        Assert.Equal("", service.Message);
        service.Start(fixture.Id);
        Assert.Equal("Signing in with the saved account details…", service.Message);
        Assert.Equal(fixture.Id, model.GuardSetupPresentation?.Id);
        Assert.True(service.HasActiveOperation);
        // A second start while one runs changes nothing.
        service.Start(Guid.NewGuid());
        Assert.Equal(fixture.Id, model.GuardSetupPresentation?.Id);
        Wait(service, Step.Phone);
        Assert.Equal("setup_fixture", service.AccountName);
        service.Submit("  +905551234567\n", country: "tr");
        Assert.Equal((Step.Working, "Checking with Steam…"), (service.CurrentStep, service.Message));
        // The answer was taken; a second click before the next question is ignored.
        service.Submit("+000");
        Wait(service, Step.PhoneEmail);
        Assert.Equal("Open Steam’s confirmation link sent to fixture@example.test, then continue.", service.Message);
        var phone = bodies.Single(item => item.Method == "SetAccountPhoneNumber").Body;
        Assert.Contains(Uri.EscapeDataString("+905551234567"), phone, StringComparison.Ordinal);
        Assert.DoesNotContain("%0A", phone, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TR", phone, StringComparison.Ordinal);
        Assert.Equal(("+905551234567", "TR"), (fixture.Account.SteamGuardSetup?.PhoneNumber, fixture.Account.SteamGuardSetup?.Country));
    });

    [Fact]
    public void TestDisposeEndsTheSetupAndKeepsWhatWasSaved() => AppTest.Run(() =>
    {
        using var fixture = new SetupFixture();
        var (model, server) = (fixture.Model, fixture.Server);
        var service = model.GuardSetup;
        service.Start(fixture.Id);
        Wait(service, Step.Activation);
        service.Dispose();
        Assert.False(service.HasActiveOperation);
        Assert.Null(model.GuardSetupPresentation);
        Assert.Equal("", service.RecoveryCode);
        // Nothing is waiting for an answer any more.
        service.Submit("123456", revocationCode: "R12345");
        AppTest.Drain();
        Assert.Equal(0, server.Count("FinalizeAddAuthenticator"));
        Assert.NotNull(fixture.Stored().SteamGuardSetup?.Secrets);
        service.Dispose();
    });
}
