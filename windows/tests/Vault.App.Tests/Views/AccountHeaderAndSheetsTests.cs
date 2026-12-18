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
public sealed class AccountHeaderAndSheetsTests
{
    private static Group Main => Group.Defaults[1];

    private static DetailsHeader Header(Account account, ValueBinding<Guid?>? groupID, bool showsToolbar = true, string? name = null) => new()
    {
        Account = account,
        GroupID = groupID,
        ShowsToolbar = showsToolbar,
        NameContent = new TextBlock { Text = name ?? account.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis },
    };

    // MARK: DetailsHeader

    [Fact]
    public void HeaderShowsGroupDateAndToolbar() => AppTest.Run(() =>
    {
        var account = FullAccount() with { GroupID = Main.Id, CreatedAt = new DateTimeOffset(2025, 4, 3, 10, 0, 0, TimeSpan.Zero) };
        using var vault = VaultShowing(account);
        ViewHarness.RunInLightAndDark(() => Header(account, ValueBinding<Guid?>.Constant(account.GroupID)), vault.Model, host =>
        {
            Assert.True(host.Find<FrameworkElement>("Toolbar").IsVisible);
            Assert.False(host.Find<FrameworkElement>("ArchivedTag").IsVisible);
            Assert.Equal("Main ·", host.Find<TextBlock>("GroupText").Text);
            Assert.Equal(AccountDateText.Abbreviated(account.CreatedAt), host.Find<TextBlock>("CreatedDateText").Text);
            Assert.StartsWith("Created ", Ui.GetHelp(host.Find<FrameworkElement>("CreatedLine")), StringComparison.Ordinal);
            _ = host.SavePng(Pictures, "header-full");
        }, width: 560);
    });

    [Fact]
    public void HeaderStarTogglesTheFavorite() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Header(account, null), vault.Model, host =>
        {
            host.Click("FavoriteButton");
            Assert.True(Saved(vault, account.Id).IsFavorite);
            Assert.True(host.Find<FavoriteButton>("FavoriteButton").IsFavorite);
            host.Click("FavoriteButton");
            Assert.False(Saved(vault, account.Id).IsFavorite);
        }, width: 560);
    });

    [Fact]
    public void HeaderMoreMenuMovesToAGroup() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        Guid? chosen = null;
        var binding = new ValueBinding<Guid?>(() => chosen, value => chosen = value);
        ViewHarness.Run(() => Header(account, binding), vault.Model, host =>
        {
            var header = (DetailsHeader)host.View;
            header.FillMoreMenu();
            var menu = header.MoreMenu; // A context menu is not in the visual tree until it opens.
            var picker = menu.Items.OfType<MenuItem>().First(item => item.Name == "MoveToGroupMenuItem");
            Assert.Equal(["Ungrouped", "Runners", "Main", "Holding"], picker.Items.OfType<MenuItem>().Select(item => ((TextBlock)item.Header).Text));
            Assert.True(picker.Items.OfType<MenuItem>().First().IsChecked);
            var main = picker.Items.OfType<MenuItem>().First(item => ((TextBlock)item.Header).Text == "Main");
            main.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(Main.Id, chosen);
            var openFolder = menu.Items.OfType<MenuItem>().First(item => item.Name == "OpenFolderMenuItem");
            Assert.Equal("Open this account's folder in File Explorer. Anything you put there is imported into Vault automatically.", Ui.GetHelp(openFolder));
            Assert.Contains(menu.Items.OfType<MenuItem>(), item => item.Name == "CargoMenuItem");
        }, width: 560);
    });

    [Fact]
    public void HeaderLockedDisablesTheMenu() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Header(account, null), vault.Model, host =>
        {
            Assert.True(host.Find<FrameworkElement>("MoreMenuButton").IsEnabled);
            vault.Model.Lock();
            host.Drain();
            Assert.False(host.Find<FrameworkElement>("MoreMenuButton").IsEnabled);
        }, width: 560);
    });

    [Fact]
    public void HeaderLongNameAndGroupTruncate() => AppTest.Run(() =>
    {
        var group = new Group { Name = "A group with a remarkably long name for the created line", ColorHex = "#FF9500" };
        var account = FullAccount("An account name long enough to run past the toolbar of the header") with { GroupID = group.Id };
        using var vault = new TestVault(new VaultDocument { Accounts = [account], Groups = [group] });
        vault.Model.SelectedID = account.Id;
        ViewHarness.RunInLightAndDark(() => Header(account, null), vault.Model, host =>
        {
            Assert.Equal($"{group.Name} ·", host.Find<TextBlock>("GroupText").Text);
            _ = host.SavePng(Pictures, "header-long-names");
        }, width: 420);
    });

    // MARK: GroupChips

    [Fact]
    public void ChipsFilterTheList() => AppTest.Run(() =>
    {
        var favorite = TestVault.Account("Starred", groupID: Main.Id) with { Favorite = true };
        var loose = TestVault.Account("Loose");
        using var vault = new TestVault(new VaultDocument { Accounts = [favorite, loose] });
        ViewHarness.RunInLightAndDark(() => new GroupChips(), vault.Model, host =>
        {
            Assert.True(host.Find<Button>("FavoritesChip").IsVisible);
            Assert.True(Ui.GetIsSelected(host.Find<Button>("AllChip")));
            _ = host.SavePng(Pictures, "group-chips");
            host.Click(ButtonTitled(host.View, "Main"));
            Assert.Equal(new VaultModel.ListFilter.Group(Main.Id), vault.Model.CurrentListFilter);
            Assert.True(Ui.GetIsSelected(ButtonTitled(host.View, "Main")));
            _ = host.SavePng(Pictures, "group-chips-group-selected");
            host.Click("FavoritesChip");
            Assert.Equal(new VaultModel.ListFilter.Favorites(), vault.Model.CurrentListFilter);
            host.Click("UngroupedChip");
            Assert.Equal(new VaultModel.ListFilter.Ungrouped(), vault.Model.CurrentListFilter);
            host.Click("AllChip");
            Assert.Equal(new VaultModel.ListFilter.Group(null), vault.Model.CurrentListFilter);
        }, width: 520);
    });

    [Fact]
    public void FavoritesChipHidesWithoutFavorites() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Plain")] });
        ViewHarness.Run(() => new GroupChips(), vault.Model, host => Assert.False(host.Find<Button>("FavoritesChip").IsVisible), width: 520);
    });

    // MARK: GroupsSheet

    [Fact]
    public void GroupsSheetEditsAndSaves() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("In main", groupID: Main.Id)] });
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new GroupsSheet());
            host.Drain();
            var root = (DependencyObject)sheet.Content;
            Assert.Equal(3, Descendants(root).OfType<TextBox>().Count(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Name"));
            Assert.True(In<Button>(root, "SaveButton").IsDefault);
            Assert.True(In<Button>(root, "CancelButton").IsCancel);
            _ = host.SavePng(Pictures, "groups-sheet", WholeSheet(sheet));

            host.Click(In<Button>(root, "NewGroupButton"));
            var names = Descendants(root).OfType<TextBox>().Where(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Name").ToList();
            Assert.Equal(4, names.Count);
            Assert.Equal("New group", names[^1].Text);
            Append(names[^1], "s");
            Assert.Equal("New groups", names[^1].Text);
            Assert.Equal(names[^1].Text.Length, names[^1].CaretIndex);
            // Nothing is saved before Save.
            Assert.Equal(3, vault.Model.Groups.Count);
            host.Click(In<Button>(root, "SaveButton"));
            WaitFor(() => sheet.IsClosed, "the sheet to close");
            Assert.Equal(["Runners", "Main", "Holding", "New groups"], vault.Model.Groups.Select(group => group.Name));
        });
    });

    [Fact]
    public void GroupsSheetCancelKeepsTheGroups() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new GroupsSheet());
            host.Drain();
            var root = (DependencyObject)sheet.Content;
            host.Click(In<Button>(root, "NewGroupButton"));
            host.Click(In<Button>(root, "CancelButton"));
            WaitFor(() => sheet.IsClosed, "the sheet to close");
            Assert.Equal(3, vault.Model.Groups.Count);
        });
    });

    [Fact]
    public void GroupsSheetDropsGroupsWithoutAName() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new GroupsSheet());
            host.Drain();
            var root = (DependencyObject)sheet.Content;
            var names = Descendants(root).OfType<TextBox>().Where(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Name").ToList();
            TypeInto(names[2], "   ");
            host.Click(In<Button>(root, "SaveButton"));
            WaitFor(() => sheet.IsClosed, "the sheet to close");
            Assert.Equal(["Runners", "Main"], vault.Model.Groups.Select(group => group.Name));
        });
    });

    // MARK: AddAccountSheet

    [Fact]
    public void AddAccountSheetAddsTheAccount() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Existing", "taken_login")] });
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new AddAccountSheet());
            host.Drain();
            var root = (DependencyObject)sheet.Content;
            var add = In<Button>(root, "AddButton");
            Assert.True(add.IsDefault);
            Assert.False(add.IsEnabled);
            _ = host.SavePng(Pictures, "add-account-empty", WholeSheet(sheet));

            TypeInto(In<TextBox>(root, "LoginField"), "taken_login");
            Assert.False(add.IsEnabled);
            Assert.True(In<TextBlock>(root, "ConflictText").IsVisible);
            _ = host.SavePng(Pictures, "add-account-conflict", WholeSheet(sheet));

            TypeInto(In<TextBox>(root, "NameField"), "Fresh account");
            TypeInto(In<TextBox>(root, "LoginField"), "fresh_login");
            In<PasswordBox>(root, "PasswordField").Password = "pw-123";
            In<ComboBox>(root, "GroupPicker").SelectedIndex = 2;
            TypeInto(In<TextBox>(root, "SharedSecretField"), "not base64!");
            host.Drain();
            // The closed picker names the group (not the row's key).
            Assert.Contains("Main", Texts(In<ComboBox>(root, "GroupPicker")));
            Assert.True(add.IsEnabled);
            host.Click(add);
            Assert.Equal("Secrets must be base64, as they appear in a maFile.", In<TextBlock>(root, "ErrorText").Text);
            Assert.Single(vault.Model.Accounts);
            _ = host.SavePng(Pictures, "add-account-error", WholeSheet(sheet));

            var secret = TestVault.GuardSecrets().SharedSecret;
            TypeInto(In<TextBox>(root, "SharedSecretField"), secret);
            TypeInto(In<TextBox>(root, "IdentitySecretField"), secret);
            host.Click(add);
            WaitFor(() => sheet.IsClosed, "the sheet to close");
            var added = vault.Model.Accounts.First(account => account.Login == "fresh_login");
            Assert.Equal("Fresh account", added.DisplayName);
            Assert.Equal("pw-123", added.Password);
            Assert.Equal(Main.Id, added.GroupID);
            Assert.True(added.HasGuard);
        });
    });
}
