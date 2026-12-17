using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>Port of Tests/VaultCoreTests/AccountDiffTests.swift.</summary>
public sealed class AccountDiffTests
{
    [Fact]
    public void TestPasswordAndGuardSummariesDoNotContainSecrets()
    {
        var before = new Account { DisplayName = "Alice", Login = "alice", Password = "old-password" };
        var after = before;
        after = after with { Password = "new-password" };
        Assert.Equal(new[] { "Password" }, AccountDiff.ChangedFields(before, after));
        Assert.Equal("Password changed", AccountDiff.Summary(before, after));
        after = after with { GuardSecrets = new GuardSecrets { SharedSecret = "shared-secret", IdentitySecret = "identity-secret" } };
        var summary = AccountDiff.Summary(before, after);
        Assert.Contains("Steam Guard changed", summary, StringComparison.Ordinal);
        foreach (var value in new[] { before.Password, after.Password, "shared-secret", "identity-secret" })
        {
            Assert.DoesNotContain(value, summary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TestLoginSummaryContainsOldAndNewNames()
    {
        var before = new Account { DisplayName = "Alice", Login = "alice" };
        var after = before with { Login = "newalice" };
        Assert.Equal(new[] { "Login" }, AccountDiff.ChangedFields(before, after));
        Assert.Equal("Login changed from alice to newalice", AccountDiff.Summary(before, after));
    }

    [Fact]
    public void TestDatesAndSessionsDoNotCountAsEdits()
    {
        var before = new Account { DisplayName = "Alice", Login = "alice" };
        var after = before with
        {
            UpdatedAt = SwiftDate.DistantFuture,
            WebSession = new WebSession { SteamID = "1", AccessToken = "access", RefreshToken = "refresh" },
        };
        Assert.Empty(AccountDiff.ChangedFields(before, after));
        Assert.Equal("", AccountDiff.Summary(before, before));
    }

    [Fact]
    public void TestFieldsAreComparedByIDAndSecretKindsStayRedacted()
    {
        var before = new Account
        {
            DisplayName = "Alice", Login = "alice",
            Fields = [new Field { Label = "Email", Value = "a@example.com" }, new Field { Label = "Recovery", Value = "hidden-before", Kind = FieldKind.Secret }],
        };
        var after = before with
        {
            Fields = before.Fields
                .SetItem(0, before.Fields[0] with { Value = "b@example.com" })
                .SetItem(1, before.Fields[1] with { Value = "hidden-after", Kind = FieldKind.Text }),
        };
        var summary = AccountDiff.Summary(before, after);
        Assert.Contains("a@example.com to b@example.com", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-before", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-after", summary, StringComparison.Ordinal);
        after = after with { Fields = after.Fields.SetItem(0, new Field { Label = "Email", Value = "a@example.com" }) };
        Assert.Contains("Field Email removed", AccountDiff.Summary(before, after), StringComparison.Ordinal);
        Assert.Contains("Field Email added", AccountDiff.Summary(before, after), StringComparison.Ordinal);
    }

    [Fact]
    public void TestAccountFlagsNotesAndAttachmentsAreReported()
    {
        var before = new Account
        {
            DisplayName = "Alice", Login = "alice",
            Attachments = [new Attachment { Filename = "a.png", Label = "A", ByteCount = 1 }, new Attachment { Filename = "b.png", Label = "B", ByteCount = 2 }],
        };
        var after = before with { Archived = true, AgentVisible = true, Notes = "private notes" };
        after = after with { Attachments = after.Attachments.RemoveAll(_ => true) };
        Assert.Equal(new[] { "Archived", "Agent visibility", "Notes", "Attachments" }, AccountDiff.ChangedFields(before, after));
        Assert.Contains("2 attachments removed", AccountDiff.Summary(before, after), StringComparison.Ordinal);
        Assert.DoesNotContain("private notes", AccountDiff.Summary(before, after), StringComparison.Ordinal);
    }
}
