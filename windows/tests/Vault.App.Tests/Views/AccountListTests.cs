using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;

namespace Vault.App.Tests.Views;

/// <summary>AccountList with its rows (AccountRow), section headers (AccountSectionHeader) and the rules of dragging.</summary>
[Collection(WpfCollection.Name)]
public sealed class AccountListTests
{
    private const double Width = 300;

    /// <summary>Tall enough for every row of <see cref="ShellFix.ManyAccounts"/>: the list draws only the rows on screen.</summary>
    private const double Tall = 700;

    /// <summary>A time twenty seconds before the code changes.</summary>
    private const long Time = 1_781_000_020;

    private const string LongName = "Hotel Solo with a very long display name that cannot fit the row";

    private static AccountRow Row(ViewHost host, Guid id) =>
        host.All<AccountRow>().FirstOrDefault(row => row.Account?.Id == id && row.IsVisible)
        ?? throw new InvalidOperationException($"No row of account {id} on screen. Rows: {string.Join(", ", Lines(host))}");

    private static bool HasRow(ViewHost host, Guid id) => host.All<AccountRow>().Any(row => row.Account?.Id == id && row.IsVisible);

    private static Button RowButton(ViewHost host, Guid id) => ShellFix.In<Button>(Row(host, id), "RowButton");

    private static AccountSectionHeader Header(ViewHost host, string title) =>
        host.All<AccountSectionHeader>().FirstOrDefault(header => header.Name != "PinnedHeader" && header.Section?.Title == title && header.IsVisible)
        ?? throw new InvalidOperationException($"No section header '{title}' on screen. Rows: {string.Join(", ", Lines(host))}");

    private static Button HeaderButton(ViewHost host, string title) => ShellFix.In<Button>(Header(host, title), "HeaderButton");

    /// <summary>What the list shows, top to bottom: "[Trading 3]" for a section header, the name for an account.</summary>
    private static List<string> Lines(ViewHost host)
    {
        var list = host.Find<ItemsControl>("RowList");
        var lines = new List<(double Y, string Text)>();
        foreach (var header in host.All<AccountSectionHeader>().Where(header => header.Name != "PinnedHeader" && header.IsVisible && header.Section is not null))
            lines.Add((header.TranslatePoint(default, list).Y, $"[{header.Section!.Title} {header.Count}]"));
        foreach (var row in host.All<AccountRow>().Where(row => row.IsVisible && row.Account is not null))
            lines.Add((row.TranslatePoint(default, list).Y, row.Account!.DisplayName));
        return [.. lines.OrderBy(line => line.Y).Select(line => line.Text)];
    }

    private static VaultModel.AccountSection Section(VaultModel model, string title) => model.AccountSections.First(section => section.Title == title);

    private static void ShowAll(VaultModel model)
    {
        model.SearchText = "";
        model.ShowList(new VaultModel.ListFilter.Group(null));
    }

    // MARK: States

    [Fact]
    public void AScreenReaderHearsTheRowsAndNeverAnId() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            var names = ShellFix.AutomationNames(host.View);
            Assert.Contains("Search", names);
            Assert.Contains(names, name => name.StartsWith("Trading, 3 accounts", StringComparison.Ordinal));
            Assert.Contains(names, name => name.StartsWith("Alpha Trader", StringComparison.Ordinal));
            Assert.Contains(names, name => name.StartsWith("Foxtrot Runner", StringComparison.Ordinal));
            // The rows are repeated buttons, not list items named after their data ("account:<id>", "header:<id>").
            // (Only the rows: the group chips above them are GroupChips, another view.)
            var rows = ShellFix.AutomationNames(host.Find<ItemsControl>("RowList"));
            Assert.Contains(rows, name => name.StartsWith("Alpha Trader", StringComparison.Ordinal));
            Assert.DoesNotContain(rows, name => name.Contains("account:", StringComparison.Ordinal) || name.Contains("header:", StringComparison.Ordinal)
                || name.Contains("footer:", StringComparison.Ordinal) || Guid.TryParse(name, out _));
        }, width: Width, height: Tall);
    });

    [Fact]
    public void ManyAccountsInGroups() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            Assert.Equal(
            [
                "[Trading 3]", "Alpha Trader", "Bravo Trader", "Charlie Trader",
                "[Farm 2]", "Delta Farm", "Echo Farm",
                "[Runners 1]", "Foxtrot Runner",
                "[Ungrouped 2]", "Golf Solo", LongName,
            ], Lines(host));

            // Expanded window: the title of the list, no chips, no Archived menu (the sidebar has those).
            Assert.True(ShellFix.Shows(host.Find<Grid>("ListTitle")));
            Assert.Equal("All accounts", host.Find<TextBlock>("TitleNameText").Text);
            Assert.Equal("8", host.Find<TextBlock>("TitleCountText").Text);
            Assert.Equal("All accounts, 8 accounts", AutomationProperties.GetName(host.Find<Grid>("ListTitle")));
            Assert.True(host.Find<SymbolIcon>("TitleStack").IsVisible);
            Assert.False(host.Find<SymbolIcon>("TitleStar").IsVisible);
            Assert.False(host.Find<GroupTile>("TitleTile").IsVisible);
            Assert.False(host.Find<GroupChips>("Chips").IsVisible);
            Assert.False(host.Find<DockPanel>("BackBar").IsVisible);
            Assert.False(host.Find<MenuButton>("ArchiveButton").IsVisible);
            Assert.False(host.Find<StackPanel>("EmptyState").IsVisible);
            Assert.False(host.Find<TextBlock>("NoDeletedText").IsVisible);

            var fold = host.Find<Button>("FoldAllButton");
            Assert.True(ShellFix.Shows(fold));
            Assert.True(fold.IsEnabled);
            Assert.Equal("Collapse all groups", AutomationProperties.GetName(fold));
            Assert.Equal("Collapse all groups", Ui.GetHelp(fold));
            Assert.Equal("rectangle.compress.vertical", Ui.GetIcon(fold));
            var sort = host.Find<MenuButton>("SortButton");
            Assert.True(ShellFix.Shows(sort));
            Assert.Equal("Sort accounts", AutomationProperties.GetName(sort));
            Assert.Equal("Sort: Name", Ui.GetHelp(sort));
            Assert.Equal("Search", AutomationProperties.GetName(host.Find<TextBox>("SearchField")));

            // A row: tile in the group's color (or the group's logo), name, login, the code.
            var alpha = Row(host, ShellFix.Alpha);
            Assert.Equal("Alpha Trader", ShellFix.In<TextBlock>(alpha, "NameText").Text);
            Assert.Equal("alpha_trader", ShellFix.In<TextBlock>(alpha, "LoginText").Text);
            Assert.True(ShellFix.Shows(ShellFix.In<SymbolIcon>(alpha, "FavoriteStar")));
            Assert.Equal("Favorite", AutomationProperties.GetName(ShellFix.In<SymbolIcon>(alpha, "FavoriteStar")));
            Assert.Equal("Alpha Trader, alpha_trader, Favorite", AutomationProperties.GetName(RowButton(host, ShellFix.Alpha)));
            var tile = ShellFix.In<AccountLogoTile>(alpha, "Tile");
            Assert.Equal(ShellFix.Find(model, ShellFix.Alpha).Initials, tile.Initials);
            Assert.Equal(ColorHex.Parse("#5E5CE6"), Assert.IsType<SolidColorBrush>(tile.Fill).Color);
            Assert.Null(tile.Logo);
            Assert.False(tile.IsArchived);
            Assert.False(ShellFix.In<SymbolIcon>(Row(host, ShellFix.Bravo), "FavoriteStar").IsVisible);
            Assert.Equal("Bravo Trader, bravo_trader", AutomationProperties.GetName(RowButton(host, ShellFix.Bravo)));
            Assert.NotNull(ShellFix.In<AccountLogoTile>(Row(host, ShellFix.Delta), "Tile").Logo);
            Assert.Null(ShellFix.In<AccountLogoTile>(Row(host, ShellFix.Golf), "Tile").Fill);
            // Only the account whose hold is running has the badge.
            Assert.True(ShellFix.Shows(ShellFix.In<TradeHoldBadge>(Row(host, ShellFix.Echo), "TradeHoldView")));
            Assert.False(ShellFix.Shows(ShellFix.In<TradeHoldBadge>(alpha, "TradeHoldView")));
            // No confirmations are known and the pointer is elsewhere: no pill.
            Assert.False(ShellFix.Shows(ShellFix.In<ConfirmationsPill>(alpha, "Pill")));
            Assert.False(ShellFix.In<SymbolIcon>(alpha, "ArchivedIcon").IsVisible);
            Assert.Equal("Click to copy the code", Ui.GetHelp(ShellFix.In<Border>(alpha, "CodeArea")));

            // Every row: 56 high across the list, the highlight 52 high with 6 at each side, and the name
            // (however long) ends 24 before the code, which is never cut.
            foreach (var row in host.All<AccountRow>().Where(row => row.IsVisible))
            {
                Assert.Equal(56, row.ActualHeight);
                Assert.Equal(Width, row.ActualWidth);
                var button = ShellFix.In<Button>(row, "RowButton");
                Assert.Equal(52, button.ActualHeight);
                Assert.Equal(Width - 12, button.ActualWidth);
                var code = ShellFix.In<Border>(row, "CodeArea");
                var codeLeft = code.TranslatePoint(default, row).X;
                Assert.True(code.ActualWidth > 20, $"{row.Account!.DisplayName}: the code has no room");
                Assert.True(codeLeft + code.ActualWidth <= Width - 14 + 0.5, $"{row.Account!.DisplayName}: the code runs past the row's padding");
                foreach (var part in new FrameworkElement[]
                         {
                             ShellFix.In<TextBlock>(row, "NameText"), ShellFix.In<TextBlock>(row, "LoginText"),
                             ShellFix.In<SymbolIcon>(row, "FavoriteStar"), ShellFix.In<TradeHoldBadge>(row, "TradeHoldView"),
                         })
                {
                    if (!ShellFix.Shows(part)) continue;
                    var right = part.TranslatePoint(new Point(part.ActualWidth, 0), row).X;
                    Assert.True(right <= codeLeft - 24 + 0.5, $"{row.Account!.DisplayName}: {part.Name} ends at {right:0.#}, the code starts at {codeLeft:0.#}");
                }
            }
            // The long name is cut, not wrapped.
            var longName = ShellFix.In<TextBlock>(Row(host, ShellFix.Hotel), "NameText");
            longName.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(longName.DesiredSize.Width > longName.ActualWidth + 50);
            longName.InvalidateMeasure();
            host.Drain();

            // A section header: 30 high, the highlight 26, its title and count.
            var trading = Header(host, "Trading");
            Assert.Equal(30, trading.ActualHeight);
            Assert.Equal(Width, trading.ActualWidth);
            Assert.Equal(26, HeaderButton(host, "Trading").ActualHeight);
            Assert.Equal("Trading", ShellFix.In<TextBlock>(trading, "TitleText").Text);
            Assert.Equal("3", ShellFix.In<TextBlock>(trading, "CountText").Text);
            Assert.Equal("Trading, 3 accounts", AutomationProperties.GetName(HeaderButton(host, "Trading")));
            Assert.Equal("Expanded", AutomationProperties.GetItemStatus(HeaderButton(host, "Trading")));
            Assert.Equal("Runners, 1 account", AutomationProperties.GetName(HeaderButton(host, "Runners")));
            Assert.Equal("T", ShellFix.In<GroupTile>(trading, "Tile").Letter);
            Assert.NotNull(ShellFix.In<GroupTile>(Header(host, "Farm"), "Tile").Logo);
            Assert.Equal("–", ShellFix.In<GroupTile>(Header(host, "Ungrouped"), "Tile").Letter);
            Assert.False(ShellFix.Shows(ShellFix.In<ContentControl>(trading, "PendingBadge")));
            // The count sits at the right edge of the highlight (8 of padding inside it, 6 outside).
            var count = ShellFix.In<TextBlock>(trading, "CountText");
            Assert.Equal(Width - 14, count.TranslatePoint(new Point(count.ActualWidth, 0), trading).X, 0.6);

            // The clock ticking redraws the codes, not the list.
            host.AssertQuietRefresh(model.GuardClock);
            _ = host.SavePng(ShellFix.Pictures, "list-many-accounts");
        }, width: Width, height: Tall);
    });

    [Fact]
    public void EmptyVaultOffersToImportAndAdd() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(new VaultDocument());
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;
            Assert.Empty(Lines(host));
            Assert.True(ShellFix.Shows(host.Find<StackPanel>("EmptyState")));
            Assert.Equal("No accounts yet", host.Find<TextBlock>("EmptyText").Text);
            Assert.Equal("tray", host.Find<SymbolIcon>("EmptyIcon").Symbol);
            Assert.True(ShellFix.Shows(host.Find<Button>("ImportFilesButton")));
            Assert.Equal("Import files…", host.Find<Button>("ImportFilesButton").Content);
            Assert.True(ShellFix.Shows(host.Find<Button>("AddAccountButton")));
            Assert.Equal("Add account…", host.Find<Button>("AddAccountButton").Content);
            Assert.True(ShellFix.Shows(host.Find<CreateSteamAccountButton>("CreateAccountButton")));
            // "Import from SDA…" is there when this PC has a Steam Desktop Authenticator folder.
            Assert.Equal(model.SdaStoreDetected, host.Find<Button>("ImportFromSdaButton").IsVisible);
            Assert.Equal("Import from SDA…", host.Find<Button>("ImportFromSdaButton").Content);
            Assert.Equal("All accounts", host.Find<TextBlock>("TitleNameText").Text);
            Assert.Equal("0", host.Find<TextBlock>("TitleCountText").Text);
            Assert.Equal("All accounts, 0 accounts", AutomationProperties.GetName(host.Find<Grid>("ListTitle")));
            // No group has an account, so there is nothing to fold.
            Assert.False(host.Find<Button>("FoldAllButton").IsVisible);
            _ = host.SavePng(ShellFix.Pictures, "list-empty-vault");

            Assert.False(list.ShowAdd);
            host.Click("AddAccountButton");
            Assert.True(list.ShowAdd);
            list.ShowAdd = false;
        }, width: Width, height: 520);
    });

    [Fact]
    public void SearchNarrowsTheListAndSaysWhenNothingMatches() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            // A folded group opens for a search and folds again after it.
            model.ToggleSection(ShellFix.Farm.UuidString());
            host.Drain();
            Assert.False(HasRow(host, ShellFix.Delta));

            host.Type("SearchField", "farm");
            Assert.Equal("farm", model.SearchText);
            Assert.Equal(["[Farm 2]", "Delta Farm", "Echo Farm"], Lines(host));
            Assert.Equal("2", host.Find<TextBlock>("TitleCountText").Text);
            // While searching nothing folds: the fold button is off and the chevrons are gone.
            Assert.False(host.Find<Button>("FoldAllButton").IsEnabled);
            Assert.Equal(0, Header(host, "Farm").ChevronOpacity);
            Assert.Equal("Expanded", AutomationProperties.GetItemStatus(HeaderButton(host, "Farm")));
            _ = host.SavePng(ShellFix.Pictures, "list-search");

            host.Type("SearchField", "no such account");
            Assert.Empty(Lines(host));
            Assert.True(ShellFix.Shows(host.Find<StackPanel>("EmptyState")));
            Assert.Equal("Nothing matches", host.Find<TextBlock>("EmptyText").Text);
            Assert.Equal("magnifyingglass", host.Find<SymbolIcon>("EmptyIcon").Symbol);
            // The vault is not empty: no offers to import or add.
            Assert.False(host.Find<StackPanel>("EmptyActions").IsVisible);
            Assert.False(host.Find<Button>("AddAccountButton").IsVisible);
            Assert.Equal("0", host.Find<TextBlock>("TitleCountText").Text);
            _ = host.SavePng(ShellFix.Pictures, "list-search-no-result");

            host.Type("SearchField", "");
            Assert.Equal("", model.SearchText);
            Assert.True(host.Find<Button>("FoldAllButton").IsEnabled);
            Assert.Equal(1, Header(host, "Farm").ChevronOpacity);
            Assert.False(HasRow(host, ShellFix.Delta));
            Assert.Equal("Collapsed", AutomationProperties.GetItemStatus(HeaderButton(host, "Farm")));
            model.ToggleSection(ShellFix.Farm.UuidString());
            host.Drain();
            Assert.True(HasRow(host, ShellFix.Delta));
        }, width: Width, height: Tall);
    });

    [Fact]
    public void TheTitleNamesTheListTheSidebarPicked() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            model.ShowList(new VaultModel.ListFilter.Favorites());
            host.Drain();
            Assert.Equal("Favorites", host.Find<TextBlock>("TitleNameText").Text);
            Assert.Equal("1", host.Find<TextBlock>("TitleCountText").Text);
            Assert.Equal("Favorites, 1 account", AutomationProperties.GetName(host.Find<Grid>("ListTitle")));
            Assert.True(host.Find<SymbolIcon>("TitleStar").IsVisible);
            Assert.False(host.Find<SymbolIcon>("TitleStack").IsVisible);
            Assert.False(host.Find<GroupTile>("TitleTile").IsVisible);
            Assert.Equal(["Alpha Trader"], Lines(host).Where(line => !line.StartsWith('[')));
            _ = host.SavePng(ShellFix.Pictures, "list-favorites");

            model.ShowList(new VaultModel.ListFilter.Group(ShellFix.Trading));
            host.Drain();
            Assert.Equal("Trading", host.Find<TextBlock>("TitleNameText").Text);
            Assert.Equal("3", host.Find<TextBlock>("TitleCountText").Text);
            Assert.Equal("Trading, 3 accounts", AutomationProperties.GetName(host.Find<Grid>("ListTitle")));
            var tile = host.Find<GroupTile>("TitleTile");
            Assert.True(ShellFix.Shows(tile));
            Assert.Equal("T", tile.Letter);
            Assert.Equal(ColorHex.Parse("#5E5CE6"), Assert.IsType<SolidColorBrush>(tile.Fill).Color);
            Assert.Null(tile.Logo);
            Assert.False(host.Find<SymbolIcon>("TitleStar").IsVisible);
            Assert.False(host.Find<SymbolIcon>("TitleStack").IsVisible);
            Assert.Equal(["Alpha Trader", "Bravo Trader", "Charlie Trader"], Lines(host).Where(line => !line.StartsWith('[')));
            _ = host.SavePng(ShellFix.Pictures, "list-group");

            model.ShowList(new VaultModel.ListFilter.Group(ShellFix.Farm));
            host.Drain();
            Assert.Equal("Farm", host.Find<TextBlock>("TitleNameText").Text);
            Assert.NotNull(host.Find<GroupTile>("TitleTile").Logo);

            // Accounts without a group: a list without sections, so nothing to fold.
            model.ShowList(new VaultModel.ListFilter.Ungrouped());
            host.Drain();
            Assert.Equal("Ungrouped", host.Find<TextBlock>("TitleNameText").Text);
            Assert.Equal("2", host.Find<TextBlock>("TitleCountText").Text);
            Assert.True(ShellFix.Shows(host.Find<GroupTile>("TitleTile")));
            Assert.Equal("–", host.Find<GroupTile>("TitleTile").Letter);
            Assert.Null(host.Find<GroupTile>("TitleTile").Fill);
            Assert.Equal(["Golf Solo", LongName], Lines(host));
            Assert.False(host.Find<Button>("FoldAllButton").IsVisible);
            _ = host.SavePng(ShellFix.Pictures, "list-ungrouped");

            ShowAll(model);
            host.Drain();
            Assert.Equal("All accounts", host.Find<TextBlock>("TitleNameText").Text);
        }, width: Width, height: 520);
    });

    [Fact]
    public void ArchivedListHasABackBarAndRowsThatOnlyRestore() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            model.ShowList(new VaultModel.ListFilter.Archived());
            host.Drain();
            Assert.True(ShellFix.Shows(host.Find<DockPanel>("BackBar")));
            Assert.Equal("Archived", host.Find<TextBlock>("BackBarTitleText").Text);
            Assert.Equal("All accounts", host.Find<Button>("AllAccountsButton").Content);
            Assert.False(host.Find<Grid>("ListTitle").IsVisible);
            Assert.False(host.Find<GroupChips>("Chips").IsVisible);
            Assert.Equal(["India Old"], Lines(host));
            Assert.False(host.Find<Button>("FoldAllButton").IsVisible);
            Assert.True(host.Find<MenuButton>("SortButton").IsVisible);

            var india = Row(host, ShellFix.India);
            Assert.True(ShellFix.Shows(ShellFix.In<SymbolIcon>(india, "ArchivedIcon")));
            Assert.Equal("Archived", Ui.GetHelp(ShellFix.In<SymbolIcon>(india, "ArchivedIcon")));
            Assert.False(ShellFix.In<Border>(india, "CodeArea").IsVisible);
            Assert.True(ShellFix.In<AccountLogoTile>(india, "Tile").IsArchived);
            Assert.False(ShellFix.Shows(ShellFix.In<ConfirmationsPill>(india, "Pill")));
            Assert.Equal("India Old, india_old, Archived", AutomationProperties.GetName(RowButton(host, ShellFix.India)));
            Assert.Equal(["RestoreMenuItem"], india.BuildMenu().Select(item => item.Name));
            Assert.Equal(["Restore"], ShellFix.Titles(india.BuildMenu()));
            _ = host.SavePng(ShellFix.Pictures, "list-archived");

            // A click selects the account and ends a Cargo selection, whatever the click setting is.
            model.CargoSelection = [ShellFix.Alpha, ShellFix.Bravo];
            model.SelectedID = null;
            host.Click(RowButton(host, ShellFix.India));
            Assert.Equal(ShellFix.India, model.SelectedID);
            Assert.Empty(model.CargoSelection);
            Assert.True(Ui.GetIsSelected(RowButton(host, ShellFix.India)));
            Assert.Null(vault.Pasteboard.ReadString());

            host.Click("AllAccountsButton");
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter);
            Assert.False(host.Find<DockPanel>("BackBar").IsVisible);
            Assert.True(host.Find<Grid>("ListTitle").IsVisible);
            model.SelectedID = null;
        }, width: Width, height: 520);
    });

    [Fact]
    public void RestoringAnArchivedAccountShowsItAmongAllAccounts() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            model.ShowList(new VaultModel.ListFilter.Archived());
            host.Drain();
            ShellFix.Choose(ShellFix.Item(Row(host, ShellFix.India).BuildMenu(), "RestoreMenuItem"));
            host.Drain();
            Assert.False(ShellFix.Find(model, ShellFix.India).Archived);
            // The model goes back to all accounts, where the restored one now is, with its code.
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter);
            Assert.False(host.Find<DockPanel>("BackBar").IsVisible);
            Assert.Equal(["[Trading 4]", "Alpha Trader", "Bravo Trader", "Charlie Trader", "India Old"], Lines(host).Take(5));
            var india = Row(host, ShellFix.India);
            Assert.True(ShellFix.In<Border>(india, "CodeArea").IsVisible);
            Assert.False(ShellFix.In<SymbolIcon>(india, "ArchivedIcon").IsVisible);
            Assert.False(ShellFix.Has(india.BuildMenu(), "RestoreMenuItem"));
            Assert.True(ShellFix.Has(india.BuildMenu(), "ArchiveMenuItem"));
        }, width: Width, height: 520);
    });

    [Fact]
    public void DeletedListShowsTheDeletedAccounts() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(history: new HistoryDocument
        {
            Entries = [ShellFix.Deleted(ShellFix.Account(ShellFix.Id(50), "Juliet Gone")), ShellFix.Deleted(ShellFix.Account(ShellFix.Id(51), "Kilo Gone"), daysAgo: 3)],
        });
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            model.ShowList(new VaultModel.ListFilter.Deleted());
            host.Drain();
            Assert.True(ShellFix.Shows(host.Find<DockPanel>("BackBar")));
            Assert.Equal("Deleted", host.Find<TextBlock>("BackBarTitleText").Text);
            var rows = host.All<DeletedAccountRow>().Where(row => row.IsVisible).ToList();
            Assert.Equal(["Juliet Gone", "Kilo Gone"], rows.Select(row => row.Entry?.Before?.DisplayName).Order());
            Assert.DoesNotContain(host.All<AccountRow>(), row => row.IsVisible);
            // Deleted accounts have one order, and nothing folds.
            Assert.False(host.Find<MenuButton>("SortButton").IsVisible);
            Assert.False(host.Find<Button>("FoldAllButton").IsVisible);
            Assert.False(host.Find<TextBlock>("NoDeletedText").IsVisible);
            _ = host.SavePng(ShellFix.Pictures, "list-deleted");

            host.Type("SearchField", "no such account");
            Assert.True(ShellFix.Shows(host.Find<TextBlock>("NoDeletedText")));
            Assert.DoesNotContain(host.All<DeletedAccountRow>(), row => row.IsVisible);
            host.Type("SearchField", "");

            host.Click("AllAccountsButton");
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter);
            Assert.True(host.Find<MenuButton>("SortButton").IsVisible);
        }, width: Width, height: 520);
    });

    [Fact]
    public void DeletedListWithoutDeletedAccountsSaysSo() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            model.ShowList(new VaultModel.ListFilter.Deleted());
            host.Drain();
            Assert.True(ShellFix.Shows(host.Find<TextBlock>("NoDeletedText")));
            Assert.Equal("No deleted accounts", host.Find<TextBlock>("NoDeletedText").Text);
            Assert.False(host.Find<StackPanel>("EmptyState").IsVisible);
            Assert.False(host.Find<ItemsControl>("RowList").IsVisible);
            _ = host.SavePng(ShellFix.Pictures, "list-no-deleted");
            ShowAll(model);
        }, width: Width, height: 520);
    });

    [Fact]
    public void CompactListHasChipsAndTheArchivedMenu() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;
            model.ShowDetails = false;
            host.Drain();
            Assert.True(list.Compact);
            Assert.True(ShellFix.Shows(host.Find<GroupChips>("Chips")));
            Assert.False(host.Find<Grid>("ListTitle").IsVisible);
            var archive = host.Find<MenuButton>("ArchiveButton");
            Assert.True(ShellFix.Shows(archive));
            Assert.Equal("Archived and deleted", AutomationProperties.GetName(archive));
            Assert.Equal("Archived and deleted", Ui.GetHelp(archive));
            Assert.Equal("archivebox", Ui.GetIcon(archive));
            Assert.Equal("Archived (1)", list.ArchivedMenuTitle);
            Assert.Equal("Deleted (0)", list.DeletedMenuTitle);
            var items = archive.Menu!.Items.Cast<object>().ToList();
            Assert.Equal(["ArchivedMenuItem", "DeletedMenuItem"], items.OfType<MenuItem>().Select(item => item.Name));
            // The menu takes the list as the source of its titles.
            Assert.Same(archive.DataContext, archive.Menu.DataContext);
            _ = host.SavePng(ShellFix.Pictures, "list-compact");

            ShellFix.Choose(ShellFix.Item(items, "ArchivedMenuItem"));
            host.Drain();
            Assert.Equal(new VaultModel.ListFilter.Archived(), model.CurrentListFilter);
            Assert.Equal("archivebox.fill", Ui.GetIcon(archive));
            Assert.False(host.Find<GroupChips>("Chips").IsVisible);
            Assert.True(host.Find<DockPanel>("BackBar").IsVisible);
            Assert.Equal(["India Old"], Lines(host));
            _ = host.SavePng(ShellFix.Pictures, "list-compact-archived");

            ShellFix.Choose(ShellFix.Item(items, "DeletedMenuItem"));
            host.Drain();
            Assert.Equal(new VaultModel.ListFilter.Deleted(), model.CurrentListFilter);
            Assert.Equal("archivebox.fill", Ui.GetIcon(archive));
            Assert.Equal("Deleted", host.Find<TextBlock>("BackBarTitleText").Text);

            ShowAll(model);
            model.ShowDetails = true;
            host.Drain();
            Assert.False(list.Compact);
            Assert.False(archive.IsVisible);
        }, width: Width, height: Tall);
    });

    [Fact]
    public void ThePopoverListIsCompactAndDoesNotReorderOrPin() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList { PinsSectionHeaders = false, AllowsReorder = false, InPopover = true }, model, host =>
        {
            var list = (AccountList)host.View;
            // The main window is expanded; the popover has no sidebar, so its list is compact all the same.
            Assert.True(model.ShowDetails);
            Assert.True(list.Compact);
            Assert.True(ShellFix.Shows(host.Find<GroupChips>("Chips")));
            Assert.True(ShellFix.Shows(host.Find<MenuButton>("ArchiveButton")));
            Assert.False(host.Find<Grid>("ListTitle").IsVisible);

            // No dragging: no controller for the rows, no drag item, no drop key, and nothing resolves.
            Assert.Null(list.ReorderController);
            var row = Row(host, ShellFix.Alpha);
            Assert.Null(row.ReorderItem);
            Assert.Null(row.ReorderKey);
            Assert.Null(Header(host, "Trading").ReorderItem);
            Assert.Null(Header(host, "Trading").ReorderKey);
            Assert.Null(list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Alpha), ShellFix.Find(model, ShellFix.Bravo), ShellFix.Bravo.UuidString(), false)));

            // No pinned header, and the headers are see-through.
            var scroller = host.All<ScrollViewer>().First(viewer => viewer.TemplatedParent is ItemsControl { Name: "RowList" });
            scroller.ScrollToVerticalOffset(100);
            host.Drain();
            list.UpdatePinnedHeader();
            host.Drain();
            Assert.Null(list.PinnedSection);
            Assert.False(host.Find<AccountSectionHeader>("PinnedHeader").IsVisible);
            Assert.All(host.All<AccountSectionHeader>().Where(header => header.Name != "PinnedHeader"), header => Assert.False(header.Pinned));
            scroller.ScrollToVerticalOffset(0);
            host.Drain();
            _ = host.SavePng(ShellFix.Pictures, "list-popover");
        }, width: 320, height: 420);
    });

    // MARK: Folding

    [Fact]
    public void HeadersFoldTheirGroupAndAltClickFoldsAll() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            var fold = host.Find<Button>("FoldAllButton");
            host.Click(HeaderButton(host, "Trading"));
            Assert.True(model.Preferences.CollapsedSections.Contains(ShellFix.Trading.UuidString()));
            Assert.Equal(
            [
                "[Trading 3]", "[Farm 2]", "Delta Farm", "Echo Farm", "[Runners 1]", "Foxtrot Runner", "[Ungrouped 2]", "Golf Solo", LongName,
            ], Lines(host));
            Assert.Equal("Collapsed", AutomationProperties.GetItemStatus(HeaderButton(host, "Trading")));
            Assert.Equal(0, Header(host, "Trading").ChevronRotation);
            Assert.Equal(90, Header(host, "Farm").ChevronRotation);
            Assert.Equal("Collapse all groups", AutomationProperties.GetName(fold));

            // The confirmations waiting in a folded group show on its header.
            Assert.False(ShellFix.Shows(ShellFix.In<ContentControl>(Header(host, "Trading"), "PendingBadge")));
            model.Confirmations = model.Confirmations
                .SetItem(ShellFix.Alpha, [new Confirmation { Id = "1", Nonce = "n", Type = 2 }])
                .SetItem(ShellFix.Bravo, [new Confirmation { Id = "2", Nonce = "n", Type = 2 }, new Confirmation { Id = "3", Nonce = "n", Type = 3 }])
                .SetItem(ShellFix.Delta, [new Confirmation { Id = "4", Nonce = "n", Type = 2 }]);
            host.Drain();
            Assert.True(ShellFix.Shows(ShellFix.In<ContentControl>(Header(host, "Trading"), "PendingBadge")));
            Assert.Equal("3", ShellFix.In<TextBlock>(Header(host, "Trading"), "PendingBadgeText").Text);
            // An open group shows them on its rows instead.
            Assert.False(ShellFix.Shows(ShellFix.In<ContentControl>(Header(host, "Farm"), "PendingBadge")));
            var pill = ShellFix.In<ConfirmationsPill>(Row(host, ShellFix.Delta), "Pill");
            Assert.True(ShellFix.Shows(pill));
            Assert.Equal(1, pill.Count);
            _ = host.SavePng(ShellFix.Pictures, "list-one-group-folded");

            // Alt-click: every group does what this one does.
            Header(host, "Farm").HandleTap(everyGroup: true);
            host.Drain();
            Assert.True(model.AllSectionsCollapsed);
            Assert.Equal(["[Trading 3]", "[Farm 2]", "[Runners 1]", "[Ungrouped 2]"], Lines(host));
            Assert.Equal("Expand all groups", AutomationProperties.GetName(fold));
            Assert.Equal("Expand all groups", Ui.GetHelp(fold));
            Assert.Equal("rectangle.expand.vertical", Ui.GetIcon(fold));
            Assert.Equal("1", ShellFix.In<TextBlock>(Header(host, "Farm"), "PendingBadgeText").Text);
            _ = host.SavePng(ShellFix.Pictures, "list-all-folded");

            Header(host, "Runners").HandleTap(everyGroup: true);
            host.Drain();
            Assert.Empty(model.Preferences.CollapsedSections);
            Assert.Equal(12, Lines(host).Count);

            // The button next to the search field does the same for all.
            host.Click("FoldAllButton");
            Assert.True(model.AllSectionsCollapsed);
            Assert.Equal(4, Lines(host).Count);
            host.Click("FoldAllButton");
            Assert.Empty(model.Preferences.CollapsedSections);
            Assert.Equal(12, Lines(host).Count);
            Assert.Equal("Collapse all groups", AutomationProperties.GetName(fold));

            model.Confirmations = model.Confirmations.Remove(ShellFix.Alpha).Remove(ShellFix.Bravo).Remove(ShellFix.Delta);
            host.Drain();
        }, width: Width, height: Tall);
    });

    [Fact]
    public void HeaderMenuFoldsAllSetsTheLogoAndOpensTheGroups() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            var trading = Header(host, "Trading");
            _ = ShellFix.SaveMenuPng(trading.BuildMenu(), "menu-section-header");
            var items = trading.BuildMenu();
            Assert.Equal(["CollapseAllMenuItem", "ExpandAllMenuItem", "", "LogoMenuItem", "EditGroupsMenuItem"], items.Select(item => item.Name));
            Assert.Equal(["Collapse all", "Expand all", "-", "Logo", "Edit groups…"], ShellFix.Titles(items).Where(title => !title.StartsWith('>')));
            Assert.True(ShellFix.Item(items, "CollapseAllMenuItem").IsEnabled);
            // Nothing is folded, so there is nothing to expand.
            Assert.False(ShellFix.Item(items, "ExpandAllMenuItem").IsEnabled);
            // The group's logo menu: the built-in logo, a file, and (with a logo set) its removal.
            Assert.NotEmpty(ShellFix.Item(items, "LogoMenuItem").Items);
            Assert.Equal(ShellFix.Titles(Header(host, "Trading").BuildMenu()).Where(title => title.StartsWith('>')),
                ShellFix.Titles(ShellFix.Item(items, "LogoMenuItem").Items.Cast<object>(), ">"));

            // Accounts without a group have no logo to set.
            Assert.Equal(["CollapseAllMenuItem", "ExpandAllMenuItem", "", "EditGroupsMenuItem"], Header(host, "Ungrouped").BuildMenu().Select(item => item.Name));

            // The right click fills the menu.
            var button = HeaderButton(host, "Trading");
            Assert.Empty(button.ContextMenu!.Items);
            Assert.False(ShellFix.OpenContextMenu(button).Handled);
            Assert.Equal(ShellFix.Titles(items), ShellFix.Titles(button.ContextMenu.Items.Cast<object>()));

            ShellFix.Choose(ShellFix.Item(items, "CollapseAllMenuItem"));
            host.Drain();
            Assert.True(model.AllSectionsCollapsed);
            items = Header(host, "Trading").BuildMenu();
            Assert.False(ShellFix.Item(items, "CollapseAllMenuItem").IsEnabled);
            Assert.True(ShellFix.Item(items, "ExpandAllMenuItem").IsEnabled);
            ShellFix.Choose(ShellFix.Item(items, "ExpandAllMenuItem"));
            host.Drain();
            Assert.Empty(model.Preferences.CollapsedSections);

            // One folded group: both make sense.
            model.ToggleSection(ShellFix.Farm.UuidString());
            host.Drain();
            items = Header(host, "Trading").BuildMenu();
            Assert.True(ShellFix.Item(items, "CollapseAllMenuItem").IsEnabled);
            Assert.True(ShellFix.Item(items, "ExpandAllMenuItem").IsEnabled);
            // While searching nothing folds.
            host.Type("SearchField", "trader");
            items = Header(host, "Trading").BuildMenu();
            Assert.False(ShellFix.Item(items, "CollapseAllMenuItem").IsEnabled);
            Assert.False(ShellFix.Item(items, "ExpandAllMenuItem").IsEnabled);
            host.Type("SearchField", "");

            // The logo of the group, from its header.
            items = Header(host, "Trading").BuildMenu();
            var clover = ShellFix.Item(items, "LogoMenuItem").Items.OfType<MenuItem>().First(item => ShellFix.Title(item) == "Clover");
            ShellFix.Choose(clover);
            host.Drain();
            Assert.Equal(GroupLogo.Clover, model.Groups.First(group => group.Id == ShellFix.Trading).LogoSVG);
            Assert.NotNull(ShellFix.In<GroupTile>(Header(host, "Trading"), "Tile").Logo);
            Assert.NotNull(ShellFix.In<AccountLogoTile>(Row(host, ShellFix.Alpha), "Tile").Logo);

            Assert.False(model.ShowingGroups);
            ShellFix.Choose(ShellFix.Item(items, "EditGroupsMenuItem"));
            Assert.True(model.ShowingGroups);
            model.ShowingGroups = false;
        }, width: Width, height: Tall);
    });

    // MARK: Rows

    [Fact]
    public void ARowClickCopiesTheCodeOrSelectsAsTheSettingSays() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            // The setting as it comes: a click copies the code.
            Assert.True(model.Preferences.CopyCodeOnClick);
            var bravo = ShellFix.Find(model, ShellFix.Bravo);
            var code = model.Code(bravo);
            Assert.NotNull(code);
            host.Click(RowButton(host, ShellFix.Bravo));
            Assert.Equal(code, vault.Pasteboard.ReadString());
            Assert.Equal(ShellFix.Bravo, model.CopiedID);
            Assert.Equal(ShellFix.Bravo, model.SelectedID);
            Assert.True(Ui.GetIsFlashed(RowButton(host, ShellFix.Bravo)));
            Assert.True(Ui.GetIsSelected(RowButton(host, ShellFix.Bravo)));
            Assert.True(Row(host, ShellFix.Bravo).Copied);
            Assert.False(Ui.GetIsFlashed(RowButton(host, ShellFix.Alpha)));
            _ = host.SavePng(ShellFix.Pictures, "list-row-copied");

            // An account without Guard has no code: the click selects it and copies nothing.
            _ = vault.Pasteboard.ClearContents();
            host.Click(RowButton(host, ShellFix.Charlie));
            Assert.Equal(ShellFix.Charlie, model.SelectedID);
            Assert.NotEqual(ShellFix.Charlie, model.CopiedID);
            Assert.Null(vault.Pasteboard.ReadString());

            // Setting off: a click selects.
            model.Preferences = model.Preferences with { CopyCodeOnClick = false };
            host.Drain();
            host.Click(RowButton(host, ShellFix.Delta));
            Assert.Equal(ShellFix.Delta, model.SelectedID);
            Assert.NotEqual(ShellFix.Delta, model.CopiedID);
            Assert.Null(vault.Pasteboard.ReadString());
            Assert.True(Ui.GetIsSelected(RowButton(host, ShellFix.Delta)));
            Assert.False(Ui.GetIsSelected(RowButton(host, ShellFix.Charlie)));
            Assert.False(Ui.GetIsFlashed(RowButton(host, ShellFix.Delta)));
            _ = host.SavePng(ShellFix.Pictures, "list-row-selected");

            // A click on the code itself always copies it.
            var delta = Row(host, ShellFix.Delta);
            ShellFix.PressMouse(ShellFix.In<AccountRowGuard>(delta, "Guard"));
            host.Click(RowButton(host, ShellFix.Delta));
            Assert.Equal(model.Code(ShellFix.Find(model, ShellFix.Delta)), vault.Pasteboard.ReadString());
            Assert.Equal(ShellFix.Delta, model.CopiedID);
            _ = vault.Pasteboard.ClearContents();
            // The press is used up: the next click is on the row.
            host.Click(RowButton(host, ShellFix.Delta));
            Assert.Null(vault.Pasteboard.ReadString());
            // A press on the name is not a press on the code.
            ShellFix.PressMouse(ShellFix.In<TextBlock>(delta, "NameText"));
            host.Click(RowButton(host, ShellFix.Delta));
            Assert.Null(vault.Pasteboard.ReadString());
            // Space or Enter on the row after a press on the code that became no click: the row, not the code.
            ShellFix.PressMouse(ShellFix.In<AccountRowGuard>(delta, "Guard"));
            var button = RowButton(host, ShellFix.Delta);
            button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(button)!, 0, Key.Space) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            host.Click(button);
            Assert.Null(vault.Pasteboard.ReadString());
        }, width: Width, height: Tall);
    });

    [Fact]
    public void CtrlClickBuildsTheCargoSelection() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            model.SelectedID = ShellFix.Delta;
            host.Drain();
            // The first Ctrl-click takes the selected account along.
            Row(host, ShellFix.Echo).HandleTap(copyCode: true, commandDown: true);
            host.Drain();
            Assert.Equal([ShellFix.Delta, ShellFix.Echo], model.CargoSelection.Order());
            Assert.Equal(ShellFix.Delta, model.SelectedID);
            Assert.Null(vault.Pasteboard.ReadString());
            Assert.True(Ui.GetIsSelected(RowButton(host, ShellFix.Delta)));
            Assert.True(Ui.GetIsSelected(RowButton(host, ShellFix.Echo)));
            Assert.False(Ui.GetIsSelected(RowButton(host, ShellFix.Alpha)));

            Row(host, ShellFix.Alpha).HandleTap(copyCode: true, commandDown: true);
            host.Drain();
            Assert.Equal([ShellFix.Alpha, ShellFix.Delta, ShellFix.Echo], model.CargoSelection.Order());
            Assert.True(Ui.GetIsSelected(RowButton(host, ShellFix.Alpha)));
            _ = host.SavePng(ShellFix.Pictures, "list-cargo-selection");

            // The menu of a selected row acts on the whole selection, another row's on that account alone.
            Assert.Equal("Revoke selected accounts from Cargo", ShellFix.Title(ShellFix.Item(Row(host, ShellFix.Alpha).BuildMenu(), "CargoRevokeMenuItem")));
            Assert.Equal("Revoke from Cargo", ShellFix.Title(ShellFix.Item(Row(host, ShellFix.Bravo).BuildMenu(), "CargoRevokeMenuItem")));

            // Ctrl-click on a selected one takes it out.
            Row(host, ShellFix.Echo).HandleTap(copyCode: true, commandDown: true);
            host.Drain();
            Assert.Equal([ShellFix.Alpha, ShellFix.Delta], model.CargoSelection.Order());
            Assert.False(Ui.GetIsSelected(RowButton(host, ShellFix.Echo)));

            // A plain click ends the selection.
            model.Preferences = model.Preferences with { CopyCodeOnClick = false };
            host.Click(RowButton(host, ShellFix.Bravo));
            Assert.Empty(model.CargoSelection);
            Assert.Equal(ShellFix.Bravo, model.SelectedID);
            Assert.False(Ui.GetIsSelected(RowButton(host, ShellFix.Alpha)));

            // Without a selected account the selection starts with the clicked one.
            model.SelectedID = null;
            Row(host, ShellFix.Golf).HandleTap(copyCode: false, commandDown: true);
            Assert.Equal([ShellFix.Golf], model.CargoSelection);
            Assert.Null(model.SelectedID);
        }, width: Width, height: Tall);
    });

    [Fact]
    public void RowMenuActsOnItsAccount() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        var windows = new ShellWindows();
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            var items = Row(host, ShellFix.Bravo).BuildMenu();
            Assert.Equal(
            [
                "CargoGrantMenuItem", "CargoRevokeMenuItem", "",
                "BrowserLoginItem", "BrowserMenuItem", "",
                "OpenConfirmationsMenuItem", "",
                "CopyCodeMenuItem", "StartTradeHoldMenuItem", "CopyLoginMenuItem", "CopyPasswordMenuItem", "",
                "OpenFolderMenuItem", "",
                "ArchiveMenuItem",
            ], items.Select(item => item.Name));
            Assert.All(items.OfType<Separator>(), separator => Assert.Equal("", separator.Name));
            Assert.Equal("Open confirmations", ShellFix.Title(ShellFix.Item(items, "OpenConfirmationsMenuItem")));
            Assert.Equal("Copy code", ShellFix.Title(ShellFix.Item(items, "CopyCodeMenuItem")));
            Assert.Equal("Start 15-day trade hold", ShellFix.Title(ShellFix.Item(items, "StartTradeHoldMenuItem")));
            Assert.Equal("Copy login", ShellFix.Title(ShellFix.Item(items, "CopyLoginMenuItem")));
            Assert.Equal("Copy password", ShellFix.Title(ShellFix.Item(items, "CopyPasswordMenuItem")));
            Assert.Equal("Open folder", ShellFix.Title(ShellFix.Item(items, "OpenFolderMenuItem")));
            Assert.Equal("Archive", ShellFix.Title(ShellFix.Item(items, "ArchiveMenuItem")));
            Assert.All(items.OfType<MenuItem>().Where(item => item.Name is not ("CargoGrantMenuItem" or "CargoRevokeMenuItem")), item => Assert.True(item.IsEnabled, item.Name));

            _ = ShellFix.SaveMenuPng(Row(host, ShellFix.Bravo).BuildMenu(), "menu-account-row");

            // The right click fills the menu with the same items.
            var button = RowButton(host, ShellFix.Bravo);
            Assert.Empty(button.ContextMenu!.Items);
            Assert.False(ShellFix.OpenContextMenu(button).Handled);
            Assert.Equal(items.Select(item => item.Name), button.ContextMenu.Items.Cast<Control>().Select(item => item.Name));

            ShellFix.Choose(ShellFix.Item(items, "OpenConfirmationsMenuItem"));
            Assert.Equal((WindowID.Confirmations, (Guid?)ShellFix.Bravo), Assert.Single(windows.Opened));
            Assert.Equal(ShellFix.Bravo, model.SelectedID);

            ShellFix.Choose(ShellFix.Item(items, "CopyCodeMenuItem"));
            Assert.Equal(model.Code(ShellFix.Find(model, ShellFix.Bravo)), vault.Pasteboard.ReadString());
            Assert.Equal(ShellFix.Bravo, model.CopiedID);
            ShellFix.Choose(ShellFix.Item(items, "CopyLoginMenuItem"));
            Assert.Equal("bravo_trader", vault.Pasteboard.ReadString());
            ShellFix.Choose(ShellFix.Item(items, "CopyPasswordMenuItem"));
            Assert.Equal("fixture-password", vault.Pasteboard.ReadString());

            // Starting the hold puts the badge on the row and takes the item out of the menu.
            Assert.False(model.TradeHoldStarts.ContainsKey(ShellFix.Bravo));
            ShellFix.Choose(ShellFix.Item(items, "StartTradeHoldMenuItem"));
            host.Drain();
            Assert.True(model.TradeHoldStarts.ContainsKey(ShellFix.Bravo));
            Assert.True(ShellFix.Shows(ShellFix.In<TradeHoldBadge>(Row(host, ShellFix.Bravo), "TradeHoldView")));
            Assert.False(ShellFix.Has(Row(host, ShellFix.Bravo).BuildMenu(), "StartTradeHoldMenuItem"));
            // So it is for the account whose hold was running from the start.
            Assert.False(ShellFix.Has(Row(host, ShellFix.Echo).BuildMenu(), "StartTradeHoldMenuItem"));

            // No Guard: no code to copy, no hold to start.
            var charlie = Row(host, ShellFix.Charlie).BuildMenu();
            Assert.False(ShellFix.Item(charlie, "CopyCodeMenuItem").IsEnabled);
            Assert.False(ShellFix.Has(charlie, "StartTradeHoldMenuItem"));
            Assert.True(ShellFix.Item(charlie, "CopyPasswordMenuItem").IsEnabled);

            // No password: nothing to copy.
            model.Update(ShellFix.Find(model, ShellFix.Golf) with { Password = "" });
            host.Drain();
            Assert.False(ShellFix.Item(Row(host, ShellFix.Golf).BuildMenu(), "CopyPasswordMenuItem").IsEnabled);

            ShellFix.Choose(ShellFix.Item(items, "ArchiveMenuItem"));
            host.Drain();
            Assert.True(ShellFix.Find(model, ShellFix.Bravo).Archived);
            Assert.False(HasRow(host, ShellFix.Bravo));
            Assert.Equal("7", host.Find<TextBlock>("TitleCountText").Text);
        }, windows, width: Width, height: Tall);
    });

    [Fact]
    public void ThePillOpensTheConfirmationsWindowAndIsNotARowClick() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        var windows = new ShellWindows();
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            model.Confirmations = model.Confirmations.SetItem(ShellFix.Bravo,
                [new Confirmation { Id = "1", Nonce = "n", Type = 2 }, new Confirmation { Id = "2", Nonce = "n", Type = 3 }]);
            host.Drain();
            var pill = ShellFix.In<ConfirmationsPill>(Row(host, ShellFix.Bravo), "Pill");
            Assert.True(ShellFix.Shows(pill));
            Assert.Equal(2, pill.Count);
            Assert.Equal("Bravo Trader", pill.AccountName);
            Assert.False(ShellFix.Shows(ShellFix.In<ConfirmationsPill>(Row(host, ShellFix.Alpha), "Pill")));
            // The pill takes its room from the name, never from the code.
            var row = Row(host, ShellFix.Bravo);
            var code = ShellFix.In<Border>(row, "CodeArea");
            Assert.Equal(pill.TranslatePoint(new Point(pill.ActualWidth, 0), row).X + 10, code.TranslatePoint(default, row).X, 0.6);
            _ = host.SavePng(ShellFix.Pictures, "list-row-pending");

            host.Click(pill);
            Assert.Equal((WindowID.Confirmations, (Guid?)ShellFix.Bravo), Assert.Single(windows.Opened));
            Assert.Equal(ShellFix.Bravo, model.SelectedID);
            // The click was the pill's: the row under it did not copy the code.
            Assert.Null(model.CopiedID);
            Assert.Null(vault.Pasteboard.ReadString());
        }, windows, width: Width, height: Tall);
    });

    // MARK: Sorting

    [Fact]
    public void SortMenuSetsTheOrder() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            var sort = host.Find<MenuButton>("SortButton");
            var items = sort.Menu!.Items.Cast<object>().ToList();
            Assert.Equal(["Sort by", "Name", "Newest added", "Oldest added", "Custom order"], ShellFix.Titles(items));
            Assert.Equal(["SortHeadingMenuItem", "SortNameMenuItem", "SortNewestMenuItem", "SortOldestMenuItem", "SortCustomMenuItem"],
                items.OfType<MenuItem>().Select(item => item.Name));
            // The heading is no choice.
            Assert.False(ShellFix.Item(items, "SortHeadingMenuItem").IsEnabled);
            Assert.Equal(["SortNameMenuItem"], items.OfType<MenuItem>().Where(item => item.IsChecked).Select(item => item.Name));
            Assert.Equal(["Alpha Trader", "Bravo Trader", "Charlie Trader"], Lines(host).Skip(1).Take(3));

            ShellFix.Choose(ShellFix.Item(items, "SortNewestMenuItem"));
            host.Drain();
            Assert.Equal(VaultPreferencesAccountSort.Newest, model.Preferences.AccountSort);
            Assert.Equal(["SortNewestMenuItem"], items.OfType<MenuItem>().Where(item => item.IsChecked).Select(item => item.Name));
            Assert.Equal("Sort: Newest added", Ui.GetHelp(sort));
            Assert.Equal(["Charlie Trader", "Bravo Trader", "Alpha Trader"], Lines(host).Skip(1).Take(3));

            ShellFix.Choose(ShellFix.Item(items, "SortOldestMenuItem"));
            host.Drain();
            Assert.Equal(VaultPreferencesAccountSort.Oldest, model.Preferences.AccountSort);
            Assert.Equal(["Alpha Trader", "Bravo Trader", "Charlie Trader"], Lines(host).Skip(1).Take(3));
            Assert.Equal("Sort: Oldest added", Ui.GetHelp(sort));

            ShellFix.Choose(ShellFix.Item(items, "SortCustomMenuItem"));
            host.Drain();
            Assert.Equal(VaultPreferencesAccountSort.Custom, model.Preferences.AccountSort);
            Assert.Equal(["SortCustomMenuItem"], items.OfType<MenuItem>().Where(item => item.IsChecked).Select(item => item.Name));
            Assert.Equal("Sort: Custom order", Ui.GetHelp(sort));

            ShellFix.Choose(ShellFix.Item(items, "SortNameMenuItem"));
            host.Drain();
            Assert.Equal(VaultPreferencesAccountSort.Name, model.Preferences.AccountSort);
        }, width: Width, height: Tall);
    });

    // MARK: Pinned header

    [Fact]
    public void TheHeaderOfTheGroupAtTheTopStaysThere() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;
            var pinned = host.Find<AccountSectionHeader>("PinnedHeader");
            var scroller = host.All<ScrollViewer>().First(viewer => viewer.TemplatedParent is ItemsControl { Name: "RowList" });
            Assert.Equal(ScrollBarVisibility.Hidden, scroller.VerticalScrollBarVisibility);
            // The list's headers are opaque, so a row passing under the pinned one does not show through.
            Assert.All(host.All<AccountSectionHeader>(), header => Assert.True(header.Pinned));

            // At the top the first header is in its own place: no second one over it.
            list.UpdatePinnedHeader();
            host.Drain();
            Assert.Null(list.PinnedSection);
            Assert.False(pinned.IsVisible);

            // Trading's header (30) has scrolled out, its rows are at the top.
            scroller.ScrollToVerticalOffset(70);
            host.Drain();
            Assert.Equal("Trading", list.PinnedSection?.Title);
            Assert.True(ShellFix.Shows(pinned));
            Assert.Equal("Trading", ShellFix.In<TextBlock>(pinned, "TitleText").Text);
            Assert.Equal("3", ShellFix.In<TextBlock>(pinned, "CountText").Text);
            Assert.Equal(0, ((TranslateTransform)pinned.RenderTransform).Y);
            Assert.Equal(0, pinned.TranslatePoint(default, host.Find<Grid>("ListArea")).Y);
            _ = host.SavePng(ShellFix.Pictures, "list-pinned-header");

            // Farm's header arrives and pushes it out: 30 + 3 * 56 + 6 = 204 is where Farm's header starts.
            scroller.ScrollToVerticalOffset(204 - 10);
            host.Drain();
            Assert.Equal("Trading", list.PinnedSection?.Title);
            Assert.Equal(-20, ((TranslateTransform)pinned.RenderTransform).Y, 0.01);
            _ = host.SavePng(ShellFix.Pictures, "list-pinned-header-pushed");

            scroller.ScrollToVerticalOffset(204 + 40);
            host.Drain();
            Assert.Equal("Farm", list.PinnedSection?.Title);
            Assert.Equal(0, ((TranslateTransform)pinned.RenderTransform).Y);
            Assert.Equal("Farm", ShellFix.In<TextBlock>(pinned, "TitleText").Text);

            // The pinned header folds its group like the one it stands for.
            host.Click(ShellFix.In<Button>(pinned, "HeaderButton"));
            Assert.True(model.Preferences.CollapsedSections.Contains(ShellFix.Farm.UuidString()));
            model.ToggleSection(ShellFix.Farm.UuidString());
            host.Drain();

            scroller.ScrollToVerticalOffset(0);
            host.Drain();
            Assert.Null(list.PinnedSection);
            Assert.False(pinned.IsVisible);
        }, width: Width, height: 400);
    });

    // MARK: Dragging

    [Fact]
    public void OnlyVaultsOwnRowsResolveToADrop() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;
            Assert.NotNull(list.ReorderController);
            Assert.True(list.ReorderController!.IsEnabled);
            // Each row offers itself and takes drops; Ungrouped takes drops and cannot be dragged.
            Assert.Equal(new SidebarDrag.DragItem.Account(ShellFix.Alpha), Row(host, ShellFix.Alpha).ReorderItem);
            Assert.Equal(ShellFix.Alpha.UuidString(), Row(host, ShellFix.Alpha).ReorderKey);
            Assert.Equal(new SidebarDrag.DragItem.Group(ShellFix.Trading), Header(host, "Trading").ReorderItem);
            Assert.Equal(ShellFix.Trading.UuidString(), Header(host, "Trading").ReorderKey);
            Assert.Null(Header(host, "Ungrouped").ReorderItem);
            Assert.Equal(VaultModel.AccountSection.UngroupedID, Header(host, "Ungrouped").ReorderKey);

            var alpha = new SidebarDrag.DragItem.Account(ShellFix.Alpha);
            var bravo = ShellFix.Find(model, ShellFix.Bravo);
            var farm = Section(model, "Farm");
            var ungrouped = Section(model, "Ungrouped");

            // An account over an account: a line before or after it.
            Assert.Equal(new DropIndicator(DropPlacement.Before, ShellFix.Bravo.UuidString()),
                list.Resolve(new DropQuery(alpha, bravo, ShellFix.Bravo.UuidString(), false))?.Indicator);
            Assert.Equal(new DropIndicator(DropPlacement.After, ShellFix.Bravo.UuidString()),
                list.Resolve(new DropQuery(alpha, bravo, ShellFix.Bravo.UuidString(), true))?.Indicator);
            // Not over itself.
            Assert.Null(list.Resolve(new DropQuery(alpha, ShellFix.Find(model, ShellFix.Alpha), ShellFix.Alpha.UuidString(), true)));
            // An account over a header: into that group, wherever on the header.
            Assert.Equal(new DropIndicator(DropPlacement.Into, farm.Id), list.Resolve(new DropQuery(alpha, farm, farm.Id, false))?.Indicator);
            Assert.Equal(new DropIndicator(DropPlacement.Into, farm.Id), list.Resolve(new DropQuery(alpha, farm, farm.Id, true))?.Indicator);
            Assert.Equal(new DropIndicator(DropPlacement.Into, ungrouped.Id), list.Resolve(new DropQuery(alpha, ungrouped, ungrouped.Id, true))?.Indicator);

            // A group over a header: before or after it; not over itself; above Ungrouped, which stays last.
            var trading = new SidebarDrag.DragItem.Group(ShellFix.Trading);
            Assert.Equal(new DropIndicator(DropPlacement.Before, farm.Id), list.Resolve(new DropQuery(trading, farm, farm.Id, false))?.Indicator);
            Assert.Equal(new DropIndicator(DropPlacement.After, farm.Id), list.Resolve(new DropQuery(trading, farm, farm.Id, true))?.Indicator);
            Assert.Null(list.Resolve(new DropQuery(trading, Section(model, "Trading"), ShellFix.Trading.UuidString(), true)));
            Assert.Equal(new DropIndicator(DropPlacement.Before, ungrouped.Id), list.Resolve(new DropQuery(trading, ungrouped, ungrouped.Id, true))?.Indicator);
            // A group over an account: nothing.
            Assert.Null(list.Resolve(new DropQuery(trading, bravo, ShellFix.Bravo.UuidString(), false)));

            // Anything that is not a row of this list: nothing. A file, a text, another program's data.
            Assert.Null(list.Resolve(new DropQuery("C:\\somewhere\\account.maFile", bravo, ShellFix.Bravo.UuidString(), false)));
            Assert.Null(list.Resolve(new DropQuery(new object(), farm, farm.Id, false)));
            Assert.Null(list.Resolve(new DropQuery(alpha, "not a row", "x", false)));
            Assert.Null(list.Resolve(new DropQuery(alpha, null, "x", false)));

            // The kit's controller asks the list, and the list's drag state follows the controller.
            var controller = list.ReorderController;
            controller.Begin(alpha);
            Assert.Equal(alpha, list.Drag.Item);
            Assert.True(controller.Update(bravo, ShellFix.Bravo.UuidString(), 40, 56));
            Assert.Equal(new SidebarDrag.DropIndicator.After(ShellFix.Bravo.UuidString()), list.Drag.Indicator);
            Assert.True(controller.Update(bravo, ShellFix.Bravo.UuidString(), 10, 56));
            Assert.Equal(new SidebarDrag.DropIndicator.Before(ShellFix.Bravo.UuidString()), list.Drag.Indicator);
            // The header under the drag is tinted (the kit marks the element the pointer is over).
            var slot = ShellFix.In<Border>(Header(host, "Farm"), "Slot");
            Assert.True(controller.Update(farm, farm.Id, 10, 30, slot));
            Assert.Equal(new SidebarDrag.DropIndicator.Into(farm.Id), list.Drag.Indicator);
            host.Drain();
            Assert.True(DragReorder.GetIsDropInto(slot));
            _ = host.SavePng(ShellFix.Pictures, "list-drag-into-group");
            controller.Finish();
            host.Drain();
            Assert.Null(list.Drag.Item);
            Assert.Null(list.Drag.Indicator);
            Assert.False(DragReorder.GetIsDropInto(ShellFix.In<Border>(Header(host, "Farm"), "Slot")));

            // A partial list has no order to change: searching, Favorites, Ungrouped, Archived, Deleted.
            host.Type("SearchField", "trader");
            Assert.False(list.ReorderController.IsEnabled);
            Assert.Null(list.Resolve(new DropQuery(alpha, bravo, ShellFix.Bravo.UuidString(), false)));
            Assert.Null(Row(host, ShellFix.Alpha).ReorderItem);
            Assert.Null(Row(host, ShellFix.Alpha).ReorderKey);
            Assert.Null(Header(host, "Trading").ReorderItem);
            Assert.Null(Header(host, "Trading").ReorderKey);
            host.Type("SearchField", "");
            Assert.NotNull(Row(host, ShellFix.Alpha).ReorderItem);
            foreach (var filter in new VaultModel.ListFilter[]
                     {
                         new VaultModel.ListFilter.Favorites(), new VaultModel.ListFilter.Ungrouped(),
                         new VaultModel.ListFilter.Archived(), new VaultModel.ListFilter.Deleted(),
                     })
            {
                model.ShowList(filter);
                host.Drain();
                Assert.False(list.ReorderController.IsEnabled);
                Assert.Null(list.Resolve(new DropQuery(alpha, bravo, ShellFix.Bravo.UuidString(), false)));
            }
            // A group's own list can be reordered.
            model.ShowList(new VaultModel.ListFilter.Group(ShellFix.Trading));
            host.Drain();
            Assert.True(list.ReorderController.IsEnabled);
            ShowAll(model);
            host.Drain();
            Assert.True(list.ReorderController.IsEnabled);
        }, width: Width, height: Tall);
    });

    [Fact]
    public void DropsMoveAccountsAndGroups() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;

            // Bravo above Alpha: the order becomes the vault's own, and the list shows it.
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Bravo), ShellFix.Find(model, ShellFix.Alpha), ShellFix.Alpha.UuidString(), false))!.Perform();
            host.Drain();
            Assert.Equal(VaultPreferencesAccountSort.Custom, model.Preferences.AccountSort);
            Assert.Equal(["[Trading 3]", "Bravo Trader", "Alpha Trader", "Charlie Trader"], Lines(host).Take(4));
            Assert.Null(list.Drag.PendingEngineMove);

            // Golf below Delta: it joins Delta's group.
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Golf), ShellFix.Find(model, ShellFix.Delta), ShellFix.Delta.UuidString(), true))!.Perform();
            host.Drain();
            Assert.Equal(ShellFix.Farm, ShellFix.Find(model, ShellFix.Golf).GroupID);
            Assert.Equal(["[Farm 3]", "Delta Farm", "Golf Solo", "Echo Farm"], Lines(host).Skip(4).Take(4));

            // Echo onto the Ungrouped header: out of its group.
            var ungrouped = Section(model, "Ungrouped");
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Echo), ungrouped, ungrouped.Id, false))!.Perform();
            host.Drain();
            Assert.Null(ShellFix.Find(model, ShellFix.Echo).GroupID);
            Assert.Equal("[Ungrouped 2]", Lines(host).First(line => line.StartsWith("[Ungrouped", StringComparison.Ordinal)));

            // Farm below Runners.
            var runners = Section(model, "Runners");
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Group(ShellFix.Farm), runners, runners.Id, true))!.Perform();
            host.Drain();
            Assert.Equal(["Trading", "Runners", "Farm"], model.Groups.Select(group => group.Name));
            Assert.Equal(["[Trading 3]", "[Runners 1]", "[Farm 2]", "[Ungrouped 2]"], Lines(host).Where(line => line.StartsWith('[')));

            // Trading onto Ungrouped: last of the groups, Ungrouped stays below.
            ungrouped = Section(model, "Ungrouped");
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Group(ShellFix.Trading), ungrouped, ungrouped.Id, false))!.Perform();
            host.Drain();
            Assert.Equal(["Runners", "Farm", "Trading"], model.Groups.Select(group => group.Name));
            Assert.Equal(["[Runners 1]", "[Farm 2]", "[Trading 3]", "[Ungrouped 2]"], Lines(host).Where(line => line.StartsWith('[')));
        }, width: Width, height: Tall);
    });

    [Fact]
    public void AMoveIntoAGroupWithEngineAccessIsConfirmedFirst() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;
            var runners = Section(model, "Runners");
            var intoRunners = new VaultModel.AccountDropTarget.Section(ShellFix.Runners);
            var besideFoxtrot = new VaultModel.AccountDropTarget.Account(ShellFix.Foxtrot, true);

            // Which moves ask: those that give the engine an account it could not read before.
            Assert.Equal(("Alpha Trader", "Runners"), list.EngineConfirmation(ShellFix.Alpha, intoRunners) is { } asked ? (asked.AccountName, asked.GroupName) : default);
            Assert.Equal(ShellFix.Alpha, list.EngineConfirmation(ShellFix.Alpha, besideFoxtrot)?.AccountID);
            Assert.Equal(besideFoxtrot, list.EngineConfirmation(ShellFix.Alpha, besideFoxtrot)?.Target);
            Assert.NotNull(list.EngineConfirmation(ShellFix.Golf, intoRunners));
            // Already in that group, into a group without access, out of every group, an unknown account: no question.
            Assert.Null(list.EngineConfirmation(ShellFix.Foxtrot, intoRunners));
            Assert.Null(list.EngineConfirmation(ShellFix.Alpha, new VaultModel.AccountDropTarget.Section(ShellFix.Farm)));
            Assert.Null(list.EngineConfirmation(ShellFix.Foxtrot, new VaultModel.AccountDropTarget.Section(null)));
            Assert.Null(list.EngineConfirmation(ShellFix.Alpha, new VaultModel.AccountDropTarget.Account(ShellFix.Delta, false)));
            Assert.Null(list.EngineConfirmation(ShellFix.Id(999), intoRunners));

            // The drop asks and moves nothing yet.
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Alpha), runners, runners.Id, false))!.Perform();
            host.Drain();
            Assert.Equal(ShellFix.Alpha, list.Drag.PendingEngineMove?.AccountID);
            Assert.Equal(ShellFix.Trading, ShellFix.Find(model, ShellFix.Alpha).GroupID);
            var alert = Assert.Single(host.OpenWindows());
            Assert.Same(host.Window, alert.Owner);
            var texts = ShellFix.Texts(alert);
            Assert.Contains("Move to a group with engine access?", texts);
            Assert.Contains("Alpha Trader will join Runners. The Manager can use accounts in this group.", texts);
            Assert.Equal(["Move", "Cancel"], ShellFix.Descendants(alert).OfType<Button>().Select(button => button.Content));
            _ = host.SavePng(ShellFix.Pictures, "list-engine-move-alert", (FrameworkElement)alert.Content);

            // Cancel: the question is over, the account stays.
            host.Click(ShellFix.ButtonTitled(alert, "Cancel"));
            Assert.Empty(host.OpenWindows());
            Assert.Null(list.Drag.PendingEngineMove);
            Assert.Equal(ShellFix.Trading, ShellFix.Find(model, ShellFix.Alpha).GroupID);
            Assert.Equal(VaultPreferencesAccountSort.Name, model.Preferences.AccountSort);

            // Move: now it happens.
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Alpha), ShellFix.Find(model, ShellFix.Foxtrot), ShellFix.Foxtrot.UuidString(), true))!.Perform();
            host.Drain();
            Assert.Equal(besideFoxtrot, list.Drag.PendingEngineMove?.Target);
            alert = Assert.Single(host.OpenWindows());
            host.Click(ShellFix.ButtonTitled(alert, "Move"));
            Assert.Empty(host.OpenWindows());
            Assert.Null(list.Drag.PendingEngineMove);
            Assert.Equal(ShellFix.Runners, ShellFix.Find(model, ShellFix.Alpha).GroupID);
            Assert.Equal(["[Runners 2]", "Foxtrot Runner", "Alpha Trader"], Lines(host).SkipWhile(line => line != "[Runners 2]").Take(3));

            // Out again needs no question. Back as it was for the second run.
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Alpha), ShellFix.Find(model, ShellFix.Bravo), ShellFix.Bravo.UuidString(), false))!.Perform();
            host.Drain();
            Assert.Empty(host.OpenWindows());
            Assert.Null(list.Drag.PendingEngineMove);
            Assert.Equal(ShellFix.Trading, ShellFix.Find(model, ShellFix.Alpha).GroupID);
            model.Preferences = model.Preferences with { AccountSort = VaultPreferencesAccountSort.Name };
            host.Drain();
        }, width: Width, height: Tall);
    });

    [Fact]
    public void AnOpenEngineQuestionClosesWithTheList() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new AccountList(), model, host =>
        {
            var list = (AccountList)host.View;
            var runners = Section(model, "Runners");
            list.Resolve(new DropQuery(new SidebarDrag.DragItem.Account(ShellFix.Alpha), runners, runners.Id, false))!.Perform();
            host.Drain();
            _ = Assert.Single(host.OpenWindows());

            // The list goes away (the vault locks, the window changes its content): the question goes with it and moves nothing.
            host.Window.Content = new Border();
            host.Drain();
            Assert.Empty(host.OpenWindows());
            Assert.Null(list.Drag.PendingEngineMove);
            Assert.Equal(ShellFix.Trading, ShellFix.Find(model, ShellFix.Alpha).GroupID);
        }, width: Width, height: Tall);
    });
}
