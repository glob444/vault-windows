using System.Text;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/CustomerLedgerTests.swift (both classes of that file).
public sealed class CustomerLedgerTests : IDisposable
{
    private readonly TempDirectory folder = new();
    private readonly string root;
    private readonly SymmetricKey key = SymmetricKey.Generate();

    public CustomerLedgerTests()
    {
        root = folder.File("vault-customers-" + Guid.NewGuid().UuidString());
        _ = Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        key.Dispose();
        folder.Dispose();
    }

    [Fact]
    public void TestMissingFileIsAnEmptyLedger()
    {
        var store = new VaultStore(root);
        Assert.Equal(new CustomerLedger(), store.LoadCustomers(key));
    }

    [Fact]
    public void TestRoundTripKeepsCustomerAndScreenshot()
    {
        var store = new VaultStore(root);
        var shot = new Attachment { Filename = "chat.png", Label = "chat", ByteCount = 4 };
        var customer = new Customer
        {
            Name = "Alice", Steam = "76561198000000001", Discord = "alice#1", Tags = "vip, repeat",
            Fields = [new Field { Label = "Telegram", Value = "@alice" }], Notes = "Pays in USDT",
            Attachments = [shot],
        };
        store.SaveCustomers(new CustomerLedger { Customers = [customer] }, key);
        store.SaveCustomerFile([1, 2, 3, 4], shot.Id, key);

        var loaded = store.LoadCustomers(key);
        _ = Assert.Single(loaded.Customers);
        Assert.Equal("Alice", loaded.Customers[0].Name);
        Assert.Equal("@alice", loaded.Customers[0].Fields.First?.Value);
        Assert.Equal(new[] { shot.Id }, loaded.Customers[0].Attachments.Select(attachment => attachment.Id));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, store.LoadCustomerFile(shot.Id, key));
        // Sealed on disk: the name is not readable in the file.
        var raw = Read(store.CustomersURL);
        Assert.False(Contains(raw, "Alice"u8));
    }

    [Fact]
    public void TestWrongKeyThrowsInsteadOfReturningEmpty()
    {
        var store = new VaultStore(root);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "Bob" }] }, key);
        using var other = SymmetricKey.Generate();
        // Swift asserts only that it throws.
        Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => store.LoadCustomers(other)));
    }

    [Fact]
    public void TestSavesKeepBackups()
    {
        var store = new VaultStore(root);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "One" }] }, key);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "Two" }] }, key);
        var backups = Names(store.BackupsDirectory);
        Assert.Contains(backups, name => name.StartsWith("customers-", StringComparison.Ordinal));
    }

    [Fact]
    public void TestOlderFileWithMissingKeysStillOpens()
    {
        var id = Guid.NewGuid();
        var json = Encoding.UTF8.GetBytes($$"""{"customers":[{"id":"{{id.UuidString()}}","name":"Old"}]}""");
        var ledger = VaultJson.Decode<CustomerLedger>(json);
        Assert.Equal(1, ledger.Version);
        Assert.Equal(id, ledger.Customers.First?.Id);
        Assert.Equal("", ledger.Customers.First?.Notes);
    }

    [Fact]
    public void TestSearchMatchesEverythingTyped()
    {
        var customer = new Customer
        {
            Name = "Zoë", Steam = "765611", Discord = "zz", Tags = "scammer",
            Fields = [new Field { Label = "Email", Value = "z@example.com" }], Notes = "asked for refund",
            Attachments = [new Attachment { Filename = "a.png", Label = "trade offer", ByteCount = 1 }],
        };
        foreach (var query in new[] { "zoe", "765611", "ZZ", "scam", "example.com", "REFUND", "trade offer", "" })
        {
            Assert.True(customer.Matches(query), query);
        }
        Assert.False(customer.Matches("nothing like it"));
    }

    [Fact]
    public void TestSteamProfileLink()
    {
        Assert.Equal("https://steamcommunity.com/profiles/76561198000000001",
            new Customer { Name = "", Steam = " 76561198000000001 " }.SteamProfileURL?.OriginalString);
        Assert.Equal("https://steamcommunity.com/id/alice",
            new Customer { Name = "", Steam = "steamcommunity.com/id/alice" }.SteamProfileURL?.OriginalString);
        Assert.Equal("https://steamcommunity.com/id/bob",
            new Customer { Name = "", Steam = "https://steamcommunity.com/id/bob" }.SteamProfileURL?.OriginalString);
        Assert.Null(new Customer { Name = "", Steam = "alice" }.SteamProfileURL);
        Assert.Null(new Customer { Name = "", Steam = "javascript:alert(1)" }.SteamProfileURL);
    }

    [Fact]
    public void TestDisplayNameAndTags()
    {
        Assert.Equal("Unnamed customer", new Customer { Name = "  " }.DisplayName);
        Assert.Equal(new[] { "vip", "repeat buyer" }, new Customer { Name = "x", Tags = "vip, , repeat buyer " }.TagList);
    }

    // Swift: extension CustomerLedgerTests

    private static List<string> CustomerBackups(VaultStore store) =>
        [.. Names(store.BackupsDirectory).Where(name => name.StartsWith("customers-", StringComparison.Ordinal))];

    [Fact]
    public void TestKeystrokeSavesKeepOneBackupPerTenMinutes()
    {
        var store = new VaultStore(root);
        var start = DateTimeOffset.UtcNow;
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "A" }] }, key, now: start);
        var names = new[] { "Al", "Ali", "Alic", "Alice" };
        for (var i = 0; i < names.Length; i++)
        {
            store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = names[i] }] }, key, now: start.AddSeconds(i));
        }
        // one backup for a burst of typing
        _ = Assert.Single(CustomerBackups(store));
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "Alice B" }] }, key, now: DateTimeOffset.UtcNow.AddSeconds(601));
        // a new backup once ten minutes have passed
        Assert.Equal(2, CustomerBackups(store).Count);
    }

    [Fact]
    public void TestRemovalAlwaysTakesABackup()
    {
        var store = new VaultStore(root);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "A" }] }, key);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "B" }] }, key);
        _ = Assert.Single(CustomerBackups(store));
        store.SaveCustomers(new CustomerLedger(), key, forceBackup: true);
        Assert.Equal(2, CustomerBackups(store).Count);
    }

    // Swift: second extension CustomerLedgerTests

    [Fact]
    public void TestSearchFindsTheCustomerByAnyFormOfTheirSteamID()
    {
        Customer[] saved =
        [
            new() { Name = "A", Steam = "STEAM_0:0:11101" },
            new() { Name = "B", Steam = "https://steamcommunity.com/profiles/76561197960287930" },
            new() { Name = "C", Steam = "22202" },
            new() { Name = "D", Alts = [new AltAccount { Note = "trade bot", Steam = "[U:1:22202]" }] },
            new() { Name = "E", Fields = [new Field { Label = "Trade URL", Value = "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x" }] },
            new() { Name = "F", Notes = "paid for 76561197960287930's keys" },
        ];
        foreach (var query in new[]
                 {
                     "76561197960287930", "STEAM_0:0:11101", "STEAM_1:0:11101", "[U:1:22202]", "22202",
                     "https://steamcommunity.com/profiles/76561197960287930/", "steamcommunity.com/tradeoffer/new/?partner=22202",
                 })
        {
            foreach (var customer in saved) Assert.True(customer.Matches(query), $"{customer.Name} by {query}");
        }
        foreach (var customer in saved) Assert.False(customer.Matches("[U:1:22203]"), customer.Name);
        Assert.True(saved[3].Matches("trade bot"));
    }

    [Fact]
    public void TestEveryWordHasToMatch()
    {
        var customer = new Customer { Name = "John", Steam = "76561197960287930", Tags = "vip, repeat buyer" };
        Assert.True(customer.Matches("john vip"));
        Assert.True(customer.Matches("VIP  john"));
        Assert.True(customer.Matches("john [U:1:22202]"));
        Assert.False(customer.Matches("john scammer"));
        Assert.False(customer.Matches("STEAM_0:0:11101 zzz"));
        Assert.False(customer.Matches("[U:1:22202] scammer"));
    }

    [Fact]
    public void TestSharedSteamAccountLinksBothWays()
    {
        var main = new Customer { Name = "Main", Steam = "76561198000000001", Alts = [new AltAccount { Steam = "STEAM_0:0:11101" }] };
        var alt = new Customer { Name = "Alt", Steam = "https://steamcommunity.com/profiles/76561197960287930" };
        var trader = new Customer { Name = "Trader", Fields = [new Field { Label = "Trade URL", Value = "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x" }] };
        var other = new Customer { Name = "Other", Steam = "76561198000000002" };
        var mentions = new Customer
        {
            Name = "Mentions", Steam = "76561198000000003",
            Fields = [new Field { Label = "Middleman", Value = "76561197960287930" }, new Field { Label = "IP address", Value = "22202" }],
            Notes = "scammed by [U:1:22202]",
        };
        var ledger = new CustomerLedger { Customers = [main, alt, trader, other, mentions] };
        Assert.Equal(new[] { "Alt", "Trader" }, ledger.LinkedCustomers(main.Id).Select(customer => customer.Name));
        Assert.Equal(new[] { "Main", "Trader" }, ledger.LinkedCustomers(alt.Id).Select(customer => customer.Name));
        Assert.Empty(ledger.LinkedCustomers(other.Id));
        // details other than a trade link and the context never link
        Assert.Empty(ledger.LinkedCustomers(mentions.Id));
    }

    [Fact]
    public void TestOlderCustomerWithoutAltsStillOpens()
    {
        var json = Encoding.UTF8.GetBytes($$"""{"customers":[{"id":"{{Guid.NewGuid().UuidString()}}","name":"Old","steam":"STEAM_0:0:11101"}]}""");
        var customer = VaultJson.Decode<CustomerLedger>(json).Customers.First;
        Assert.NotNull(customer);
        Assert.Empty(customer.Alts);
        Assert.Equal(new[] { "64:76561197960287930" }, customer.SteamKeys);
    }

    [Fact]
    public void TestDetailChoicesAreTheOnesInUse()
    {
        Assert.Equal(new[] { "Telegram", "Trade URL", "Wallet address", "IP address" }, Customer.DetailPresets);
    }
}

/// <summary>Public example account: 76561197960287930 = STEAM_0:0:11101 = [U:1:22202].</summary>
public sealed class SteamIdentityTests
{
    private const ulong Id = 76561197960287930;

    [Fact]
    public void TestEveryFormReadsAsTheSameAccount()
    {
        foreach (var text in new[]
                 {
                     "76561197960287930", " https://steamcommunity.com/profiles/76561197960287930/ ",
                     "steamcommunity.com/profiles/76561197960287930/inventory", "STEAM_0:0:11101", "steam_1:0:11101",
                     "[U:1:22202]", "U:1:22202", "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=AbCd1234",
                 })
        {
            Assert.True(SteamIdentity.Id64(text) == Id, text);
        }
        Assert.Equal((ulong?)Id, SteamIdentity.Id64("22202", bareAccountNumber: true));
        // plain digits are an account number only where a Steam ID is expected
        Assert.Null(SteamIdentity.Id64("22202"));
    }

    [Fact]
    public void TestOtherFormsOfTheAccount()
    {
        var found = SteamIdentity.Formats(Id);
        Assert.NotNull(found);
        var formats = found.Value;
        Assert.Equal("STEAM_0:0:11101", formats.Steam2);
        Assert.Equal("[U:1:22202]", formats.Steam3);
        Assert.Equal(22202UL, formats.AccountNumber);
        Assert.Equal((ulong?)Id, SteamIdentity.Id64(formats.Steam2));
        Assert.Equal("STEAM_0:1:11101", SteamIdentity.Formats(76561197960287931)?.Steam2);
    }

    [Fact]
    public void TestThingsThatAreNotSteamIDs()
    {
        foreach (var text in new[]
                 {
                     "", "hello", "12345678901234567", "76561197960265728", "STEAM_0:2:5", "185.220.101.4",
                     "0xab76561197960287930cd", "order 765611979602879301", "99999999999",
                 })
        {
            Assert.True(SteamIdentity.Id64(text, bareAccountNumber: true) is null, text);
        }
    }

    [Fact]
    public void TestCustomLinksAreTheirOwnKey()
    {
        Assert.Equal(new[] { "id:some_trader" }, SteamIdentity.Keys("https://steamcommunity.com/id/Some_Trader/"));
        Assert.Equal(new[] { "id:some_trader" }, SteamIdentity.Keys("steamcommunity.com/id/some_trader"));
        Assert.Equal("https://steamcommunity.com/id/Some_Trader",
            SteamIdentity.ProfileURL("steamcommunity.com/id/Some_Trader")?.OriginalString);
        Assert.Equal("https://steamcommunity.com/profiles/76561197960287930",
            SteamIdentity.ProfileURL("STEAM_0:0:11101")?.OriginalString);
        Assert.Equal("https://steamcommunity.com/profiles/76561197960287930",
            SteamIdentity.ProfileURL("https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x")?.OriginalString);
    }
}
