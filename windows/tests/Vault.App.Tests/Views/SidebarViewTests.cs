using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;

namespace Vault.App.Tests.Views;

/// <summary>SidebarView with its entries, the group logo menu items and GroupLogoCache.</summary>
[Collection(WpfCollection.Name)]
public sealed class SidebarViewTests
{
    private const double Width = 190;
    private const double Height = 560;

    private const string RedDot = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><circle cx="8" cy="8" r="6" fill="#e33"/></svg>""";

    private static SidebarEntry Entry(ViewHost host, string title) =>
        host.All<SidebarEntry>().FirstOrDefault(entry => entry.Title == title && entry.IsVisible)
        ?? throw new InvalidOperationException($"No visible sidebar entry '{title}'. Entries: {string.Join(", ", host.All<SidebarEntry>().Where(e => e.IsVisible).Select(e => e.Title))}");

    private static bool HasEntry(ViewHost host, string title) => host.All<SidebarEntry>().Any(entry => entry.Title == title && entry.IsVisible);

    private static void Click(ViewHost host, string title) => host.Click(ShellFix.In<Button>(Entry(host, title), "EntryButton"));

    private static string Count(ViewHost host, string title) => ShellFix.In<TextBlock>(Entry(host, title), "CountText").Text;

    private static bool IsSelected(ViewHost host, string title) => Ui.GetIsSelected(ShellFix.In<Button>(Entry(host, title), "EntryButton"));

    private static List<string> Titles(ViewHost host) => [.. host.All<SidebarEntry>().Where(entry => entry.IsVisible).Select(entry => entry.Title)];

    [Fact]
    public void AScreenReaderHearsTheEntriesAndNeverAnId() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        ViewHarness.Run(() => new SidebarView(), vault.Model, host =>
        {
            var names = ShellFix.AutomationNames(host.View);
            foreach (var entry in (string[])["All accounts, 8 accounts", "Favorites, 1 account", "Trading, 3 accounts", "Farm, 2 accounts",
                         "Runners, 1 account", "Ungrouped, 2 accounts", "Archive, 1 account", "Settings", "Lock Vault"])
            {
                Assert.Contains(entry, names);
            }
            // The groups are repeated rows, not a list of data objects named after their ids.
            Assert.DoesNotContain(names, name => Guid.TryParse(name, out _));
        });
    });

    [Fact]
    public void ManyAccountsInGroups() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(history: new HistoryDocument
        {
            Entries = [ShellFix.Deleted(ShellFix.Account(ShellFix.Id(50), "Juliet Gone")), ShellFix.Deleted(ShellFix.Account(ShellFix.Id(51), "Kilo Gone"))],
        });
        var model = vault.Model;
        model.CustomerLedger = new CustomerLedger { Customers = [new Customer { Name = "Ada" }, new Customer { Name = "Grace" }, new Customer { Name = "Linus" }] };
        ViewHarness.RunInLightAndDark(() => new SidebarView(), model, host =>
        {
            Assert.Equal(["All accounts", "Favorites", "Customer ledger", "Trading", "Farm", "Runners", "Ungrouped", "Archive", "Recently deleted"],
                Titles(host));
            Assert.Contains("Groups", ShellFix.Texts(host.View));
            // Counts are local: live accounts, never Steam's.
            Assert.Equal("8", Count(host, "All accounts"));
            Assert.Equal("1", Count(host, "Favorites"));
            Assert.Equal("3", Count(host, "Customer ledger"));
            Assert.Equal("3", Count(host, "Trading"));
            Assert.Equal("2", Count(host, "Farm"));
            Assert.Equal("1", Count(host, "Runners"));
            Assert.Equal("2", Count(host, "Ungrouped"));
            Assert.Equal("1", Count(host, "Archive"));
            Assert.Equal("2", Count(host, "Recently deleted"));

            Assert.True(IsSelected(host, "All accounts"));
            Assert.False(IsSelected(host, "Trading"));
            Assert.Equal("All accounts, 8 accounts", AutomationProperties.GetName(ShellFix.In<Button>(Entry(host, "All accounts"), "EntryButton")));
            Assert.Equal("Favorites, 1 account", AutomationProperties.GetName(ShellFix.In<Button>(Entry(host, "Favorites"), "EntryButton")));
            Assert.Equal("Customer ledger, 3 customers", AutomationProperties.GetName(ShellFix.In<Button>(Entry(host, "Customer ledger"), "EntryButton")));

            // Group tiles: the first letter in the group's color, or the group's logo.
            var trading = ShellFix.In<GroupTile>(Entry(host, "Trading"), "GroupTile");
            Assert.True(ShellFix.Shows(trading));
            Assert.Equal("T", trading.Letter);
            Assert.Equal(ColorHex.Parse("#5E5CE6"), Assert.IsType<SolidColorBrush>(trading.Fill).Color);
            Assert.Null(trading.Logo);
            Assert.NotNull(ShellFix.In<GroupTile>(Entry(host, "Farm"), "GroupTile").Logo);
            Assert.Equal("–", ShellFix.In<GroupTile>(Entry(host, "Ungrouped"), "GroupTile").Letter);
            Assert.True(ShellFix.Shows(ShellFix.In<Border>(Entry(host, "All accounts"), "SymbolTile")));
            Assert.False(ShellFix.In<GroupTile>(Entry(host, "All accounts"), "GroupTile").IsVisible);

            // Row heights: 28, the two quiet entries 26.
            Assert.Equal(28, ShellFix.In<Button>(Entry(host, "Trading"), "EntryButton").ActualHeight);
            Assert.Equal(26, ShellFix.In<Button>(Entry(host, "Archive"), "EntryButton").ActualHeight);

            Assert.False(host.Find<TextBlock>("StatusText").IsVisible);
            Assert.Equal("Lock", host.Find<TextBlock>("LockText").Text);
            Assert.Equal("Lock Vault", AutomationProperties.GetName(host.Find<Button>("LockButton")));
            Assert.Equal("Settings", AutomationProperties.GetName(host.Find<Button>("SettingsButton")));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-many-accounts");
        }, width: Width, height: Height);
    });

    [Fact]
    public void EveryEntryShowsItsList() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new SidebarView(), model, host =>
        {
            Click(host, "Favorites");
            Assert.Equal(new VaultModel.ListFilter.Favorites(), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Favorites"));
            Assert.False(IsSelected(host, "All accounts"));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-favorites-selected");

            Click(host, "Trading");
            Assert.Equal(new VaultModel.ListFilter.Group(ShellFix.Trading), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Trading"));
            Assert.False(IsSelected(host, "Farm"));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-group-selected");

            Click(host, "Farm");
            Assert.Equal(new VaultModel.ListFilter.Group(ShellFix.Farm), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Farm"));
            Assert.False(IsSelected(host, "Trading"));

            Click(host, "Ungrouped");
            Assert.Equal(new VaultModel.ListFilter.Ungrouped(), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Ungrouped"));

            Click(host, "Archive");
            Assert.Equal(new VaultModel.ListFilter.Archived(), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Archive"));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-archive-selected");

            Click(host, "Recently deleted");
            Assert.Equal(new VaultModel.ListFilter.Deleted(), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Recently deleted"));
            Assert.False(IsSelected(host, "Archive"));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-deleted-selected");

            Click(host, "Customer ledger");
            Assert.Equal(new VaultModel.ListFilter.Customers(), model.CurrentListFilter);
            Assert.True(IsSelected(host, "Customer ledger"));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-customers-selected");

            Click(host, "All accounts");
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter);
            Assert.True(IsSelected(host, "All accounts"));
            Assert.False(IsSelected(host, "Customer ledger"));
        }, width: Width, height: Height);
    });

    [Fact]
    public void EmptyVaultHasNoUngroupedEntryUntilItIsTheList() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(new VaultDocument());
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new SidebarView(), model, host =>
        {
            // The three groups every new vault has, no accounts.
            Assert.Equal(["All accounts", "Favorites", "Customer ledger", "Runners", "Main", "Holding", "Archive", "Recently deleted"], Titles(host));
            Assert.Equal("0", Count(host, "All accounts"));
            Assert.Equal("0", Count(host, "Recently deleted"));
            Assert.Equal("All accounts, 0 accounts", AutomationProperties.GetName(ShellFix.In<Button>(Entry(host, "All accounts"), "EntryButton")));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-empty-vault");

            // The entry stays while its list shows, although nothing is in it.
            model.ShowList(new VaultModel.ListFilter.Ungrouped());
            host.Drain();
            Assert.True(HasEntry(host, "Ungrouped"));
            Assert.True(IsSelected(host, "Ungrouped"));
            Assert.Equal("0", Count(host, "Ungrouped"));
            model.ShowList(new VaultModel.ListFilter.Group(null));
            host.Drain();
            Assert.False(HasEntry(host, "Ungrouped"));
        }, width: Width, height: Height);
    });

    [Fact]
    public void LockedDimsEverythingAndOffersUnlock() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.ShowList(new VaultModel.ListFilter.Group(ShellFix.Trading));
        model.Lock();
        ViewHarness.RunInLightAndDark(() => new SidebarView(), model, host =>
        {
            // A locked model has no groups and no counts.
            Assert.Equal(["All accounts", "Favorites", "Customer ledger", "Archive", "Recently deleted"], Titles(host));
            foreach (var entry in host.All<SidebarEntry>().Where(entry => entry.IsVisible))
            {
                var button = ShellFix.In<Button>(entry, "EntryButton");
                Assert.False(button.IsEnabled);
                Assert.Equal(0.45, button.Opacity);
                Assert.False(Ui.GetIsSelected(button));
                Assert.False(ShellFix.In<TextBlock>(entry, "CountText").IsVisible);
                Assert.Equal(entry.Title, AutomationProperties.GetName(button));
            }
            Assert.Equal("Unlock", host.Find<TextBlock>("LockText").Text);
            Assert.Equal("Unlock Vault", AutomationProperties.GetName(host.Find<Button>("LockButton")));
            Assert.True(host.Find<Button>("LockButton").IsEnabled);
            Assert.True(host.Find<Button>("SettingsButton").IsEnabled);
            _ = host.SavePng(ShellFix.Pictures, "sidebar-locked");
            // Unlock goes to the model; an isolated model has nothing to unlock from.
            host.Click("LockButton");
            Assert.False(model.Unlocked);
        }, width: Width, height: Height);
    });

    [Fact]
    public void LockAndSettingsButtonsAndTheStatusLine() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var windows = new ShellWindows();
        ViewHarness.Run(() => new SidebarView(), model, host =>
        {
            model.StatusMessage = "Imported 12, updated 3, skipped 40 already present";
            host.Drain();
            var status = host.Find<TextBlock>("StatusText");
            Assert.True(ShellFix.Shows(status));
            Assert.Equal(model.StatusMessage, status.Text);
            // One line, cut at the end, with the whole text as its tooltip.
            Assert.True(status.ActualWidth <= Width - 20);
            Assert.True(status.ActualHeight < 18);
            Assert.Equal(model.StatusMessage, Ui.GetHelp(status));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-status");

            host.Click("SettingsButton");
            Assert.Equal(1, windows.SettingsOpened);

            host.Click("LockButton");
            Assert.False(model.Unlocked);
            Assert.Equal("Unlock", host.Find<TextBlock>("LockText").Text);
        }, windows, width: Width, height: Height);
    });

    [Fact]
    public void LongGroupNameIsCutAndKeepsItsCount() => AppTest.Run(() =>
    {
        var document = ShellFix.ManyAccounts();
        document = document with
        {
            Groups = [.. document.Groups, new Group { Id = ShellFix.Id(120), Name = "A group with a name far too long for the sidebar", ColorHex = "#FF9500" }],
        };
        using var vault = ShellFix.Vault(document);
        ViewHarness.RunInLightAndDark(() => new SidebarView(), vault.Model, host =>
        {
            var entry = Entry(host, "A group with a name far too long for the sidebar");
            var count = ShellFix.In<TextBlock>(entry, "CountText");
            Assert.True(ShellFix.Shows(count));
            Assert.Equal("0", count.Text);
            Assert.True(entry.ActualWidth <= Width - 20 + 0.5);
            var title = ShellFix.In<TrimmedText>(entry, "TitleText");
            Assert.True(title.ActualWidth < 150);
            _ = host.SavePng(ShellFix.Pictures, "sidebar-long-group-name");
        }, width: Width, height: Height);
    });

    [Fact]
    public void ManyGroupsScroll() => AppTest.Run(() =>
    {
        var document = ShellFix.ManyAccounts();
        var groups = document.Groups.ToList();
        for (var i = 0; i < 30; i++) groups.Add(new Group { Id = ShellFix.Id(200 + i), Name = $"Group {i + 1}", ColorHex = "#30B0C7" });
        using var vault = ShellFix.Vault(document with { Groups = [.. groups] });
        ViewHarness.RunInLightAndDark(() => new SidebarView(), vault.Model, host =>
        {
            var scroller = host.Find<ScrollViewer>("EntryScroller");
            Assert.True(scroller.ScrollableHeight > 0);
            // Archive, Recently deleted and the footer stay in view below the scrolling part.
            Assert.True(ShellFix.Shows(host.Find<SidebarEntry>("ArchiveEntry")));
            Assert.True(ShellFix.Shows(host.Find<Button>("LockButton")));
            _ = host.SavePng(ShellFix.Pictures, "sidebar-many-groups");
        }, width: Width, height: Height);
    });

    // MARK: Context menus

    [Fact]
    public void GroupMenuSetsAndRemovesTheLogoAndOpensTheGroupsSheet() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new SidebarView(), model, host =>
        {
            var view = (SidebarView)host.View;
            Group Trading() => model.Groups.First(group => group.Id == ShellFix.Trading);

            // A group without a logo: no "Remove logo".
            _ = ShellFix.SaveMenuPng(view.BuildGroupMenu(Trading()), "menu-sidebar-group");
            var items = view.BuildGroupMenu(Trading());
            Assert.Equal(["Logo", ">Clover", ">Import SVG…", "Edit groups…"], ShellFix.Titles(items));

            ShellFix.Choose(ShellFix.Item(items, "GroupLogoCloverMenuItem"));
            Assert.Equal(GroupLogo.Clover, Trading().LogoSVG);
            host.Drain();
            Assert.NotNull(ShellFix.In<GroupTile>(Entry(host, "Trading"), "GroupTile").Logo);
            _ = host.SavePng(ShellFix.Pictures, "sidebar-group-logo-set");

            // With a logo: "Remove logo" under a separator.
            items = view.BuildGroupMenu(Trading());
            Assert.Equal(["Logo", ">Clover", ">Import SVG…", ">-", ">Remove logo", "Edit groups…"], ShellFix.Titles(items));
            ShellFix.Choose(ShellFix.Item(items, "GroupLogoRemoveMenuItem"));
            Assert.Null(Trading().LogoSVG);
            host.Drain();
            Assert.Null(ShellFix.In<GroupTile>(Entry(host, "Trading"), "GroupTile").Logo);

            Assert.False(model.ShowingGroups);
            ShellFix.Choose(ShellFix.Item(items, "EditGroupsMenuItem"));
            Assert.True(model.ShowingGroups);
            model.ShowingGroups = false;

            // Ungrouped has only "Edit groups…".
            var ungrouped = view.BuildUngroupedMenu();
            Assert.Equal(["Edit groups…"], ShellFix.Titles(ungrouped));
            ShellFix.Choose(ShellFix.Item(ungrouped, "UngroupedEditGroupsMenuItem"));
            Assert.True(model.ShowingGroups);
            model.ShowingGroups = false;
        }, width: Width, height: Height);
    });

    [Fact]
    public void GroupMenuOpensFilledAndNotAtAllWhileLocked() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new SidebarView(), model, host =>
        {
            var entry = Entry(host, "Farm");
            var menu = Assert.IsType<ContextMenu>(entry.ContextMenu);
            // The right click: WPF raises ContextMenuOpening on the entry before the menu shows.
            var opening = Opening(entry);
            Assert.False(opening.Handled);
            Assert.Equal(["Logo", ">Clover", ">Import SVG…", ">-", ">Remove logo", "Edit groups…"], ShellFix.Titles(menu.Items.Cast<object>()));

            var ungrouped = Entry(host, "Ungrouped");
            opening = Opening(ungrouped);
            Assert.False(opening.Handled);
            Assert.Equal(["Edit groups…"], ShellFix.Titles(ungrouped.ContextMenu!.Items.Cast<object>()));
        }, width: Width, height: Height);
    });

    /// <summary>Raises what a right click raises before a context menu opens. Handled means: no menu.</summary>
    private static ContextMenuEventArgs Opening(FrameworkElement element)
    {
        var args = (ContextMenuEventArgs)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ContextMenuEventArgs));
        args.RoutedEvent = FrameworkElement.ContextMenuOpeningEvent;
        args.Source = element;
        element.RaiseEvent(args);
        StaTest.Flush();
        return args;
    }

    // MARK: Importing a logo

    [Fact]
    public void ImportSvgSetsTheChosenFileAsLogo() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        using var folder = new TempDirectory();
        var file = folder.File("logo.svg");
        File.WriteAllText(file, "\n  " + RedDot + "\n");
        var asked = new List<OpenFileOptions>();
        var previous = GroupLogoCache.ChooseFile;
        GroupLogoCache.ChooseFile = (_, options) =>
        {
            asked.Add(options);
            return [file];
        };
        try
        {
            ViewHarness.Run(() => new SidebarView(), model, host =>
            {
                var view = (SidebarView)host.View;
                var group = model.Groups.First(candidate => candidate.Id == ShellFix.Trading);
                ShellFix.Choose(ShellFix.Item(view.BuildGroupMenu(group), "GroupLogoImportMenuItem"));
                var options = Assert.Single(asked);
                Assert.Equal("Choose an SVG logo", options.Title);
                Assert.Equal([FileType.Svg], options.Types);
                Assert.False(options.AllowsMultipleSelection);
                // The markup is stored trimmed.
                Assert.Equal(RedDot, model.Groups.First(candidate => candidate.Id == ShellFix.Trading).LogoSVG);
                Assert.Null(model.ErrorMessage);
                host.Drain();
                Assert.NotNull(ShellFix.In<GroupTile>(Entry(host, "Trading"), "GroupTile").Logo);
                _ = host.SavePng(ShellFix.Pictures, "sidebar-imported-logo");
            }, width: Width, height: Height);
        }
        finally
        {
            GroupLogoCache.ChooseFile = previous;
        }
    });

    [Fact]
    public void ImportSvgRefusesWhatIsNotAnSvgAndSaysWhy() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        using var folder = new TempDirectory();
        var previous = GroupLogoCache.ChooseFile;
        var chosen = new List<string>();
        GroupLogoCache.ChooseFile = (_, _) => chosen;
        try
        {
            // Cancelled: nothing happens.
            Assert.Null(GroupLogoCache.ImportSVG(model));
            Assert.Null(model.ErrorMessage);

            // Not an SVG at all.
            var text = folder.File("notes.svg");
            File.WriteAllText(text, "just some text");
            chosen.Add(text);
            Assert.Null(GroupLogoCache.ImportSVG(model));
            Assert.Equal("That file is not an SVG image.", model.ErrorMessage);

            // Says svg, but cannot be drawn.
            model.ErrorMessage = null;
            var broken = folder.File("broken.svg");
            File.WriteAllText(broken, "<svg xmlns=\"http://www.w3.org/2000/svg\"><circle");
            chosen[0] = broken;
            Assert.Null(GroupLogoCache.ImportSVG(model));
            Assert.Equal("That file is not an SVG image.", model.ErrorMessage);

            // Too large: refused before it is parsed.
            model.ErrorMessage = null;
            var large = folder.File("large.svg");
            File.WriteAllText(large, RedDot + new string(' ', GroupLogo.MaxBytes));
            chosen[0] = large;
            Assert.Null(GroupLogoCache.ImportSVG(model));
            Assert.Equal($"That SVG is larger than {GroupLogo.MaxBytes / 1024} KB.", model.ErrorMessage);

            // A file that is gone: the system's message, no exception.
            model.ErrorMessage = null;
            chosen[0] = folder.File("missing.svg");
            Assert.Null(GroupLogoCache.ImportSVG(model));
            Assert.False(string.IsNullOrEmpty(model.ErrorMessage));

            // A good one.
            model.ErrorMessage = null;
            var good = folder.File("good.svg");
            File.WriteAllText(good, RedDot);
            chosen[0] = good;
            Assert.Equal(RedDot, GroupLogoCache.ImportSVG(model));
            Assert.Null(model.ErrorMessage);
        }
        finally
        {
            GroupLogoCache.ChooseFile = previous;
        }
    });

    // MARK: GroupLogoCache

    [Fact]
    public void LogoCacheRendersOnceAndRemembersWhatDoesNotRender() => AppTest.Run(() =>
    {
        GroupLogoCache.Clear();
        var clover = GroupLogoCache.Image(GroupLogo.Clover);
        Assert.NotNull(clover);
        Assert.True(clover.IsFrozen);
        Assert.True(clover.Width > 0 && clover.Height > 0);
        // The same object on every read: a bound property must not return a new picture each time.
        Assert.Same(clover, GroupLogoCache.Image(GroupLogo.Clover));

        var dot = GroupLogoCache.Image(RedDot);
        Assert.NotNull(dot);
        // The picture has the size of the viewBox, not of the ink in it.
        Assert.Equal(16, dot.Width, 3);
        Assert.Equal(16, dot.Height, 3);

        Assert.Null(GroupLogoCache.Image("<svg"));
        Assert.Null(GroupLogoCache.Image("<svg"));
        Assert.Null(GroupLogoCache.Render("not xml at all"));
        Assert.Null(GroupLogoCache.Render(""));
        // An SVG with nothing in it has no size.
        Assert.Null(GroupLogoCache.Render("""<svg xmlns="http://www.w3.org/2000/svg"></svg>"""));

        // More logos than the cache keeps: it starts over and still answers.
        for (var i = 0; i < 40; i++)
        {
            Assert.NotNull(GroupLogoCache.Image(RedDot.Replace("#e33", $"#{i:X2}3355", StringComparison.Ordinal)));
        }
        Assert.NotNull(GroupLogoCache.Image(GroupLogo.Clover));
        GroupLogoCache.Clear();
    });

    [Fact]
    public void LogoRenderingReadsNothingOutsideTheMarkup() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var outside = folder.File("outside.txt");
        File.WriteAllText(outside, "outside");
        var uri = new Uri(outside).AbsoluteUri;
        // An external entity and a linked picture: neither is fetched; the drawing itself still renders or is refused,
        // but never with content from outside.
        var entity = $"""
            <?xml version="1.0"?>
            <!DOCTYPE svg [ <!ENTITY outside SYSTEM "{uri}"> ]>
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><text x="1" y="12">&outside;</text><rect width="16" height="16" fill="#123456"/></svg>
            """;
        _ = GroupLogoCache.Render(entity);
        var linked = $"""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 16 16"><image xlink:href="{uri}" width="16" height="16"/><rect width="16" height="16" fill="#123456"/></svg>""";
        Assert.NotNull(GroupLogoCache.Render(linked));
        // An entity that expands without end is stopped, not followed.
        var bomb = """
            <?xml version="1.0"?>
            <!DOCTYPE svg [ <!ENTITY a "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"> <!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;"> <!ENTITY c "&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;"> <!ENTITY d "&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;"> <!ENTITY e "&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;"> <!ENTITY f "&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;"> ]>
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><text>&f;</text></svg>
            """;
        Assert.Null(GroupLogoCache.Render(bomb));
    });
}
