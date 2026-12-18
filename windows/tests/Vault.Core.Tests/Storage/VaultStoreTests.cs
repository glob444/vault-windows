using System.Globalization;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/VaultStoreTests.swift.
public sealed class VaultStoreTests : IDisposable
{
    private readonly TempDirectory folder = new();
    private readonly string dir;
    private readonly VaultStore store;
    private readonly SymmetricKey key = SymmetricKey.Generate();

    public VaultStoreTests()
    {
        // As in Swift, the store's folder does not exist until the first save.
        dir = folder.File("vault-test-" + Guid.NewGuid().UuidString());
        store = new VaultStore(dir);
    }

    public void Dispose()
    {
        key.Dispose();
        folder.Dispose();
    }

    private static VaultDocument SampleDocument()
    {
        var doc = new VaultDocument();
        var ma = MaFile.Parse("""{"account_name":"sample","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","Session":{"SteamID":76561198000000001}}"""u8);
        var acct = new Account(ma, "{}", doc.Groups[0].Id) with
        {
            DisplayName = "Harbor 01",
            Password = "not-a-real-password",
            Fields = [new Field { Label = "Phone number", Value = "+31 6 1234 4410" }],
            Notes = "sample",
        };
        return doc with { Accounts = [acct] };
    }

    private static VaultDocument WithNotes(VaultDocument document, string notes) =>
        document with { Accounts = document.Accounts.SetItem(0, document.Accounts[0] with { Notes = notes }) };

    [Fact]
    public void TestRoundTrip()
    {
        Assert.False(store.Exists);
        var doc = SampleDocument();
        store.Save(doc, key);
        Assert.True(store.Exists);
        var loaded = store.Load(key);
        _ = Assert.Single(loaded.Accounts);
        Assert.Equal("sample", loaded.Accounts[0].Login);
        Assert.Equal("Harbor 01", loaded.Accounts[0].DisplayName);
        Assert.Equal("76561198000000001", loaded.Accounts[0].SteamID);
        Assert.Equal("AAECAwQFBgcICQoLDA0ODxAREhM=", loaded.Accounts[0].GuardSecrets?.SharedSecret);
        Assert.Equal(new[] { "Runners", "Main", "Holding" }, loaded.Groups.Select(group => group.Name));
    }

    [Fact]
    public void TestPlaintextNeverTouchesDisk()
    {
        store.Save(SampleDocument(), key);
        var raw = Read(store.DocumentURL);
        Assert.Equal("VLT"u8.ToArray(), raw[..3]);
        foreach (var needle in new[] { "sample", "AAECAwQFBgcI", "not-a-real-password", "+31 6" })
        {
            Assert.False(Contains(raw, System.Text.Encoding.UTF8.GetBytes(needle)), $"found plaintext {needle}");
        }
        // Swift: posixPermissions == 0o600.
        Assert.True(IsPrivate(store.DocumentURL));
    }

    [Fact]
    public void TestWrongKeyAndTamperingAreRejected()
    {
        store.Save(SampleDocument(), key);
        using var other = SymmetricKey.Generate();
        Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => store.Load(other)));
        var raw = Read(store.DocumentURL);
        raw[^20] ^= 0xFF;
        Write(store.DocumentURL, raw);
        Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => store.Load(key)));
    }

    [Fact]
    public void TestBadInputs()
    {
        Assert.Equal(VaultStoreError.TooShort, Assert.Throws<VaultStoreError>(() => VaultStore.Open("VLT"u8, key)));
        Assert.Equal(VaultStoreError.BadMagic, Assert.Throws<VaultStoreError>(() => VaultStore.Open(Enumerable.Repeat((byte)0x41, 64).ToArray(), key)));
        byte[] v2 = [.. "VLT"u8, 2, .. new byte[40]];
        Assert.Equal(VaultStoreError.UnsupportedVersion(2), Assert.Throws<VaultStoreError>(() => VaultStore.Open(v2, key)));
    }

    [Fact]
    public void TestAttachments()
    {
        var id = Guid.NewGuid();
        var payload = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        store.SaveAttachment(payload, id, key);
        Assert.Equal(payload, store.LoadAttachment(id, key));
        store.DeleteAttachment(id);
        Assert.Throws<FileNotFoundException>(() => store.LoadAttachment(id, key));
    }

    private List<string> BackupFiles() =>
        [.. Directory.EnumerateFileSystemEntries(store.BackupsDirectory)
            .Where(url => Path.GetFileName(url).StartsWith("vault-", StringComparison.Ordinal) && Path.GetExtension(url) == ".bin")
            .OrderBy(url => Path.GetFileName(url), StringComparer.Ordinal)];

    private VaultDocument DecodeBackup(string url) =>
        VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(url), key), JsonDateStrategy.Iso8601);

    [Fact]
    public void TestSecondSaveBacksUpFirstDocumentEncryptedWithPrivatePermissions()
    {
        var document = WithNotes(SampleDocument(), "first version");
        store.Save(document, key);
        Assert.False(Path.Exists(store.BackupsDirectory));
        var firstBytes = Read(store.DocumentURL);
        document = WithNotes(document, "second version");
        store.Save(document, key);
        var backups = BackupFiles();
        var backup = Assert.Single(backups);
        Assert.Equal(firstBytes, Read(backup));
        Assert.Equal("first version", DecodeBackup(backup).Accounts[0].Notes);
        Assert.Equal("second version", store.Load(key).Accounts[0].Notes);
        using var other = SymmetricKey.Generate();
        Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => VaultStore.Open(Read(backup), other)));
        // Swift: 0o600 on the backup, 0o700 on the backups folder.
        Assert.True(IsPrivate(backup));
        Assert.True(IsPrivate(store.BackupsDirectory));
    }

    [Fact]
    public void TestRapidSavesKeepTenNewestBackupsWithoutNameCollisions()
    {
        var document = SampleDocument();
        for (var version = 0; version < 12; version++)
        {
            document = WithNotes(document, version.ToString(CultureInfo.InvariantCulture));
            store.Save(document, key);
        }
        var backups = BackupFiles();
        Assert.Equal(10, backups.Count);
        Assert.Equal(Enumerable.Range(1, 10).Select(n => n.ToString(CultureInfo.InvariantCulture)), backups.Select(backup => DecodeBackup(backup).Accounts[0].Notes));
        Assert.Equal("11", store.Load(key).Accounts[0].Notes);
        foreach (var backup in backups) Assert.True(IsPrivate(backup));
    }

    [Fact]
    public void TestBackupFailureDoesNotReplaceCurrentVault()
    {
        var document = SampleDocument();
        store.Save(document, key);
        var original = Read(store.DocumentURL);
        Write(store.BackupsDirectory, "blocked"u8);
        document = document with { Accounts = document.Accounts.SetItem(0, document.Accounts[0] with { Password = "new password" }) };
        Assert.ThrowsAny<IOException>(() => store.Save(document, key));
        Assert.Equal(original, Read(store.DocumentURL));
    }

    [Fact]
    public void TestBackupRotationLeavesUnrelatedFilesAlone()
    {
        Directory.CreateDirectory(store.BackupsDirectory);
        var other = Path.Combine(store.BackupsDirectory, "vault-manual.bin");
        Write(other, "manual backup"u8);
        for (var i = 0; i < 12; i++) store.Save(SampleDocument(), key);
        Assert.Equal("manual backup"u8.ToArray(), Read(other));
    }

    [Fact]
    public void TestInitials()
    {
        Assert.Equal("H1", new Account { DisplayName = "Harbor 01", Login = "x" }.Initials);
        Assert.Equal("MA", new Account { DisplayName = "Main", Login = "x" }.Initials);
        Assert.Equal("IA", new Account { DisplayName = "Intake A", Login = "x" }.Initials);
        Assert.Equal("S7", new Account { DisplayName = "Spare 07", Login = "x" }.Initials);
    }
}
