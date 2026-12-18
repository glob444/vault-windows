using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// <see cref="KeychainKey"/> against the real Windows Credential Manager. Every test uses a random
/// service name of its own and deletes its entries afterwards; none touches <c>local.vault</c>,
/// the name the app uses.
/// </summary>
public sealed class StorageCredentialManagerTests : IDisposable
{
    private readonly List<KeychainKey> identities = [];

    private KeychainKey NewIdentity(string account = KeychainKey.DefaultAccount, string? service = null)
    {
        var identity = new KeychainKey(service ?? "vault-storage-test-" + Guid.NewGuid().ToString("N"), account);
        Assert.NotEqual(KeychainKey.DefaultService, identity.Service);
        identities.Add(identity);
        return identity;
    }

    private static string Target(KeychainKey identity) => KeychainKey.CredentialTarget(identity.Service, identity.Account);

    public void Dispose()
    {
        // Checks by listing the store and fails the test when an entry stays: nothing may be left behind
        // in the user's Credential Manager, and a delete can be lost while other processes use the store.
        foreach (var identity in identities) PlatformTestSupport.RemoveCredential(Target(identity));
    }

    private static Dictionary<string, object> Query(KeychainKey identity, bool dataProtection = false) => new(StringComparer.Ordinal)
    {
        [SecItem.Class] = SecItem.ClassGenericPassword,
        [SecItem.AttrService] = identity.Service,
        [SecItem.AttrAccount] = identity.Account,
        [SecItem.UseDataProtectionKeychain] = dataProtection,
    };

    private static void AssertNothing(int expected, (int Status, Dictionary<string, object>? Item) answer)
    {
        Assert.Equal(expected, answer.Status);
        Assert.Null(answer.Item);
    }

    [Fact]
    public void AKeyIsCreatedFoundAgainAndDeleted()
    {
        var identity = NewIdentity();
        Assert.Null(identity.Load());
        var created = identity.Create();
        using var key = created.Key;
        Assert.Equal(256, key.BitCount);
        // Credential Manager has no entries that the system guards by itself: the app asks for Windows Hello.
        Assert.Equal(KeyProtection.LoginKeychain, created.Protection);

        var loaded = identity.Load();
        Assert.NotNull(loaded);
        using (loaded.Value.Key)
        {
            Assert.Equal(key, loaded.Value.Key);
            Assert.NotSame(key, loaded.Value.Key);
            Assert.Equal(KeyProtection.LoginKeychain, loaded.Value.Protection);
        }
        // Create never makes a second key.
        var again = identity.Create();
        using (again.Key) Assert.Equal(key, again.Key);

        identity.Delete();
        Assert.Null(identity.Load());
        Assert.Null(CredentialStore.Read(Target(identity)));
        identity.Delete(); // nothing there: not an error, as in Swift
    }

    [Fact]
    public void TheEntryIsNamedFromServiceAndAccountAndHoldsOnlyTheKey()
    {
        var identity = NewIdentity(account: "store-key");
        var created = identity.Create();
        using var key = created.Key;
        Assert.Equal(identity.Service + "/store-key", Target(identity));
        using var stored = CredentialStore.Read(Target(identity));
        Assert.NotNull(stored);
        Assert.Equal(32, stored.Secret.Length);
        Assert.True(key.Span.SequenceEqual(stored.Secret));
        Assert.Equal("store-key", stored.UserName);
        Assert.Equal(identity.Service + " / store-key", stored.Comment);
    }

    [Fact]
    public void AnEntryOfTheWrongSizeIsAnErrorAndIsKept()
    {
        foreach (var length in new[] { 1, 16, 31, 33, 64 })
        {
            var identity = NewIdentity();
            var bytes = Enumerable.Range(1, length).Select(i => (byte)i).ToArray();
            CredentialStore.Write(Target(identity), bytes);
            Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() => identity.Load()));
            Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() => identity.Create()));
            using var stored = CredentialStore.Read(Target(identity));
            Assert.Equal(bytes, stored?.Secret);
        }
    }

    [Fact]
    public void TheLiveClientAnswersWithTheStatusesTheSwiftCodeExpects()
    {
        var identity = NewIdentity();
        var client = KeychainClient.Live;
        using var first = SymmetricKey.Generate();
        using var second = SymmetricKey.Generate();

        AssertNothing(KeychainStatus.ItemNotFound, client.Copy(Query(identity)));
        Assert.Equal(KeychainStatus.ItemNotFound, client.Delete(Query(identity)));

        var add = Query(identity);
        add[SecItem.ValueData] = first;
        add[SecItem.AttrLabel] = "label";
        Assert.Equal(KeychainStatus.Success, client.Add(add));
        // A second add never replaces the entry.
        var duplicate = Query(identity);
        duplicate[SecItem.ValueData] = second;
        Assert.Equal(KeychainStatus.DuplicateItem, client.Add(duplicate));

        var (status, item) = client.Copy(Query(identity));
        Assert.Equal(KeychainStatus.Success, status);
        Assert.NotNull(item);
        using (var read = Assert.IsType<SymmetricKey>(item[SecItem.ValueData]))
        {
            Assert.Equal(first, read);
        }
        Assert.Equal(identity.Service, item[SecItem.AttrService]);
        Assert.Equal(identity.Account, item[SecItem.AttrAccount]);
        // No access control on a Credential Manager entry: it reads as a plain item.
        Assert.False(item.ContainsKey(SecItem.AttrAccessControl));

        Assert.Equal(KeychainStatus.Success, client.Delete(Query(identity)));
        Assert.Equal(KeychainStatus.ItemNotFound, client.Delete(Query(identity)));
    }

    [Fact]
    public void TheDataProtectionKeychainDoesNotExistOnWindows()
    {
        var identity = NewIdentity();
        var client = KeychainClient.Live;
        using var key = SymmetricKey.Generate();
        var add = Query(identity, dataProtection: true);
        add[SecItem.ValueData] = key;
        add[SecItem.AttrAccessControl] = KeychainAccessControl.UserPresence;
        Assert.Equal(KeychainStatus.Unimplemented, client.Add(add));
        Assert.Null(CredentialStore.Read(Target(identity)));
        AssertNothing(KeychainStatus.Unimplemented, client.Copy(Query(identity, dataProtection: true)));
        Assert.Equal(KeychainStatus.Unimplemented, client.Delete(Query(identity, dataProtection: true)));

        // An entry that exists is not reachable, nor removable, through that half.
        CredentialStore.Write(Target(identity), key.Span);
        AssertNothing(KeychainStatus.Unimplemented, client.Copy(Query(identity, dataProtection: true)));
        Assert.Equal(KeychainStatus.Unimplemented, client.Delete(Query(identity, dataProtection: true)));
        Assert.NotNull(CredentialStore.Read(Target(identity)));
    }

    [Fact]
    public void AMalformedRequestIsAParameterErrorAndStoresNothing()
    {
        var identity = NewIdentity();
        var client = KeychainClient.Live;
        using var key = SymmetricKey.Generate();

        var noService = Query(identity);
        _ = noService.Remove(SecItem.AttrService);
        var noAccount = Query(identity);
        _ = noAccount.Remove(SecItem.AttrAccount);
        var noClass = Query(identity);
        _ = noClass.Remove(SecItem.Class);
        foreach (var query in new[] { noService, noAccount, noClass })
        {
            AssertNothing(KeychainStatus.Param, client.Copy(query));
            Assert.Equal(KeychainStatus.Param, client.Delete(query));
            var add = new Dictionary<string, object>(query, StringComparer.Ordinal) { [SecItem.ValueData] = key };
            Assert.Equal(KeychainStatus.Param, client.Add(add));
        }
        // The key has to be a SymmetricKey: an array or a string is refused, not stored.
        var asArray = Query(identity);
        asArray[SecItem.ValueData] = new byte[32];
        Assert.Equal(KeychainStatus.Param, client.Add(asArray));
        var missing = Query(identity);
        Assert.Equal(KeychainStatus.Param, client.Add(missing));
        // A key too large for Credential Manager.
        using var huge = new SymmetricKey(new byte[CredentialStore.MaximumSecretLength + 1]);
        var tooLarge = Query(identity);
        tooLarge[SecItem.ValueData] = huge;
        Assert.NotEqual(KeychainStatus.Success, client.Add(tooLarge));
        Assert.Null(CredentialStore.Read(Target(identity)));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseOrByOddCharactersAreDifferentEntries()
    {
        // Windows compares target names without regard to case; the Keychain compares exactly.
        var suffix = Guid.NewGuid().ToString("N");
        KeychainKey[] all =
        [
            NewIdentity(service: "vault-storage-test-" + suffix),
            NewIdentity(service: "Vault-Storage-Test-" + suffix),
            NewIdentity(service: "VAULT-STORAGE-TEST-" + suffix),
            NewIdentity(account: "Master-Key", service: "vault-storage-test-" + suffix),
            NewIdentity(account: "master key / ü * ? 日本", service: "vault-storage-test-" + suffix),
            NewIdentity(account: "b/c", service: "vault-storage-test-" + suffix + "/a"),
            NewIdentity(account: "c", service: "vault-storage-test-" + suffix + "/a/b"),
        ];
        Assert.Equal(all.Length, all.Select(Target).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var keys = all.Select(identity => identity.Create().Key).ToList();
        try
        {
            for (var a = 0; a < keys.Count; a++)
            {
                for (var b = a + 1; b < keys.Count; b++) Assert.NotEqual(keys[a], keys[b]);
            }
            for (var index = 0; index < all.Length; index++)
            {
                var loaded = all[index].Load();
                Assert.NotNull(loaded);
                using (loaded.Value.Key) Assert.Equal(keys[index], loaded.Value.Key);
            }
            // Deleting one leaves the others.
            all[1].Delete();
            Assert.Null(all[1].Load());
            foreach (var index in new[] { 0, 2, 3, 4, 5, 6 })
            {
                var loaded = all[index].Load();
                Assert.NotNull(loaded);
                using (loaded.Value.Key) Assert.Equal(keys[index], loaded.Value.Key);
            }
        }
        finally
        {
            foreach (var key in keys) key.Dispose();
        }
    }

    [Fact]
    public void NamesTooLongOrTooOddToBeShownStillIdentifyTheirOwnEntry()
    {
        // The Keychain takes any service and account. Credential Manager shows the account (512
        // characters at most) and a label (255); the entry's name itself may be much longer.
        var longAccount = NewIdentity(account: new string('k', 511) + "😀" + new string('z', 100));
        var withNul = NewIdentity(account: "master\0key");
        var longService = NewIdentity(service: "vault-storage-test-" + Guid.NewGuid().ToString("N") + new string('s', 400));
        foreach (var identity in new[] { longAccount, withNul, longService })
        {
            using var key = identity.Create().Key;
            var loaded = identity.Load();
            Assert.NotNull(loaded);
            using (loaded.Value.Key) Assert.Equal(key, loaded.Value.Key);
        }
        using (var stored = CredentialStore.Read(Target(longAccount)))
        {
            // Cut before the character that would not fit whole.
            Assert.Equal(new string('k', 511), stored?.UserName);
            Assert.Equal(255, stored?.Comment?.Length);
        }
        using (var stored = CredentialStore.Read(Target(withNul)))
        {
            Assert.Equal("masterkey", stored?.UserName);
            Assert.Equal(withNul.Service + " / masterkey", stored?.Comment);
        }
        using (var stored = CredentialStore.Read(Target(longService)))
        {
            Assert.Equal("master-key", stored?.UserName);
            Assert.Equal((longService.Service + " / master-key")[..255], stored?.Comment);
        }
        // "master\0key" and "masterkey" are different accounts all the same.
        var plain = NewIdentity(account: "masterkey", service: withNul.Service);
        Assert.NotEqual(Target(withNul), Target(plain));
        Assert.Null(plain.Load());
        foreach (var identity in new[] { longAccount, withNul, longService })
        {
            identity.Delete();
            Assert.Null(identity.Load());
        }
    }

    [Fact]
    public void StartupWithTheRealStoreKeepsTheKeyOutOfTheVaultFolder()
    {
        using var folder = new TempDirectory();
        var identity = NewIdentity();
        var store = new VaultStore(folder.File("store"));
        var storage = new VaultStorage(store);

        var first = storage.Open(() => identity.Load(), () => identity.Create());
        Assert.Equal(KeyProtection.LoginKeychain, first.Protection);
        Assert.Equal(256, first.Key.BitCount);
        var id = Guid.NewGuid();
        store.Save(Document("notes"), first.Key);
        store.Save(Document("more notes"), first.Key);
        store.SaveHistory(new HistoryDocument { Entries = [new HistoryEntry { AccountID = id, Kind = HistoryKind.Created, Summary = "Created" }] }, first.Key);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "Someone" }] }, first.Key);
        store.SaveAttachment([1, 2, 3], id, first.Key);
        store.SaveCustomerFile([1, 2, 3], id, first.Key);

        // A second start finds the same key and opens what the first one wrote; it creates nothing.
        var second = storage.Open(() => identity.Load(), () => throw new InvalidOperationException("a second key must not be created"));
        Assert.Equal(first.Key, second.Key);
        Assert.Equal("more notes", second.Document.Accounts[0].Notes);
        _ = Assert.Single(second.History.Entries);

        // The key is in Credential Manager and nowhere under the data folder, in any file of any name.
        var files = Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories);
        Assert.True(files.Length >= 6);
        foreach (var file in files)
        {
            Assert.False(Contains(Read(file), first.Key.Span), file);
            Assert.EndsWith(".bin", file, StringComparison.Ordinal);
        }

        // Without the entry, the vault is not replaced and no new key is made.
        identity.Delete();
        var creates = 0;
        Assert.Equal(VaultStorageError.MissingKey, Assert.Throws<VaultStorageError>(() => storage.Open(() => identity.Load(), () =>
        {
            creates += 1;
            return identity.Create();
        })));
        Assert.Equal(0, creates);
        Assert.Null(CredentialStore.Read(Target(identity)));
        first.Key.Dispose();
        second.Key.Dispose();
    }

    [Fact]
    public void TargetNamesAreTheServiceAndAccountJoinedAndEscaped()
    {
        // Looked at as text only: the app's own entry is never read or written by a test.
        Assert.Equal("local.vault/master-key", KeychainKey.CredentialTarget(KeychainKey.DefaultService, KeychainKey.DefaultAccount));
        Assert.Equal("local.vault", KeychainKey.Default.Service);
        Assert.Equal("master-key", KeychainKey.Default.Account);
        Assert.Equal("local.vault", new KeychainKey().Service);
        Assert.Equal("master-key", new KeychainKey().Account);
        Assert.Equal("local.cargo/store-key", KeychainKey.CredentialTarget("local.cargo", "store-key"));
        Assert.Equal("a_b-c.0189/z", KeychainKey.CredentialTarget("a_b-c.0189", "z"));
        // Upper case, the separator, the escape sign and everything outside ASCII are written as UTF-8 bytes in hex.
        Assert.Equal("%4cocal.%56ault/%4daster", KeychainKey.CredentialTarget("Local.Vault", "Master"));
        Assert.Equal("a%2fb/c", KeychainKey.CredentialTarget("a/b", "c"));
        Assert.Equal("a/b%2fc", KeychainKey.CredentialTarget("a", "b/c"));
        Assert.Equal("100%25/%20", KeychainKey.CredentialTarget("100%", " "));
        Assert.Equal("%c3%a9/%e6%97%a5%f0%9f%98%80", KeychainKey.CredentialTarget("é", "日😀"));
        Assert.Equal("/", KeychainKey.CredentialTarget("", ""));
        Assert.Equal("%00%0a/%7f", KeychainKey.CredentialTarget("\0\n", "\u007f"));
    }

    // ---- The key in memory (with a fake store: nothing here reaches Credential Manager) ----

    private static bool IsErased(SymmetricKey key)
    {
        try
        {
            _ = key.Span.Length;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    [Fact]
    public void AKeyOfTheWrongSizeIsErasedBeforeTheErrorIsReported()
    {
        var bad = new SymmetricKey(Enumerable.Repeat((byte)9, 16).ToArray());
        var client = new KeychainClient(
            copy: _ => (KeychainStatus.Success, new Dictionary<string, object>(StringComparer.Ordinal) { [SecItem.ValueData] = bad }),
            add: _ => KeychainStatus.Success,
            delete: _ => KeychainStatus.Success);
        Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() => new KeychainKey("fixture.service", "fixture").Load(null, client)));
        Assert.True(IsErased(bad));
    }

    [Fact]
    public void AKeyThatCouldNotBeStoredIsErased()
    {
        foreach (var failFallback in new[] { false, true })
        {
            var offered = new List<SymmetricKey>();
            var client = new KeychainClient(
                copy: _ => (KeychainStatus.ItemNotFound, null),
                add: item =>
                {
                    offered.Add((SymmetricKey)item[SecItem.ValueData]);
                    if (!failFallback) return KeychainStatus.AuthFailed;
                    return (bool)item[SecItem.UseDataProtectionKeychain] ? KeychainStatus.Unimplemented : KeychainStatus.NotAvailable;
                },
                delete: _ => KeychainStatus.Success);
            var error = Assert.Throws<KeychainError>(() => new KeychainKey("fixture.service", "fixture").Create(null, client));
            Assert.Equal(failFallback ? KeychainStatus.NotAvailable : KeychainStatus.AuthFailed, error.Status);
            Assert.Equal(failFallback ? 2 : 1, offered.Count);
            Assert.All(offered, key => Assert.True(IsErased(key)));
        }
    }

    [Fact]
    public void TheKeyTravelsAsOneObjectAndIsNeverCopiedIntoAnArrayOrAString()
    {
        var requests = new List<Dictionary<string, object>>();
        Dictionary<string, object>? kept = null;
        var client = new KeychainClient(
            copy: _ => kept is null ? (KeychainStatus.ItemNotFound, null) : (KeychainStatus.Success, kept),
            add: item =>
            {
                requests.Add(item);
                if ((bool)item[SecItem.UseDataProtectionKeychain]) return KeychainStatus.Unimplemented;
                kept = item;
                return KeychainStatus.Success;
            },
            delete: _ => KeychainStatus.Success);
        var identity = new KeychainKey("fixture.service", "fixture");
        var created = identity.Create(null, client);
        using var key = created.Key;
        Assert.Equal(KeyProtection.LoginKeychain, created.Protection);
        Assert.Equal(256, key.BitCount);
        Assert.False(IsErased(key));
        // Both requests carry the very key that is returned; no request holds key material in any other form.
        Assert.Equal(2, requests.Count);
        foreach (var request in requests)
        {
            Assert.Same(key, request[SecItem.ValueData]);
            Assert.DoesNotContain(request.Values, value => value is byte[] or ReadOnlyMemory<byte> or Memory<byte>);
            Assert.Equal("fixture.service / fixture", request[SecItem.AttrLabel]);
            Assert.Equal(SecItem.ClassGenericPassword, request[SecItem.Class]);
        }
        Assert.Same(KeychainAccessControl.UserPresence, requests[0][SecItem.AttrAccessControl]);
        Assert.False(requests[0].ContainsKey(SecItem.AttrAccessible));
        Assert.False(requests[1].ContainsKey(SecItem.AttrAccessControl));
        Assert.Equal(SecItem.AttrAccessibleWhenUnlockedThisDeviceOnly, requests[1][SecItem.AttrAccessible]);
        // Load hands on the store's key object itself.
        var loaded = identity.Load(null, client);
        Assert.NotNull(loaded);
        Assert.Same(key, loaded.Value.Key);
        // And the key never prints.
        Assert.DoesNotContain(Convert.ToHexString(key.Span), key.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheDefaultIdentityIsLabelledAsVaultsMasterKey()
    {
        var labels = new List<object>();
        var client = new KeychainClient(
            copy: _ => (KeychainStatus.ItemNotFound, null),
            add: item =>
            {
                labels.Add(item[SecItem.AttrLabel]);
                return KeychainStatus.Success;
            },
            delete: _ => KeychainStatus.Success);
        using var key = KeychainKey.Default.Create(null, client).Key;
        Assert.Equal(new object[] { "Vault master key" }, labels);
    }

    [Fact]
    public void StatusesKeepApplesNumbersAndWindowsCodesPassThrough()
    {
        Assert.Equal(0, KeychainStatus.Success);
        Assert.Equal(-25300, KeychainStatus.ItemNotFound);
        Assert.Equal(-25299, KeychainStatus.DuplicateItem);
        Assert.Equal(-128, KeychainStatus.UserCanceled);
        Assert.Equal(-25293, KeychainStatus.AuthFailed);
        Assert.Equal(-25308, KeychainStatus.InteractionNotAllowed);
        Assert.Equal(-25291, KeychainStatus.NotAvailable);
        Assert.Equal(-34018, KeychainStatus.MissingEntitlement);
        Assert.Equal(-4, KeychainStatus.Unimplemented);
        Assert.Equal(-50, KeychainStatus.Param);
        foreach (var status in new[] { -25300, -25299, -128, -25293, -25308, -25291, -34018, -4, -50, -1, 5, 1312 })
        {
            var error = new KeychainError(status);
            Assert.Equal(status, error.Status);
            Assert.False(string.IsNullOrWhiteSpace(error.Message));
            Assert.DoesNotContain("keychain", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("Windows Credential Manager error -1", new KeychainError(-1).Message);
        // KeyProtection's raw values (Swift: enum KeyProtection: String).
        Assert.Equal("userPresence", KeyProtection.UserPresence.RawValue());
        Assert.Equal("loginKeychain", KeyProtection.LoginKeychain.RawValue());
        Assert.EndsWith("(Windows Credential Manager, Windows error 5)", new KeychainError(5).Message, StringComparison.Ordinal);
    }
}
