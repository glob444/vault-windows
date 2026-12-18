using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// Port of Tests/VaultAppTests/CargoGrantServiceTests.swift. The logins are the fakes of the Swift tests; no
/// helper process is started, and the handoff folders are temporary ones.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class CargoGrantServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The Swift tests' <c>fixture()</c>: a saved vault with one account that can be granted, and a pairing.</summary>
    private sealed class CargoFixture : IDisposable
    {
        private readonly TempDirectory root = new();

        public CargoFixture()
        {
            var steamID = "76561198000000000";
            Account = new Account
            {
                DisplayName = "Fixture", Login = "fixture", Password = "fixture-password", SteamID = steamID,
                GuardSecrets = new GuardSecrets
                {
                    SharedSecret = Convert.ToBase64String(Enumerable.Repeat((byte)1, 20).ToArray()),
                    IdentitySecret = Convert.ToBase64String(Enumerable.Repeat((byte)2, 20).ToArray()),
                    DeviceID = "android:fixture",
                },
                Notes = "preserve",
                WebSession = new WebSession { SteamID = steamID, AccessToken = "OLD-ACCESS", RefreshToken = "OLD-REFRESH" },
            };
            var recipient = CargoCryptoKit.AgreementPublicKey(RandomNumberGenerator.GetBytes(32));
            Pairing = new CargoPairing
            {
                SigningPrivateKey = CargoHandoff.NewSigningPrivateKey(), CargoPublicKey = new ValueBytes(recipient),
                CargoFingerprint = CargoPublicKey.FingerprintOf(recipient),
            };
            var document = new VaultDocument { Accounts = [Account], CargoPairing = Pairing };
            var store = new VaultStore(Path.Combine(root.Path, "store"));
            var key = SymmetricKey.Generate();
            store.Save(document, key);
            Model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"));
            Handoff = new CargoHandoff(Path.Combine(root.Path, "handoff"));
        }

        public string Root => root.Path;
        public VaultModel Model { get; }
        public CargoHandoff Handoff { get; }
        public Account Account { get; }
        public CargoPairing Pairing { get; }
        public string SteamID => Account.SteamID!;

        public void Dispose()
        {
            try { Model.Dispose(); }
            finally { root.Dispose(); }
        }
    }

    private static CargoGrantTokens Tokens()
    {
        static byte[] Token(string[] audiences)
        {
            var json = VaultJson.Serialize(new System.Text.Json.Nodes.JsonObject
            {
                ["sub"] = "76561198000000000",
                ["aud"] = new System.Text.Json.Nodes.JsonArray([.. audiences.Select(audience => (System.Text.Json.Nodes.JsonNode?)audience)]),
                ["iat"] = 1600000000,
                ["exp"] = 4102444800,
            });
            var body = Convert.ToBase64String(json).Replace("+", "-", StringComparison.Ordinal).Replace("/", "_", StringComparison.Ordinal)
                .Replace("=", "", StringComparison.Ordinal);
            return Encoding.UTF8.GetBytes($"e30.{body}.SYNTHETIC");
        }
        return new CargoGrantTokens(Token(["client", "web"]), Token(["mobile", "web"]));
    }

    private static CargoGrantService.Login Login(Func<CargoGrantTokens> tokens) => (_, _, _, _) => Task.FromResult(tokens());

    private static SealedCargoGrant Seal(CargoGrantTokens tokens, Account account, CargoPairing pairing) =>
        tokens.WithBytes((client, web) => CargoHandoff.Seal(account, client, web, pairing, route: null));

    private static void Finish(CargoGrantService service)
    {
        StaTest.PumpUntil(() => !service.HasActiveJobs, Patience, "the Cargo grant to finish");
        Assert.False(service.HasActiveJobs);
    }

    [Fact]
    public void TestGrantRevokePreserveNotebookAndMobileSessionAndStaleEditorsCannotUndoMetadata() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        using var service = new CargoGrantService(model, handoff, () => [], Login(Tokens));
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.Grant(account.Id);
        Finish(service);
        Assert.True(handoff.Exists(fixture.SteamID));
        var current = model.Accounts[0];
        Assert.NotNull(current.CargoGrant);
        Assert.Null(current.CargoGrant?.RevokedAt);
        current = current with { CargoGrant = null };
        Assert.Equal(account, current);
        var stale = account with { Notes = "new note" };
        model.Update(stale);
        Assert.NotNull(model.Accounts[0].CargoGrant);
        Assert.Equal(account.WebSession, model.Accounts[0].WebSession);
        service.Revoke([account.Id]);
        Assert.False(handoff.Exists(fixture.SteamID));
        Assert.NotNull(model.Accounts[0].CargoGrant?.RevokedAt);
        Assert.Equal("new note", model.Accounts[0].Notes);
        Assert.Contains(model.History!.Entries, entry => entry.Summary == "Granted to Cargo");
        Assert.Contains(model.History!.Entries, entry => entry.Summary == "Revoked from Cargo");
    });

    [Fact]
    public void TestArchivedAccountIsNeverGranted() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        using var service = new CargoGrantService(model, handoff, () => [], Login(Tokens));
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        model.SetArchived(account.Id, true);
        service.Grant(account.Id);
        Finish(service);
        Assert.False(handoff.Exists(fixture.SteamID));
        Assert.Null(model.Accounts[0].CargoGrant);
    });

    [Fact]
    public void TestRegrantDeletesOldFileBeforeLoginAndFailedReplacementStaysRevoked() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        using var tokens = Tokens();
        var sealedGrant = Seal(tokens, account, fixture.Pairing);
        handoff.Write(sealedGrant);
        Assert.True(model.SaveCargoGrant(sealedGrant.Metadata, account.Id));
        var logins = 0;
        using var service = new CargoGrantService(model, handoff, () => [], (_, _, _, _) =>
        {
            logins += 1;
            Assert.False(handoff.Exists(fixture.SteamID));
            throw CargoHandoffError.InvalidToken;
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.Grant(account.Id);
        Finish(service);
        Assert.Equal(1, logins);
        Assert.False(handoff.Exists(fixture.SteamID));
        Assert.NotNull(model.Accounts[0].CargoGrant?.RevokedAt);
        Assert.Equal(account.WebSession, model.Accounts[0].WebSession);
    });

    [Fact]
    public void TestLockDuringLoginCannotPublishLateGrant() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        TaskCompletionSource<CargoGrantTokens>? continuation = null;
        using var service = new CargoGrantService(model, handoff, () => [], (_, _, _, _) =>
        {
            continuation = new TaskCompletionSource<CargoGrantTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
            return continuation.Task;
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.Grant(account.Id);
        StaTest.PumpUntil(() => continuation is not null, Patience, "the login to start");
        service.Lock();
        model.Lock();
        using var late = Tokens();
        continuation!.SetResult(late);
        StaTest.PumpUntil(() => !service.HasActiveJobs, Patience, "the cancelled grant to end");
        Assert.False(handoff.Exists(fixture.SteamID));
        Assert.False(service.HasActiveJobs);
    });

    [Fact]
    public void TestRevokeDuringLoginPreventsOverlappingReplacementAndLatePublication() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        TaskCompletionSource<CargoGrantTokens>? continuation = null;
        var loginCount = 0;
        using var service = new CargoGrantService(model, handoff, () => [], (_, _, _, _) =>
        {
            loginCount += 1;
            continuation = new TaskCompletionSource<CargoGrantTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
            return continuation.Task;
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.Grant(account.Id);
        StaTest.PumpUntil(() => continuation is not null, Patience, "the login to start");
        service.Revoke([account.Id]);
        service.Grant(account.Id);
        Assert.True(service.HasActiveJobs);
        Assert.Equal(1, loginCount);
        var tokens = Tokens();
        Assert.Equal("CargoGrantTokens(<redacted>)", tokens.ToString());
        // Swift: Mirror(reflecting: tokens).children.count == 0. Nothing of the tokens can be read from outside.
        Assert.Empty(typeof(CargoGrantTokens).GetProperties(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(CargoGrantTokens).GetFields(BindingFlags.Public | BindingFlags.Instance));
        continuation!.SetResult(tokens);
        Finish(service);
        Assert.Equal(1, loginCount);
        Assert.False(handoff.Exists(fixture.SteamID));
        Assert.Null(model.Accounts[0].CargoGrant);
        tokens.WithBytes((client, web) =>
        {
            Assert.Empty(client);
            Assert.Empty(web);
            return true;
        });
    });

    [Fact]
    public void TestWebsiteGuardWaitsForDifferentCodeAndCancellationStopsWaiting() => AppTest.RunAsync(async () =>
    {
        var secret = Convert.ToBase64String(Enumerable.Repeat((byte)4, 20).ToArray());
        var previous = SteamGuard.Code(secret, 1000);
        Assert.NotNull(previous);
        long time = 1000;
        List<long> waits = [];
        var next = await CargoGrantService.FreshWebsiteGuardCodeAsync(secret, excluding: previous, now: () => time, wait: (seconds, _) =>
        {
            waits.Add(seconds);
            time += seconds;
            return Task.CompletedTask;
        });
        Assert.NotNull(next);
        Assert.NotEqual(previous, next);
        Assert.Equal([21L], waits);
        var cancelled = await CargoGrantService.FreshWebsiteGuardCodeAsync(secret, excluding: previous, now: () => 1000,
            wait: (_, _) => throw new OperationCanceledException());
        Assert.Null(cancelled);
    });

    [Fact]
    public void TestWebsiteFailureNeverDisplaysServerText() => AppTest.Run(() =>
    {
        foreach (var error in new[]
        {
            SteamWebError.Eresult(88, "CANARY-SECRET-SERVER-TEXT"), SteamWebError.Steam("CANARY-SECRET-SERVER-TEXT"),
            SteamWebError.NeedsEmailCode("CANARY-SECRET-SERVER-TEXT"),
        })
        {
            var failure = new CargoWebsiteLoginFailure(error);
            Assert.StartsWith("Steam client login succeeded.", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("CANARY", failure.Message, StringComparison.Ordinal);
        }
        Assert.Contains("Steam error 88", new CargoWebsiteLoginFailure(SteamWebError.Eresult(88, null)).Message, StringComparison.Ordinal);
    });

    [Fact]
    public void TestPinRequiresConfirmationAndMissingFileIsReported() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        var candidate = new CargoPublicKey(CargoPublicKeyRole.Recipient, CargoCryptoKit.AgreementPublicKey(RandomNumberGenerator.GetBytes(32)));
        var other = new CargoPublicKey(CargoPublicKeyRole.Recipient, CargoCryptoKit.AgreementPublicKey(RandomNumberGenerator.GetBytes(32)));
        var published = candidate.Encoded();
        using var service = new CargoGrantService(model, handoff, () => published, (_, _, _, _) =>
        {
            Assert.Fail("No login while pinning");
            return Task.FromResult(Tokens());
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        var before = model.Document!.CargoPairing;
        service.PreparePin();
        published = other.Encoded();
        Assert.Equal(before, model.Document!.CargoPairing);
        service.ConfirmPin();
        Assert.Equal(candidate.PublicKey, model.Document?.CargoPairing?.CargoPublicKey);
        Assert.Equal(candidate.Fingerprint, model.Document?.CargoPairing?.CargoFingerprint);
        Assert.True(model.SaveCargoGrant(new CargoGrant
        {
            GrantID = Guid.NewGuid(), GrantedAt = DateTimeOffset.UtcNow, TokenExpiresAt = SwiftDate.DistantFuture,
        }, account.Id));
        service.Reconcile();
        Assert.Equal("Grant file missing; grant again.", service.Messages.Get(account.Id));
    });

    [Fact]
    public void TestTargetSelectionStagesExactFingerprintAndConfirmationRoutesGrantAndRevocation() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, normal, account, pairing) = (fixture.Model, fixture.Handoff, fixture.Account, fixture.Pairing);
        var testing = new CargoHandoff(Path.Combine(fixture.Root, "test-handoff"));
        using var tokens = Tokens();
        var old = Seal(tokens, account, pairing);
        normal.Write(old);
        Assert.True(model.SaveCargoGrant(old.Metadata, account.Id));
        var normalKey = new CargoPublicKey(CargoPublicKeyRole.Recipient, pairing.CargoPublicKey!.AsSpan());
        var testKey = new CargoPublicKey(CargoPublicKeyRole.Recipient, CargoCryptoKit.AgreementPublicKey(RandomNumberGenerator.GetBytes(32)));
        List<CargoDestination> reads = [];
        var logins = 0;
        using var service = new CargoGrantService(model, allowsTestDestination: true,
            handoffs: destination => destination == CargoDestination.Cargo ? normal : testing,
            readRecipient: target =>
            {
                reads.Add(target);
                return (target == CargoDestination.Cargo ? normalKey : testKey).Encoded();
            },
            login: (_, _, _, _) =>
            {
                logins += 1;
                Assert.False(normal.Exists(fixture.SteamID));
                Assert.False(testing.Exists(fixture.SteamID));
                Assert.NotNull(model.Accounts[0].CargoGrant?.RevokedAt);
                return Task.FromResult(Tokens());
            });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.SelectDestination(CargoDestination.CargoTest);
        service.PreparePin();
        Assert.Equal([CargoDestination.CargoTest], reads);
        Assert.Equal(CargoDestination.CargoTest, service.CandidateDestination);
        Assert.Equal(testKey.Fingerprint, service.Candidate?.Fingerprint);
        Assert.Equal(pairing, model.Document?.CargoPairing);
        Assert.True(normal.Exists(fixture.SteamID));
        Assert.False(Directory.Exists(testing.Directory));
        service.ConfirmPin();
        Assert.Equal(CargoDestination.CargoTest, model.Document?.CargoPairing?.Destination);
        Assert.Equal(testKey.Fingerprint, model.Document?.CargoPairing?.CargoFingerprint);
        Assert.True(File.Exists(testing.SigningPublicURL));
        // Pairing does not transfer or revoke any existing account grant.
        Assert.True(normal.Exists(fixture.SteamID));
        Assert.Equal(0, logins);
        service.Reconcile();
        Assert.Null(service.Messages.Get(account.Id));
        service.Grant(account.Id);
        Finish(service);
        Assert.Equal(1, logins);
        Assert.DoesNotContain("Couldn’t", service.Messages.Get(account.Id) ?? "", StringComparison.Ordinal);
        Assert.False(normal.Exists(fixture.SteamID));
        Assert.True(testing.Exists(fixture.SteamID));
        Assert.Equal(CargoDestination.CargoTest, model.Accounts[0].CargoGrant?.Destination);
        Assert.Equal(account.WebSession, model.Accounts[0].WebSession);
        // Changing the current pin must not redirect revoke away from the grant.
        service.SelectDestination(CargoDestination.Cargo);
        service.PreparePin();
        service.ConfirmPin();
        Assert.Equal(CargoDestination.Cargo, model.Document?.CargoPairing?.Destination);
        service.Revoke([account.Id]);
        Assert.False(testing.Exists(fixture.SteamID));
        Assert.NotNull(model.Accounts[0].CargoGrant?.RevokedAt);
        Assert.Equal(CargoDestination.CargoTest, model.Accounts[0].CargoGrant?.Destination);
    });

    [Fact]
    public void TestCrossTargetFailedRegrantRemovesBothFilesBeforeLoginAndKeepsOldDestinationRevoked() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, normal, account, pairing) = (fixture.Model, fixture.Handoff, fixture.Account, fixture.Pairing);
        var testing = new CargoHandoff(Path.Combine(fixture.Root, "test-handoff"));
        using var tokens = Tokens();
        var old = Seal(tokens, account, pairing);
        normal.Write(old);
        Assert.True(model.SaveCargoGrant(old.Metadata, account.Id));
        var target = pairing with { Destination = CargoDestination.CargoTest };
        var stale = Seal(tokens, account, target);
        testing.Write(stale);
        Assert.True(model.SaveCargoPairing(target));
        var logins = 0;
        using var service = new CargoGrantService(model, allowsTestDestination: true,
            handoffs: destination => destination == CargoDestination.Cargo ? normal : testing, readRecipient: _ => [],
            login: (_, _, _, _) =>
            {
                logins += 1;
                Assert.False(normal.Exists(fixture.SteamID));
                Assert.False(testing.Exists(fixture.SteamID));
                throw CargoHandoffError.InvalidToken;
            });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.Grant(account.Id);
        Finish(service);
        Assert.Equal(1, logins);
        Assert.False(normal.Exists(fixture.SteamID));
        Assert.False(testing.Exists(fixture.SteamID));
        Assert.Equal(CargoDestination.Cargo, model.Accounts[0].CargoGrant?.Destination);
        Assert.NotNull(model.Accounts[0].CargoGrant?.RevokedAt);
    });

    [Fact]
    public void TestNormalAppRejectsTestTargetAndChangingStagedTargetClearsCandidate() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, normal, pairing) = (fixture.Model, fixture.Handoff, fixture.Pairing);
        var reads = 0;
        var key = new CargoPublicKey(CargoPublicKeyRole.Recipient, pairing.CargoPublicKey!.AsSpan());
        using var service = new CargoGrantService(model, allowsTestDestination: false,
            handoffs: _ => normal,
            readRecipient: _ =>
            {
                reads += 1;
                return key.Encoded();
            },
            login: (_, _, _, _) =>
            {
                Assert.Fail("No login while pinning");
                return Task.FromResult(Tokens());
            });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.SelectDestination(CargoDestination.CargoTest);
        Assert.Equal(CargoDestination.Cargo, service.SelectedDestination);
        Assert.Equal(0, reads);
        service.PreparePin();
        Assert.NotNull(service.Candidate);
        service.SelectDestination(CargoDestination.Cargo);
        Assert.Null(service.Candidate);
        Assert.Null(service.CandidateDestination);
        service.ConfirmPin();
        Assert.Equal(pairing, model.Document?.CargoPairing);
    });

    // Additions: what the Swift tests leave to the type system or do not reach.

    [Fact]
    public void TestSigningKeyIsCreatedOncePublishedAndLockForgetsWhatWasShown() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var account = TestVault.Account("Fresh");
        var document = new VaultDocument { Accounts = [account] };
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var key = SymmetricKey.Generate();
        store.Save(document, key);
        using var model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"));
        var handoff = new CargoHandoff(Path.Combine(root.Path, "handoff"));
        using var service = new CargoGrantService(model, handoff, () => throw new FileNotFoundException(), (_, _, _, _) =>
        {
            Assert.Fail("No login here");
            return Task.FromResult(Tokens());
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        Assert.Null(service.SignerFingerprint);
        service.PreparePin();
        Assert.Equal(CargoHandoffError.PairingRequired.Message, service.Message);

        service.CreateSigningKey();
        Assert.Null(service.Message);
        var pairing = model.Document?.CargoPairing;
        Assert.NotNull(pairing);
        Assert.Equal(32, pairing.SigningPrivateKey.Count);
        Assert.Equal(CargoHandoff.SigningPublicKey(pairing).Fingerprint, service.SignerFingerprint);
        Assert.True(File.Exists(handoff.SigningPublicURL));
        Assert.Equal(pairing, store.Load(model.Key!).CargoPairing);
        service.CreateSigningKey();
        Assert.Equal(pairing, model.Document?.CargoPairing);

        // The recipient's key cannot be read: one sentence, and nothing is staged.
        service.PreparePin();
        Assert.Equal("Couldn’t read Cargo’s public key. Create its pairing key in Access first.", service.Message);
        Assert.Null(service.Candidate);

        // No pinned recipient yet: a grant is refused before anything is touched.
        service.Grant(account.Id);
        Assert.False(service.HasActiveJobs);
        Assert.Equal(CargoHandoffError.PairingRequired.Message, service.Messages.Get(account.Id));

        service.Lock();
        Assert.True(service.Messages.IsEmpty);
        Assert.Null(service.Message);
        Assert.Null(service.SignerFingerprint);
        Assert.Null(service.PinnedFingerprint);
    });

    [Fact]
    public void TestCredentialChangeDuringLoginDiscardsTheGrantAndAnUnrelatedEditDoesNot() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        TaskCompletionSource<CargoGrantTokens>? continuation = null;
        CancellationToken seen = default;
        using var service = new CargoGrantService(model, handoff, () => [], (_, _, _, cancellation) =>
        {
            seen = cancellation;
            continuation = new TaskCompletionSource<CargoGrantTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
            return continuation.Task;
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        service.Grant(account.Id);
        Assert.True(service.Busy.Contains(account.Id));
        Assert.Equal("Signing in for Cargo…", service.Messages.Get(account.Id));
        StaTest.PumpUntil(() => continuation is not null, Patience, "the login to start");

        // Notes are not credentials: the login goes on.
        service.AccountChanged(account, account with { Notes = "edited" });
        Assert.False(seen.IsCancellationRequested);
        // A new password is: the login is cancelled, and the account stays busy until it has ended.
        service.AccountChanged(account, account with { Password = "another-password" });
        Assert.True(seen.IsCancellationRequested);
        Assert.True(service.HasActiveJobs);
        Assert.True(service.Busy.Contains(account.Id));

        using var late = Tokens();
        continuation!.SetResult(late);
        Finish(service);
        Assert.False(service.Busy.Contains(account.Id));
        Assert.False(handoff.Exists(fixture.SteamID));
        Assert.Null(model.Accounts[0].CargoGrant);
        late.WithBytes((client, web) =>
        {
            Assert.Empty(client);
            Assert.Empty(web);
            return true;
        });
    });

    [Fact]
    public void TestAnAccountWithoutTheNeededDetailsOrWithoutARouteIsRefusedBeforeAnyLogin() => AppTest.Run(() =>
    {
        using var fixture = new CargoFixture();
        var (model, handoff, account) = (fixture.Model, fixture.Handoff, fixture.Account);
        var logins = 0;
        using var service = new CargoGrantService(model, handoff, () => [], (_, _, _, _) =>
        {
            logins += 1;
            return Task.FromResult(Tokens());
        });
        model.Cargo = service; // As in the app: the model reaches this service, never the real handoff folder.
        model.Update(account with { GuardSecrets = account.GuardSecrets! with { DeviceID = "" } });
        service.Grant(account.Id);
        Assert.False(service.HasActiveJobs);
        Assert.Equal(CargoHandoffError.InvalidAccount.Message, service.Messages.Get(account.Id));
        Assert.Equal(0, logins);
        Assert.False(Directory.Exists(handoff.Directory));
    });

    [Fact]
    public void TestTokensAreErasedInPlace() => AppTest.Run(() =>
    {
        byte[] client = [1, 2, 3], web = [4, 5];
        var tokens = new CargoGrantTokens(client, web);
        Assert.Equal(5, tokens.WithBytes((a, b) => a.Length + b.Length));
        tokens.Dispose();
        Assert.Equal(new byte[3], client);
        Assert.Equal(new byte[2], web);
        Assert.Equal(0, tokens.WithBytes((a, b) => a.Length + b.Length));
        tokens.Zeroize();
    });
}
