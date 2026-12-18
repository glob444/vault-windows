using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/ArchiveRestoreTests.swift.
public sealed class ArchiveRestoreTests
{
    private static ExportBundle Fixture()
    {
        var raw = """{"account_name":"alice","shared_secret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE=","identity_secret":"AgICAgICAgICAgICAgICAgICAgI=","revocation_code":"R12345","device_id":"android:fixture","Session":{"SteamID":"76561198000000001"},"extra":"keep verbatim"}""";
        return new ExportBundle
        {
            ExportedAt = DateTimeOffset.FromUnixTimeSeconds(100),
            Accounts =
            [
                new ExportedAccount
                {
                    DisplayName = "Alice", Login = "alice", Password = "fixture-password", SteamID = "76561198000000001",
                    Group = "Main", Archived = true,
                    Fields = [new Field { Label = "Wallet code · 2026-09-07", Value = "AAAAA-BBBBB-CCCCC", Kind = FieldKind.Secret }],
                    Notes = "saved notes", MaFileJSON = raw,
                    Attachments =
                    [
                        new ExportedAttachment { Filename = "../../proof.bin", Label = "Proof", Base64 = Convert.ToBase64String([0, 1, 255]) },
                        new ExportedAttachment { Filename = "../../proof.bin", Label = "Second proof", Base64 = Convert.ToBase64String([2, 3]) },
                    ],
                },
            ],
        };
    }

    /// <summary><c>broken.accounts[0].x = ...</c>.</summary>
    private static ExportBundle WithFirstAccount(ExportBundle bundle, Func<ExportedAccount, ExportedAccount> change) =>
        bundle with { Accounts = bundle.Accounts.SetItem(0, change(bundle.Accounts[0])) };

    private static VaultRecoveryError Rejected(ExportBundle bundle) => Assert.Throws<VaultRecoveryError>(() => new ArchiveRestore(bundle));

    [Fact]
    public void TestRoundTripPreservesAllExportedValuesAndUsesSafeAttachmentPaths()
    {
        var bundle = Fixture();
        var data = Exporter.SealArchive(bundle, "archive passphrase", iterations: 1000);
        var restored = ArchiveRestore.Open(data, "archive passphrase");
        var account = restored.Document.Accounts.First;
        Assert.NotNull(account);
        Assert.Equal("alice", account.Login);
        Assert.Equal("fixture-password", account.Password);
        Assert.True(account.Archived);
        Assert.Equal(bundle.Accounts[0].Fields, account.Fields);
        Assert.Equal("saved notes", account.Notes);
        Assert.Equal(bundle.Accounts[0].MaFileJSON, account.GuardSecrets?.MaFileJSON);
        Assert.Equal("R12345", account.GuardSecrets?.RevocationCode);
        Assert.Equal("android:fixture", account.GuardSecrets?.DeviceID);
        Assert.Equal("76561198000000001", account.SteamID);
        Assert.Equal("Main", restored.Document.Groups.First?.Name);
        Assert.Equal(2, restored.Attachments.Count);
        Assert.Equal(2, account.Attachments.Select(attachment => attachment.Id).ToHashSet().Count);
        using var temp = new TempDirectory();
        var directory = temp.File("vault-archive-" + Guid.NewGuid().UuidString());
        var store = new VaultStore(directory);
        using var key = SymmetricKey.Generate();
        restored.Save(store, key);
        restored.Verify(store, key);
        var files = Names(store.AttachmentsDirectory);
        Assert.Equal(account.Attachments.Select(attachment => attachment.Id.UuidString() + ".bin").Order(StringComparer.Ordinal), files);
        var exportedAgain = new Exporter(store, key).Bundle(restored.Document, [account], includeAttachments: true);
        Assert.Equal(bundle.Accounts, exportedAgain.Accounts);
    }

    [Fact]
    public void TestWrongPassphraseTamperingAndUnboundedKDFAreRejected()
    {
        var data = Exporter.SealArchive(Fixture(), "correct", iterations: 1000);
        Assert.Equal(ExportError.WrongPassphrase, Assert.Throws<ExportError>(() => ArchiveRestore.Open(data, "wrong")));
        var broken = (byte[])data.Clone();
        broken[^1] ^= 1;
        Assert.Equal(ExportError.WrongPassphrase, Assert.Throws<ExportError>(() => ArchiveRestore.Open(broken, "correct")));
        foreach (var value in new byte[] { 0, 255 })
        {
            broken = (byte[])data.Clone();
            broken.AsSpan(21, 4).Fill(value);
            Assert.Equal(ExportError.BadArchive, Assert.Throws<ExportError>(() => ArchiveRestore.Open(broken, "correct")));
        }
    }

    [Fact]
    public void TestInvalidBundleVersionsDuplicatesAndAttachmentDataAreRejected()
    {
        var broken = Fixture() with { Version = 2 };
        Assert.Equal(VaultRecoveryError.InvalidArchive("unsupported format or version."), Rejected(broken));
        broken = Fixture() with { Format = "unrelated" };
        Assert.Equal(VaultRecoveryError.InvalidArchive("unsupported format or version."), Rejected(broken));
        broken = Fixture() with { Accounts = [] };
        Assert.Equal(VaultRecoveryError.InvalidArchive("no accounts were exported."), Rejected(broken));
        broken = Fixture();
        broken = broken with { Accounts = broken.Accounts.Add(broken.Accounts[0] with { Login = "ALICE" }) };
        Assert.Equal(VaultRecoveryError.InvalidArchive("duplicate login ALICE."), Rejected(broken));
        broken = WithFirstAccount(Fixture(), account =>
            account with { Attachments = account.Attachments.SetItem(0, account.Attachments[0] with { Base64 = "%%%" }) });
        Assert.Equal(VaultRecoveryError.InvalidArchive("invalid attachment ../../proof.bin."), Rejected(broken));
        broken = WithFirstAccount(Fixture(), account => account with { Fields = account.Fields.Add(account.Fields[0]) });
        Assert.Equal(VaultRecoveryError.InvalidArchive("duplicate fields for alice."), Rejected(broken));
    }

    [Fact]
    public void TestMismatchedAuthenticatorIdentityDoesNotSilentlyImport()
    {
        var broken = WithFirstAccount(Fixture(), account => account with { Login = "bob" });
        Assert.Equal(VaultRecoveryError.InvalidArchive("Steam Guard identity or secrets do not match bob."), Rejected(broken));
        broken = WithFirstAccount(Fixture(), account => account with { SteamID = "76561198000000002" });
        Assert.Equal(VaultRecoveryError.InvalidArchive("Steam Guard identity or secrets do not match alice."), Rejected(broken));
        broken = WithFirstAccount(Fixture(), account => account with { MaFileJSON = "truncated" });
        Assert.Equal(VaultRecoveryError.InvalidArchive("unreadable Steam Guard data for alice."), Rejected(broken));
    }

    [Fact]
    public void TestGroupsArchivedAccountsAndAccountsWithoutGuardAreRestored()
    {
        var bundle = Fixture();
        var other = bundle.Accounts[0] with { Login = "bob", SteamID = null, MaFileJSON = null, Archived = false };
        bundle = bundle with { Accounts = bundle.Accounts.Add(other) };
        var restored = new ArchiveRestore(bundle);
        _ = Assert.Single(restored.Document.Groups);
        Assert.Equal(restored.Document.Accounts[0].GroupID, restored.Document.Accounts[1].GroupID);
        Assert.Null(restored.Document.Accounts[1].GuardSecrets);
        Assert.False(restored.Document.Accounts[1].Archived);
    }
}
