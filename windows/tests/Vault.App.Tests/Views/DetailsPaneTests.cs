using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.AccountScreens;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class DetailsPaneTests
{
    private const double Width = 560;

    private static HistoryEntry DeletedEntry(Account account, string summary = "Deleted from Trading") => new()
    {
        AccountID = account.Id,
        Kind = HistoryKind.Deleted,
        At = new DateTimeOffset(2026, 11, 2, 14, 5, 0, TimeSpan.Zero),
        Summary = summary,
        Before = account,
    };

    private static TestVault DeletedVault(Account deleted, params Account[] live)
    {
        var vault = new TestVault(new VaultDocument { Accounts = [.. live] }, history: new HistoryDocument { Entries = [DeletedEntry(deleted)] },
            authenticate: _ => Task.FromResult(true));
        vault.Model.ShowList(new VaultModel.ListFilter.Deleted());
        vault.Model.SelectedID = deleted.Id;
        return vault;
    }

    [Fact]
    public void LockedShowsUnlockPlaceholder() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        ViewHarness.RunInLightAndDark(() => new DetailsPane(), vault.Model, host =>
        {
            Assert.Equal(["Unlock to see details"], Texts(host.View));
            _ = host.SavePng(Pictures, "details-locked");
        }, width: Width, height: 320);
    });

    [Fact]
    public void NoSelectionShowsSelectPlaceholder() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        vault.Model.SelectedID = null;
        ViewHarness.RunInLightAndDark(() => new DetailsPane(), vault.Model, host =>
        {
            Assert.Equal(["Select an account"], Texts(host.View));
            _ = host.SavePng(Pictures, "details-no-selection");
        }, width: Width, height: 320);
    });

    [Fact]
    public void SelectedAccountShowsTheDetailsAndKeepsThemAcrossSelections() => AppTest.Run(() =>
    {
        var first = FullAccount();
        var second = TestVault.Account("Second account", "second_login");
        using var vault = VaultShowing(first, second);
        ViewHarness.Run(() => new DetailsPane(), vault.Model, host =>
        {
            var details = Assert.Single(host.All<AccountDetailsView>());
            Assert.Equal(first.Id, details.Account?.Id);
            vault.Model.SelectedID = second.Id;
            host.Drain();
            Assert.Same(details, Assert.Single(host.All<AccountDetailsView>()));
            Assert.Equal(second.Id, details.Account?.Id);
            vault.Model.SelectedID = null;
            host.Drain();
            Assert.Empty(host.All<AccountDetailsView>());
            Assert.Equal(["Select an account"], Texts(host.View));
        }, width: Width, height: 900);
    });

    [Fact]
    public void ArchivedAccountIsReadOnlyWithRestoreAndDelete() => AppTest.Run(() =>
    {
        var account = FullAccount() with { Archived = true };
        using var vault = VaultShowing(account);
        vault.Model.ShowList(new VaultModel.ListFilter.Archived());
        vault.Model.SelectedID = account.Id;
        ViewHarness.RunInLightAndDark(() => new DetailsPane(), vault.Model, host =>
        {
            Assert.Single(host.All<ArchivedAccountDetails>());
            Assert.Equal("main_trader", host.Find<TextBox>("LoginText").Text);
            Assert.Equal("2 details · 1 attachment · Steam Guard saved", host.Find<TextBlock>("SavedText").Text);
            Assert.Contains("Archived accounts are read-only. Restore to use codes, sign-in and tools again.", Texts(host.View));
            // The header shows the Archived tag instead of the toolbar.
            Assert.True(host.Find<FrameworkElement>("ArchivedTag").IsVisible);
            Assert.False(host.Find<FrameworkElement>("Toolbar").IsVisible);
            Assert.Equal("Main trading account", host.Find<TextBlock>("NameText").Text);
            _ = host.SavePng(Pictures, "details-archived");
        }, width: Width, height: 420);
    });

    [Fact]
    public void ArchivedRestoreAndDelete() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Banned one", "banned_one") with { Archived = true };
        var other = TestVault.Account("Other");
        using var vault = VaultShowing(account, other);
        vault.Model.ShowList(new VaultModel.ListFilter.Archived());
        vault.Model.SelectedID = account.Id;
        ViewHarness.Run(() => new DetailsPane(), vault.Model, host =>
        {
            Assert.Equal("banned_one", host.Find<TextBox>("LoginText").Text);
            host.Click("DeleteButton");
            var alert = OpenSheet(host.Window);
            Assert.Contains("Delete Banned one?", Texts((DependencyObject)alert.Content));
            PressAlert(host, "Cancel");
            Assert.Contains(vault.Model.Accounts, candidate => candidate.Id == account.Id);
            host.Click("RestoreButton");
            Assert.False(Saved(vault, account.Id).Archived);
        }, width: Width, height: 420);
    });

    [Fact]
    public void ArchivedWithoutLoginShowsDash() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "No login", Login = "", Archived = true };
        using var vault = VaultShowing(account);
        vault.Model.ShowList(new VaultModel.ListFilter.Archived());
        vault.Model.SelectedID = account.Id;
        ViewHarness.Run(() => new DetailsPane(), vault.Model, host =>
        {
            Assert.Equal("—", host.Find<TextBox>("LoginText").Text);
            Assert.Equal("0 details · 0 attachments · No Steam Guard", host.Find<TextBlock>("SavedText").Text);
        }, width: Width, height: 420);
    });

    [Fact]
    public void DeletedAccountShowsItsSummaryAndActions() => AppTest.Run(() =>
    {
        var deleted = FullAccount("Deleted trader");
        using var vault = DeletedVault(deleted, TestVault.Account("Still here"));
        ViewHarness.RunInLightAndDark(() => new DetailsPane(), vault.Model, host =>
        {
            Assert.Single(host.All<DeletedAccountDetails>());
            Assert.Equal("Deleted trader", host.Find<TextBlock>("NameText").Text);
            Assert.Equal("Deleted from Trading", host.Find<TextBlock>("SummaryText").Text);
            Assert.Equal("2 details · 1 attachment · Steam Guard saved", host.Find<TextBlock>("SavedText").Text);
            Assert.True(host.Find<Button>("RestoreButton").IsEnabled);
            _ = host.SavePng(Pictures, "details-deleted");
        }, width: Width, height: 560);
    });

    [Fact]
    public void DeletedAccountRestores() => AppTest.Run(() =>
    {
        var deleted = TestVault.Account("Deleted trader");
        using var vault = DeletedVault(deleted, TestVault.Account("Still here"));
        ViewHarness.Run(() => new DetailsPane(), vault.Model, host =>
        {
            host.Click("RestoreButton");
            Assert.Contains(vault.Model.Accounts, account => account.Id == deleted.Id);
        }, width: Width, height: 560);
    });

    [Fact]
    public void DeletedAccountDeletesForeverAfterAuthorization() => AppTest.Run(() =>
    {
        var deleted = TestVault.Account("Deleted trader");
        using var vault = DeletedVault(deleted, TestVault.Account("Still here"));
        ViewHarness.Run(() => new DetailsPane(), vault.Model, host =>
        {
            host.Click("DeleteForeverButton");
            WaitFor(() => vault.Model.DeletedEntries.IsEmpty, "the entry to be deleted forever");
            Assert.DoesNotContain(vault.Model.Accounts, account => account.Id == deleted.Id);
        }, width: Width, height: 560);
    });

    [Fact]
    public void DeletedRowSelectsAndShowsTheSummary() => AppTest.Run(() =>
    {
        var deleted = TestVault.Account("A deleted account with a long display name that must not overlap the actions", "deleted_login");
        using var vault = DeletedVault(deleted);
        vault.Model.SelectedID = null;
        var entry = vault.Model.DeletedEntries[0];
        ViewHarness.RunInLightAndDark(() => new DeletedAccountRow { Entry = entry }, vault.Model, host =>
        {
            Assert.Equal("deleted_login", host.Find<TextBlock>("LoginText").Text);
            Assert.EndsWith(" · Deleted from Trading", host.Find<TextBlock>("SummaryText").Text, StringComparison.Ordinal);
            _ = host.SavePng(Pictures, "deleted-row");
            var row = host.Find<Border>("RowBackground");
            row.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            });
            host.Drain();
            Assert.Equal(deleted.Id, vault.Model.SelectedID);
            _ = host.SavePng(Pictures, "deleted-row-selected");
            vault.Model.SelectedID = null;
        }, width: 320);
    });

    [Fact]
    public void HistoryListsChangesAndRestoresAVersion() => AppTest.Run(() =>
    {
        var account = FullAccount();
        var before = account with { DisplayName = "Old name" };
        var history = new HistoryDocument
        {
            Entries =
            [
                new HistoryEntry { AccountID = account.Id, Kind = HistoryKind.Created, Summary = "Created", At = DateTimeOffset.UtcNow.AddDays(-30) },
                new HistoryEntry { AccountID = account.Id, Kind = HistoryKind.Changed, Summary = "Changed name", At = DateTimeOffset.UtcNow.AddHours(-3), Before = before },
            ],
        };
        using var vault = new TestVault(new VaultDocument { Accounts = [account] }, history: history, authenticate: _ => Task.FromResult(true));
        vault.Model.SelectedID = account.Id;
        ViewHarness.RunInLightAndDark(() => new AccountHistoryView { Account = account }, vault.Model, host =>
        {
            Assert.False(host.Find<TextBlock>("EmptyText").IsVisible);
            Assert.Contains("Changed name", Texts(host.View));
            Assert.Contains("Created", Texts(host.View));
            Assert.Equal("Restore an earlier version of Main trading account. Passwords and Steam Guard secrets stay hidden here.", host.Find<TextBlock>("IntroText").Text);
            _ = host.SavePng(Pictures, "history-entries");
        }, width: Width, height: 420);
        ViewHarness.Run(() => new AccountHistoryView { Account = account }, vault.Model, host =>
        {
            host.Click(ButtonTitled(host.View, "Restore this version"));
            Assert.Equal("Old name", Saved(vault, account.Id).DisplayName);
        }, width: Width, height: 420);
    });

    [Fact]
    public void HistoryEmptyState() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Quiet account");
        using var vault = VaultShowing(account);
        ViewHarness.RunInLightAndDark(() => new AccountHistoryView { Account = account }, vault.Model, host =>
        {
            Assert.True(host.Find<TextBlock>("EmptyText").IsVisible);
            Assert.Equal("No changes recorded yet.", host.Find<TextBlock>("EmptyText").Text);
            _ = host.SavePng(Pictures, "history-empty");
        }, width: Width, height: 260);
    });
}
