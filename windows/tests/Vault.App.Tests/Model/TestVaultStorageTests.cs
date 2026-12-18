#if DEBUG
using System.IO;
using System.Text;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

// Port of Tests/VaultAppTests/TestVaultStorageTests.swift. No test here reads or writes the Credential
// Manager: every Open is given the fixture's two key functions.
//
// Not one-to-one:
// - testReopeningPreserves… asserts mode 0600 on the document. Windows has no file mode: the document is a
//   plain file whose access list names the current user alone (PORTING.md, "Windows in place of macOS").
// - testDefaultPathsAndKeychainIdentity… reads three entries of the Keychain query dictionary. The identity
//   is a KeychainKey here; "not the data-protection Keychain" has no counterpart in Credential Manager.
[Collection(WpfCollection.Name)]
public sealed class TestVaultStorageTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory temp = new();
        private readonly List<SymmetricKey> handedOut = [];

        /// <summary>As in Swift, a folder that does not exist until the storage creates it.</summary>
        public string Root => Path.Combine(temp.Path, "vault-persistence-test");

        public byte[]? SavedKey { get; set; }

        public int Creates { get; private set; }

        public TestVaultStorage Storage => new(Root);

        // Open owns the keys these two return (TestVaultStorage.Open, remarks): each call makes a new one.
        public SymmetricKey? Load() => SavedKey is { } saved ? new SymmetricKey(saved) : null;

        public SymmetricKey Create()
        {
            Creates++;
            var key = SymmetricKey.Generate(256);
            SavedKey = key.ToArray();
            return key;
        }

        public TestVaultStorage.Opened Open() => Keep(Storage.Open(Load, Create));

        /// <summary>The key of an opened vault is the test's from then on; it is erased with the fixture.</summary>
        public TestVaultStorage.Opened Keep(TestVaultStorage.Opened opened)
        {
            handedOut.Add(opened.Key);
            return opened;
        }

        public void Dispose()
        {
            foreach (var key in handedOut) key.Dispose();
            temp.Dispose();
        }
    }

    private static byte[] Repeating(byte value, int count)
    {
        var bytes = new byte[count];
        Array.Fill(bytes, value);
        return bytes;
    }

    [Fact]
    public void TestReopeningPreservesAccountsDraftsAuthenticatorHistoryAndAttachments()
    {
        using var f = new Fixture();
        var first = f.Open();
        var attachment = new Attachment { Filename = "fixture.txt", Label = "Fixture", ByteCount = 13 };
        var secrets = new GuardSecrets
        {
            SharedSecret = Convert.ToBase64String(Repeating(1, 20)),
            IdentitySecret = Convert.ToBase64String(Repeating(2, 20)),
            RevocationCode = "R12345",
            DeviceID = "android:fixture",
            MaFileJSON = "fixture-maFile",
        };
        var active = new Account
        {
            DisplayName = "Saved fixture",
            Login = "saved_fixture",
            Password = "fixture-password",
            SteamID = "76561198000000001",
            GuardSecrets = secrets,
            Attachments = [attachment],
        };
        active = active with { WebSession = new WebSession { SteamID = "76561198000000001", AccessToken = "fixture-access", RefreshToken = "fixture-refresh" } };
        var pending = new Account { DisplayName = "Pending fixture", Login = "pending_fixture", Password = "pending-password" };
        var setup = new SteamGuardSetupRecord { Stage = SteamGuardSetupRecordStage.Activation, Secrets = secrets };
        pending = pending with { SteamGuardSetup = setup };
        var draft = new Account { DisplayName = "New account", Login = "" };
        var registration = new SteamRegistration { Login = "draft_fixture", Password = "draft-password", Email = "fixture@example.test", Country = "TR" };
        draft = draft with { SteamRegistration = registration };
        var document = new VaultDocument { Accounts = [active, pending, draft] };
        var history = new HistoryDocument
        {
            Entries = [new HistoryEntry { AccountID = active.Id, Kind = HistoryKind.Changed, Summary = "Fixture history", Before = active }],
        };
        f.Storage.Store.Save(document, first.Key);
        f.Storage.Store.SaveHistory(history, first.Key);
        f.Storage.Store.SaveAttachment("fixture bytes"u8, attachment.Id, first.Key);
        var savedDocument = f.Storage.Store.Load(first.Key);
        var savedHistory = f.Storage.Store.LoadHistory(first.Key);
        var encryptedBytes = File.ReadAllBytes(f.Storage.Store.DocumentURL);

        // Construct a new storage object and recover a key from persisted bytes,
        // as a fresh app process would, without relying on the first open's key.
        var reopened = f.Keep(new TestVaultStorage(f.Root).Open(f.Load, f.Create));
        Assert.Equal(1, f.Creates);
        Assert.Equal(savedDocument, reopened.Document);
        Assert.Equal(savedHistory, reopened.History);
        Assert.Equal("fixture bytes"u8.ToArray(), f.Storage.Store.LoadAttachment(attachment.Id, reopened.Key));
        // Opening must not overwrite the saved document
        Assert.Equal(encryptedBytes, File.ReadAllBytes(f.Storage.Store.DocumentURL));
        Assert.Equal(-1, encryptedBytes.AsSpan().IndexOf("fixture-password"u8));
        // Swift: posixPermissions == 0o600.
        Assert.Equal(PathKind.File, PlatformFiles.GetKind(f.Storage.Store.DocumentURL));
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(f.Storage.Store.DocumentURL));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(f.Storage.Store.DocumentURL));
    }

    [Fact]
    public void TestMissingKeyNeverCreatesReplacementForExistingData()
    {
        using var f = new Fixture();
        _ = f.Open();
        var before = File.ReadAllBytes(f.Storage.Store.DocumentURL);
        f.SavedKey = null;
        _ = Assert.ThrowsAny<Exception>(() => f.Open());
        Assert.Equal(1, f.Creates);
        Assert.Equal(before, File.ReadAllBytes(f.Storage.Store.DocumentURL));
    }

    [Fact]
    public void TestWrongKeyAndCorruptDocumentDoNotResetStore()
    {
        using var f = new Fixture();
        _ = f.Open();
        var before = File.ReadAllBytes(f.Storage.Store.DocumentURL);
        var originalKey = f.SavedKey;
        f.SavedKey = Repeating(42, 32);
        _ = Assert.ThrowsAny<Exception>(() => f.Open());
        Assert.Equal(before, File.ReadAllBytes(f.Storage.Store.DocumentURL));
        f.SavedKey = originalKey;
        var broken = Encoding.UTF8.GetBytes("corrupt fixture");
        File.WriteAllBytes(f.Storage.Store.DocumentURL, broken);
        _ = Assert.ThrowsAny<Exception>(() => f.Open());
        Assert.Equal(broken, File.ReadAllBytes(f.Storage.Store.DocumentURL));
        Assert.Equal(1, f.Creates);
    }

    [Fact]
    public void TestMissingDocumentWithSurvivingHistoryDoesNotCreateEmptyVault()
    {
        using var f = new Fixture();
        var opened = f.Open();
        f.Storage.Store.SaveHistory(new HistoryDocument(), opened.Key);
        File.Delete(f.Storage.Store.DocumentURL);
        var before = File.ReadAllBytes(f.Storage.Store.HistoryURL);
        _ = Assert.ThrowsAny<Exception>(() => f.Open());
        Assert.False(f.Storage.Store.Exists);
        Assert.Equal(before, File.ReadAllBytes(f.Storage.Store.HistoryURL));
    }

    [Fact]
    public void TestCorruptHistoryStopsOpeningWithoutReplacingFiles()
    {
        using var f = new Fixture();
        _ = f.Open();
        var before = File.ReadAllBytes(f.Storage.Store.DocumentURL);
        var broken = Encoding.UTF8.GetBytes("corrupt history fixture");
        File.WriteAllBytes(f.Storage.Store.HistoryURL, broken);
        _ = Assert.ThrowsAny<Exception>(() => f.Open());
        Assert.Equal(before, File.ReadAllBytes(f.Storage.Store.DocumentURL));
        Assert.Equal(broken, File.ReadAllBytes(f.Storage.Store.HistoryURL));
    }

    [Fact]
    public void TestKeyMustBeSavedAndReadableBeforeCreatingDocument()
    {
        using var f = new Fixture();
        _ = Assert.ThrowsAny<Exception>(() => f.Storage.Open(() => null, () => SymmetricKey.Generate(256)));
        Assert.False(f.Storage.Store.Exists);
        // Swift: throw CocoaError(.fileReadNoPermission)
        _ = Assert.ThrowsAny<Exception>(() => f.Storage.Open(() => throw new UnauthorizedAccessException(), f.Create));
        Assert.Equal(0, f.Creates);
        Assert.False(f.Storage.Store.Exists);
        f.SavedKey = Repeating(1, 16);
        _ = Assert.ThrowsAny<Exception>(() => f.Open());
        Assert.False(f.Storage.Store.Exists);
    }

    [Fact]
    public void TestDefaultPathsAndKeychainIdentityAreSeparateFromProduction()
    {
        var storage = new TestVaultStorage(TestVaultStorage.DefaultRoot);
        Assert.NotEqual(VaultStore.DefaultLocation().Directory, storage.Store.Directory);
        Assert.False(storage.Root.StartsWith(VaultStore.DefaultLocation().Directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(storage.Root, Path.GetDirectoryName(storage.AccountsDirectory));
        Assert.NotEqual(KeychainKey.DefaultService, TestVaultKeychain.Service);
        Assert.Equal("local.vault.testing", TestVaultKeychain.Identity.Service);
        Assert.Equal("persistent-master-key", TestVaultKeychain.Identity.Account);
        // Windows: the two keys are two different Credential Manager entries.
        Assert.NotEqual(
            KeychainKey.CredentialTarget(KeychainKey.Default.Service, KeychainKey.Default.Account),
            KeychainKey.CredentialTarget(TestVaultKeychain.Identity.Service, TestVaultKeychain.Identity.Account));
    }

    [Fact]
    public void TestFailedOpenModelIsLockedAndCannotMutateSavedData() => AppTest.Run(() =>
    {
        using var f = new Fixture();
        _ = f.Open();
        var before = File.ReadAllBytes(f.Storage.Store.DocumentURL);
        using var model = new VaultModel(f.Storage.Store, key: null, document: null, f.Storage.AccountsDirectory);
        Assert.False(model.Unlocked);
        Assert.Null(model.Key);
        Assert.Null(model.Document);
        Assert.False(model.Add(new Account { DisplayName = "Must not save", Login = "blocked_fixture" }));
        Assert.Equal(before, File.ReadAllBytes(f.Storage.Store.DocumentURL));
    });

    // MARK: Windows only

    /// <summary>Open erases every key it was given except the one it hands out, also when it fails.</summary>
    [Fact]
    public void OpenErasesTheKeysItDoesNotHandOut()
    {
        using var f = new Fixture();
        var given = new List<SymmetricKey>();
        SymmetricKey? Load()
        {
            var key = f.Load();
            if (key is not null) given.Add(key);
            return key;
        }
        SymmetricKey Create()
        {
            var key = f.Create();
            given.Add(key);
            return key;
        }

        // A new vault: the created key and the key read back; the one read back is handed out.
        var opened = f.Keep(f.Storage.Open(Load, Create));
        Assert.Equal(2, given.Count);
        Assert.Same(given[1], opened.Key);
        _ = Assert.Throws<ObjectDisposedException>(() => given[0].Span.Length);
        Assert.Equal(32, opened.Key.Span.Length);

        // A failed open keeps nothing.
        given.Clear();
        File.WriteAllBytes(f.Storage.Store.DocumentURL, [1, 2, 3]);
        _ = Assert.ThrowsAny<Exception>(() => f.Storage.Open(Load, Create));
        var failed = Assert.Single(given);
        _ = Assert.Throws<ObjectDisposedException>(() => failed.Span.Length);

        // A key that was not saved: both keys are erased.
        using var other = new Fixture();
        given.Clear();
        var wrong = SymmetricKey.Generate(256);
        var loads = 0;
        var error = Assert.Throws<TestVaultStorage.StorageError>(() => other.Storage.Open(
            () => loads++ == 0 ? null : wrong,
            () =>
            {
                var key = SymmetricKey.Generate(256);
                given.Add(key);
                return key;
            }));
        Assert.Equal(TestVaultStorage.StorageError.KeyNotSaved, error);
        _ = Assert.Throws<ObjectDisposedException>(() => given[0].Span.Length);
        _ = Assert.Throws<ObjectDisposedException>(() => wrong.Span.Length);
        Assert.False(other.Storage.Store.Exists);
    }

    [Fact]
    public void TheErrorsSayWhatHappenedAndThatFilesWereKept()
    {
        using var f = new Fixture();
        _ = f.Open();
        f.SavedKey = null;
        Assert.Equal(TestVaultStorage.StorageError.MissingKey, Assert.Throws<TestVaultStorage.StorageError>(() => f.Open()));
        f.SavedKey = Repeating(1, 16);
        Assert.Equal(TestVaultStorage.StorageError.InvalidKey, Assert.Throws<TestVaultStorage.StorageError>(() => f.Open()));
        Assert.Equal("Vault Test data exists, but its Windows Credential Manager key is unavailable. Existing files were kept.",
            TestVaultStorage.StorageError.MissingKey.Message);
        Assert.Equal("The Vault Test document is missing, but other saved data exists. Existing files were kept.",
            TestVaultStorage.StorageError.MissingDocument.Message);
        Assert.Equal(new KeychainError(KeychainStatus.DuplicateItem).Message,
            TestVaultStorage.StorageError.Keychain(KeychainStatus.DuplicateItem).Message);
        Assert.NotEqual(TestVaultStorage.StorageError.Keychain(1), TestVaultStorage.StorageError.Keychain(2));
    }

    /// <summary>A Credential Manager in memory: one entry per (service, account), like <see cref="KeychainClient.Live"/>.</summary>
    private sealed class MemoryKeychain
    {
        public Dictionary<(string Service, string Account), byte[]> Items { get; } = [];
        public List<string> Labels { get; } = [];
        public int? Failure { get; set; }

        public KeychainClient Client => new(
            copy: query =>
            {
                if (query.TryGetValue(SecItem.UseDataProtectionKeychain, out var modern) && modern is true) return (KeychainStatus.Unimplemented, null);
                if (Failure is { } failure) return (failure, null);
                var identity = ((string)query[SecItem.AttrService], (string)query[SecItem.AttrAccount]);
                if (!Items.TryGetValue(identity, out var stored)) return (KeychainStatus.ItemNotFound, null);
                return (KeychainStatus.Success, new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [SecItem.AttrService] = identity.Item1,
                    [SecItem.AttrAccount] = identity.Item2,
                    [SecItem.ValueData] = new SymmetricKey(stored),
                });
            },
            add: item =>
            {
                if (Failure is { } failure) return failure;
                var identity = ((string)item[SecItem.AttrService], (string)item[SecItem.AttrAccount]);
                if (Items.ContainsKey(identity)) return KeychainStatus.DuplicateItem;
                Items[identity] = ((SymmetricKey)item[SecItem.ValueData]).ToArray();
                Labels.Add((string)item[SecItem.AttrLabel]);
                return KeychainStatus.Success;
            },
            delete: query =>
            {
                if (query.TryGetValue(SecItem.UseDataProtectionKeychain, out var modern) && modern is true) return KeychainStatus.Unimplemented;
                if (Failure is { } failure) return failure;
                return Items.Remove(((string)query[SecItem.AttrService], (string)query[SecItem.AttrAccount])) ? KeychainStatus.Success : KeychainStatus.ItemNotFound;
            });
    }

    [Fact]
    public void TheTestKeyIsItsOwnEntryAndIsNeverReplaced()
    {
        var keychain = new MemoryKeychain();
        var client = keychain.Client;
        Assert.Null(TestVaultKeychain.Load(client));

        using var created = TestVaultKeychain.Create(client);
        Assert.Equal(256, created.BitCount);
        Assert.Equal([("local.vault.testing", "persistent-master-key")], keychain.Items.Keys);
        Assert.Equal(["Vault Test encryption key"], keychain.Labels);
        using (var loaded = TestVaultKeychain.Load(client))
        {
            Assert.Equal(created, loaded);
        }

        // SecItemAdd: an entry that exists is not replaced.
        var duplicate = Assert.Throws<TestVaultStorage.StorageError>(() => TestVaultKeychain.Create(client));
        Assert.Equal(TestVaultStorage.StorageError.Keychain(KeychainStatus.DuplicateItem), duplicate);
        Assert.Equal(created.ToArray(), keychain.Items[("local.vault.testing", "persistent-master-key")]);

        // A stored value that is not a 256-bit key.
        keychain.Items[("local.vault.testing", "persistent-master-key")] = Repeating(1, 16);
        Assert.Equal(TestVaultStorage.StorageError.InvalidKey, Assert.Throws<TestVaultStorage.StorageError>(() => TestVaultKeychain.Load(client)));

        // A failing store is reported with its status, by Load and by Create.
        keychain.Failure = KeychainStatus.NotAvailable;
        Assert.Equal(TestVaultStorage.StorageError.Keychain(KeychainStatus.NotAvailable),
            Assert.Throws<TestVaultStorage.StorageError>(() => TestVaultKeychain.Load(client)));
        Assert.Equal(TestVaultStorage.StorageError.Keychain(KeychainStatus.NotAvailable),
            Assert.Throws<TestVaultStorage.StorageError>(() => TestVaultKeychain.Create(client)));
    }

    [Fact]
    public void OnlyTheTestAppDeletesTheTestKey()
    {
        var keychain = new MemoryKeychain();
        var client = keychain.Client;
        TestVaultKeychain.Create(client).Dispose();

        _ = Assert.Throws<InvalidOperationException>(() => TestVaultKeychain.Delete(client, isTestApp: false));
        _ = Assert.Single(keychain.Items);

        TestVaultKeychain.Delete(client, isTestApp: true);
        Assert.Empty(keychain.Items);
        // Deleting a key that is not there is not an error (as KeychainKey.Delete).
        TestVaultKeychain.Delete(client, isTestApp: true);

        keychain.Failure = KeychainStatus.NotAvailable;
        Assert.Equal(TestVaultStorage.StorageError.Keychain(KeychainStatus.NotAvailable),
            Assert.Throws<TestVaultStorage.StorageError>(() => TestVaultKeychain.Delete(client, isTestApp: true)));
    }

    /// <summary>The whole path of a first start and a restart, against a Credential Manager in memory.</summary>
    [Fact]
    public void AFirstStartCreatesTheKeyAndARestartFindsTheSameVault()
    {
        using var f = new Fixture();
        var keychain = new MemoryKeychain();
        var client = keychain.Client;

        var first = f.Keep(f.Storage.Open(() => TestVaultKeychain.Load(client), () => TestVaultKeychain.Create(client)));
        f.Storage.Store.Save(new VaultDocument { Accounts = [new Account { DisplayName = "Kept", Login = "kept" }] }, first.Key);

        var second = f.Keep(f.Storage.Open(() => TestVaultKeychain.Load(client), () => TestVaultKeychain.Create(client)));
        Assert.Equal(first.Key, second.Key);
        Assert.Equal(["kept"], second.Document.Accounts.Select(account => account.Login));
        _ = Assert.Single(keychain.Items);
        Assert.Equal(Path.Combine(f.Root, "Store"), f.Storage.Store.Directory);
        Assert.Equal(Path.Combine(f.Root, "Accounts"), f.Storage.AccountsDirectory);
    }
}
#endif
