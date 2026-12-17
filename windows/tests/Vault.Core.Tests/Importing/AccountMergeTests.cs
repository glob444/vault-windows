using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>Port of Tests/VaultCoreTests/AccountMergeTests.swift.</summary>
public sealed class AccountMergeTests
{
    [Fact]
    public void TestExistingPasswordIsNotOverwritten()
    {
        var account = new Account { DisplayName = "Alice", Login = "alice", Password = "x" };
        var original = account;
        var imported = new ImportedAccount("alice") { Password = "y" };
        Assert.False(AccountMerge.Fill(ref account, imported));
        Assert.Equal(original, account);
    }

    [Fact]
    public void TestDifferentMaFileCannotBeAddedToExistingGuard()
    {
        var account = new Account { DisplayName = "Alice", Login = "alice", GuardSecrets = new GuardSecrets { SharedSecret = "old", IdentitySecret = "old" } };
        var original = account;
        var imported = new ImportedAccount("alice") { SharedSecret = "new", IdentitySecret = "new", MaFileJSON = "different maFile" };
        Assert.False(AccountMerge.Fill(ref account, imported));
        Assert.Equal(original, account);
    }

    [Fact]
    public void TestPartialFillDoesNotCountAsRetainingAllValues()
    {
        var account = new Account { DisplayName = "Alice", Login = "alice", Password = "x" };
        var imported = new ImportedAccount("alice") { Password = "y" };
        imported = imported.AddField("Phone", "123");
        Assert.True(AccountMerge.Fill(ref account, imported));
        Assert.Equal("x", account.Password);
        Assert.Equal("123", account.Fields.First?.Value);
        Assert.False(AccountMerge.ContainsValues(imported, account));
    }

    // MARK: Windows additions (behaviour of the Swift code, not specific to Windows).

    [Fact]
    public void TestSameGuardMaterialGainsTheRawMaFileAndLoginsMatchIgnoringCase()
    {
        var account = new Account { DisplayName = "Alice", Login = "Alice", GuardSecrets = new GuardSecrets { SharedSecret = "s", IdentitySecret = "i" } };
        var before = account.UpdatedAt;
        var imported = new ImportedAccount("alice") { SharedSecret = "s", IdentitySecret = "i", MaFileJSON = "{}" };
        Assert.True(AccountMerge.Fill(ref account, imported));
        Assert.Equal("{}", account.GuardSecrets?.MaFileJSON);
        Assert.True(account.UpdatedAt >= before);
        Assert.True(AccountMerge.ContainsValues(imported, account));
        Assert.False(AccountMerge.Fill(ref account, imported));
    }

    [Fact]
    public void TestAttachmentsAndFieldsAreNotDuplicated()
    {
        var account = new Account { DisplayName = "Alice", Login = "alice" };
        var attachment = new Attachment { Filename = "a.png", Label = "A", ByteCount = 3 };
        var imported = new ImportedAccount("").AddField("Email", "a@b.c").AddField("email", "other@b.c");
        Assert.Single(imported.Fields);
        Assert.True(AccountMerge.Fill(ref account, imported, [attachment, attachment with { Id = Guid.NewGuid() }]));
        Assert.Single(account.Attachments);
        Assert.Single(account.Fields);
        Assert.False(AccountMerge.Fill(ref account, imported, [attachment with { Id = Guid.NewGuid() }]));
    }

    [Fact]
    public void TestDifferentSteamIDOrLoginIsRefused()
    {
        var account = new Account { DisplayName = "Alice", Login = "alice", SteamID = "76561198000000001" };
        var original = account;
        Assert.False(AccountMerge.Fill(ref account, new ImportedAccount("alice") { SteamID = "76561198000000002", Password = "p" }));
        Assert.False(AccountMerge.Fill(ref account, new ImportedAccount("bob") { Password = "p" }));
        Assert.Equal(original, account);
    }
}
