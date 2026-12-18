using Vault.Core;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/KeychainKeyTests.swift.
public sealed class KeychainKeyTests
{
    /// <summary>Swift's <c>LAContext()</c>: any object that stands for "the user was just asked".</summary>
    private sealed class Context : IUserPresenceContext;

    /// <summary>
    /// Swift keeps the key in a <c>Data</c>, which is copied whenever it is handed on. Here the
    /// value is a <see cref="SymmetricKey"/>; the fake copies it on the way in and on the way out,
    /// as the real store does, so no two parties ever share one key object.
    /// </summary>
    private static Dictionary<string, object> Copied(Dictionary<string, object> item)
    {
        var copy = new Dictionary<string, object>(item, StringComparer.Ordinal);
        if (copy.TryGetValue(SecItem.ValueData, out var value) && value is SymmetricKey key) copy[SecItem.ValueData] = new SymmetricKey(key.Span);
        return copy;
    }

    private sealed class FakeKeychain
    {
        public readonly Dictionary<bool, Dictionary<string, object>> Items = [];
        public readonly List<Dictionary<string, object>> Queries = [];
        public readonly List<Dictionary<string, object>> Additions = [];
        public readonly List<bool> Deletions = [];
        public readonly Dictionary<bool, int> ReadErrors = [];
        public readonly Dictionary<bool, int> AddErrors = [];

        public KeychainClient Client => new(copy: query =>
        {
            Queries.Add(query);
            var dp = (bool)query[SecItem.UseDataProtectionKeychain];
            if (ReadErrors.TryGetValue(dp, out var status)) return (status, null);
            return Items.TryGetValue(dp, out var item) ? (KeychainStatus.Success, Copied(item)) : (KeychainStatus.ItemNotFound, null);
        }, add: item =>
        {
            Additions.Add(item);
            var dp = (bool)item[SecItem.UseDataProtectionKeychain];
            if (AddErrors.TryGetValue(dp, out var status)) return status;
            if (Items.ContainsKey(dp)) return KeychainStatus.DuplicateItem;
            Items[dp] = Copied(item);
            return KeychainStatus.Success;
        }, delete: query =>
        {
            var dp = (bool)query[SecItem.UseDataProtectionKeychain];
            Deletions.Add(dp);
            _ = Items.Remove(dp);
            return KeychainStatus.Success;
        });
    }

    private static Dictionary<string, object> Stored(byte value, int count) =>
        new(StringComparer.Ordinal) { [SecItem.ValueData] = new SymmetricKey(Enumerable.Repeat(value, count).ToArray()) };

    [Fact]
    public void TestProtectedKeyIsFoundOnNextUnlockInSameKeychain()
    {
        var f = new FakeKeychain();
        var context = new Context();
        var created = KeychainKey.Default.Create(context, f.Client);
        var reopened = KeychainKey.Default.Load(context, f.Client);
        Assert.NotNull(reopened);
        Assert.Equal(created.Key, reopened.Value.Key);
        Assert.Equal(KeyProtection.UserPresence, reopened.Value.Protection);
        _ = Assert.Single(f.Additions);
        Assert.True((bool)f.Additions[0][SecItem.UseDataProtectionKeychain]);
        Assert.All(f.Queries, query => Assert.Same(context, query.GetValueOrDefault(SecItem.UseAuthenticationContext)));
    }

    [Fact]
    public void TestLegacyKeyRemainsUsableAndCreateDoesNotDuplicateIt()
    {
        var f = new FakeKeychain();
        var bytes = Enumerable.Repeat((byte)7, 32).ToArray();
        f.Items[false] = Stored(7, 32);
        var result = KeychainKey.Default.Create(null, f.Client);
        using var expected = new SymmetricKey(bytes);
        Assert.Equal(expected, result.Key);
        Assert.Equal(KeyProtection.LoginKeychain, result.Protection);
        Assert.Empty(f.Additions);
    }

    [Fact]
    public void TestMissingEntitlementUsesExplicitLegacyKeychainAndReopens()
    {
        var f = new FakeKeychain();
        f.ReadErrors[true] = KeychainStatus.MissingEntitlement;
        f.AddErrors[true] = KeychainStatus.MissingEntitlement;
        var created = KeychainKey.Default.Create(null, f.Client);
        Assert.Equal(KeyProtection.LoginKeychain, created.Protection);
        Assert.Equal(created.Key, KeychainKey.Default.Load(null, f.Client)?.Key);
        Assert.Equal(new[] { true, false }, f.Additions.Select(item => (bool)item[SecItem.UseDataProtectionKeychain]));
    }

    [Fact]
    public void TestReadErrorsCannotBecomeMissingKeyOrTriggerCreation()
    {
        foreach (var status in new[] { KeychainStatus.UserCanceled, KeychainStatus.AuthFailed, KeychainStatus.InteractionNotAllowed, KeychainStatus.NotAvailable })
        {
            foreach (var dp in new[] { false, true })
            {
                var f = new FakeKeychain();
                f.ReadErrors[dp] = status;
                Assert.Equal(status, Assert.Throws<KeychainError>(() => KeychainKey.Default.Create(null, f.Client)).Status);
                Assert.Empty(f.Additions);
            }
        }
    }

    [Fact]
    public void TestProtectedAddFailureNeverFallsBackToAnotherKey()
    {
        foreach (var status in new[] { KeychainStatus.DuplicateItem, KeychainStatus.UserCanceled, KeychainStatus.AuthFailed, KeychainStatus.InteractionNotAllowed, KeychainStatus.NotAvailable })
        {
            var f = new FakeKeychain();
            f.AddErrors[true] = status;
            Assert.Equal(status, Assert.Throws<KeychainError>(() => KeychainKey.Default.Create(null, f.Client)).Status);
            _ = Assert.Single(f.Additions);
            Assert.False(f.Items.ContainsKey(false));
        }
    }

    [Fact]
    public void TestInvalidKeyIsAnErrorWithoutTryingAnotherStore()
    {
        var f = new FakeKeychain();
        f.Items[false] = Stored(1, 16);
        Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() => KeychainKey.Default.Create(null, f.Client)));
        Assert.Empty(f.Additions);
        _ = Assert.Single(f.Queries);
    }

    [Fact]
    public void TestExplicitDeleteTargetsBothStoresAndOnlyVaultIdentity()
    {
        var f = new FakeKeychain();
        _ = KeychainKey.Default.Create(null, f.Client);
        KeychainKey.Default.Delete(f.Client);
        Assert.Equal(new[] { true, false }, f.Deletions);
        Assert.Empty(f.Items);
        Assert.All(f.Queries.Concat(f.Additions), query =>
        {
            Assert.Equal(KeychainKey.DefaultService, query.GetValueOrDefault(SecItem.AttrService) as string);
            Assert.Equal(KeychainKey.DefaultAccount, query.GetValueOrDefault(SecItem.AttrAccount) as string);
        });
    }

    [Fact]
    public void TestInstanceNamespacesCannotLoadOverwriteOrDeleteEachOthersKeys()
    {
        var items = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        var touched = new List<string>();
        static string Identity(Dictionary<string, object> query) =>
            $"{(string)query[SecItem.AttrService]}/{(string)query[SecItem.AttrAccount]}/{((bool)query[SecItem.UseDataProtectionKeychain] ? "true" : "false")}";
        var client = new KeychainClient(copy: query =>
        {
            var id = Identity(query);
            touched.Add(id);
            return items.TryGetValue(id, out var item) ? (KeychainStatus.Success, Copied(item)) : (KeychainStatus.ItemNotFound, null);
        }, add: query =>
        {
            var id = Identity(query);
            touched.Add(id);
            if (items.ContainsKey(id)) return KeychainStatus.DuplicateItem;
            items[id] = Copied(query);
            return KeychainStatus.Success;
        }, delete: query =>
        {
            var id = Identity(query);
            touched.Add(id);
            return items.Remove(id) ? KeychainStatus.Success : KeychainStatus.ItemNotFound;
        });
        KeychainKey[] identities =
        [
            new(), new(service: "local.cargo", account: "store-key"),
            new(service: "local.cargo", account: "credential-key"),
            new(service: "fixture.other", account: "store-key"),
        ];
        var keys = identities.Select(identity => identity.Create(null, client).Key).ToList();
        for (var a = 0; a < keys.Count; a++)
        {
            for (var b = 0; b < keys.Count; b++)
            {
                if (a != b) Assert.NotEqual(keys[a], keys[b]);
            }
        }
        touched.Clear();
        identities[2].Delete(client);
        Assert.Equal(new[] { "local.cargo/credential-key/true", "local.cargo/credential-key/false" }, touched);
        Assert.Null(identities[2].Load(null, client));
        foreach (var index in new[] { 0, 1, 3 }) Assert.Equal(keys[index], identities[index].Create(null, client).Key);
        Assert.Equal(3, items.Count);
    }

    [Fact]
    public void TestNamespacedFallbackNeverQueriesVaultIdentity()
    {
        var f = new FakeKeychain();
        f.ReadErrors[true] = KeychainStatus.MissingEntitlement;
        f.AddErrors[true] = KeychainStatus.MissingEntitlement;
        var key = new KeychainKey(service: "local.cargo", account: "credential-key");
        var created = key.Create(null, f.Client);
        Assert.Equal(KeyProtection.LoginKeychain, created.Protection);
        Assert.Equal(created.Key, key.Load(null, f.Client)?.Key);
        Assert.All(f.Queries.Concat(f.Additions), query =>
        {
            Assert.Equal("local.cargo", query.GetValueOrDefault(SecItem.AttrService) as string);
            Assert.Equal("credential-key", query.GetValueOrDefault(SecItem.AttrAccount) as string);
        });
    }
}
