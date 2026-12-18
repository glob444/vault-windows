using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.ConfirmTestSupport;

namespace Vault.App.Tests.Views;

/// <summary>
/// AccountDetailsView and the private views of UtilitiesView.swift (AccountUtilitiesView, ExpanderReviewView,
/// GroupsManagerView), and AccountConfirmationsWindow. The backpack helper is never started: the view's
/// requirement check, inspect, use and cancel go to recording fakes.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class AccountDetailsViewTests
{
    private sealed class FakeBackpack
    {
        public List<Guid> Inspected { get; } = [];
        public List<(Guid AccountID, List<string> AssetIDs, int Slots)> Used { get; } = [];
        public List<Guid> Cancelled { get; } = [];
        public bool HelperAvailable { get; set; } = true;

        public AccountUtilitiesView View(Account account) => new()
        {
            Account = account,
            RequirementsFor = a => new BackpackRequirements(a, HelperAvailable),
            InspectAction = Inspected.Add,
            UseExpandersAction = (id, assets, slots) => Used.Add((id, [.. assets], slots)),
            CancelAction = Cancelled.Add,
        };
    }

    /// <summary>The Swift render test's account: "Sample account", login "sample", SteamID 76561198000000000.</summary>
    private static Account Sample() => TestVault.Account("Sample account", "sample", guard: true) with
    {
        Password = "hunter2",
        SteamID = "76561198000000000",
    };

    /// <summary>The Swift render test's snapshot: 120 items, Premium, expanders 101 to 105.</summary>
    private static BackpackSnapshot Snapshot(int slots, int expanders = 5) => new()
    {
        SteamID = "76561198000000000",
        Slots = slots,
        Occupied = 120,
        Premium = true,
        Expanders = [.. Enumerable.Range(101, expanders).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))],
    };

    private static TestVault Vault(params Account[] accounts) => new(new VaultDocument { Accounts = [.. accounts] });

    private static void SetBackpack(TestVault vault, Guid id, BackpackUtilityState state) =>
        vault.Model.Backpacks = vault.Model.Backpacks.SetItem(id, state);

    private static bool Shows(ViewHost host, string name) => host.Find<FrameworkElement>(name).IsVisible;

    // MARK: AccountUtilitiesView

    [Fact]
    public void BeforeACheckTheCardSaysTheDetailsAreSavedAndChecks() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.True(Shows(host, "NotCheckedPanel"));
            Assert.Contains("Backpack not checked yet.", Texts(host.View));
            Assert.False(Shows(host, "SnapshotPanel"));
            Assert.False(Shows(host, "RequirementsPanel"));
            var inspect = host.Find<Button>("InspectButton");
            Assert.Equal("Check backpack", inspect.Content);
            host.SavePng(Pictures, "utilities-not-checked");
            host.Click(inspect);
            Assert.Equal(account.Id, Assert.Single(backpack.Inspected));
            backpack.Inspected.Clear();
        }, width: 560, height: 1100);
    });

    [Fact]
    public void MissingDetailsAreListedAndTheCheckIsUnavailable() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Bare account", "bare");
        using var vault = Vault(account);
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            var requirements = new BackpackRequirements(account);
            Assert.True(Shows(host, "RequirementsPanel"));
            Assert.Equal(requirements.IssueSummary, host.Find<TextBlock>("IssueText").Text);
            Assert.Equal(requirements.AvailableSummary, host.Find<TextBlock>("AvailableText").Text);
            Assert.False(host.Find<Button>("InspectButton").IsEnabled);
            Assert.True(Shows(host, "UnavailableText"));
            Assert.False(Shows(host, "NotCheckedPanel"));
            Assert.False(host.Find<Button>("CopySteamIDButton").IsEnabled);
            host.SavePng(Pictures, "utilities-requirements-missing");
        }, width: 560, height: 1100);
    });

    [Fact]
    public void ThePickerAt300SlotsChoosesAnAmountAndReviewsIt() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState { Snapshot = Snapshot(300), CheckedAt = DateTimeOffset.Now });
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.Equal("300", host.Find<TextBlock>("CapacityValue").Text);
            Assert.Equal("180", host.Find<TextBlock>("FreeSlotsValue").Text);
            Assert.Equal("5", host.Find<TextBlock>("ExpandersValue").Text);
            Assert.Equal("120 items · Premium account", host.Find<TextBlock>("UsageLabel").Text);
            Assert.Equal("+100 slots", host.Find<TextBlock>("AddedSlotsLabel").Text);
            Assert.Equal("Uses one owned expander", host.Find<TextBlock>("UsesLabel").Text);
            Assert.Equal("of 5", host.Find<TextBlock>("OfUsableLabel").Text);
            Assert.False(Shows(host, "LimitLabel"));
            Assert.Equal("Refresh", host.Find<Button>("InspectButton").Content);
            host.SavePng(Pictures, "utilities-picker-300");

            host.Type("AmountField", "3");
            Assert.Equal("+300 slots", host.Find<TextBlock>("AddedSlotsLabel").Text);
            Assert.Equal("Uses 3 owned expanders", host.Find<TextBlock>("UsesLabel").Text);
            // Only two digits stay, and the amount never passes what is usable.
            host.Type("AmountField", "a12345");
            Assert.Equal("12", host.Find<TextBox>("AmountField").Text);
            Assert.Equal("+500 slots", host.Find<TextBlock>("AddedSlotsLabel").Text);
            host.Type("AmountField", "2");

            host.Click("ReviewButton");
            var sheet = SheetHost.Current(host.Window) ?? throw new InvalidOperationException("No review sheet.");
            var review = Assert.IsType<ExpanderReviewView>(sheet.Content);
            Assert.Equal("Use 2 backpack expanders?", FindIn<TextBlock>(review, "TitleText").Text);
            Assert.Equal("Use 2 expanders", FindIn<Button>(review, "UseButton").Content);
            host.Click(FindIn<Button>(review, "UseButton"));
            var used = Assert.Single(backpack.Used);
            Assert.Equal(account.Id, used.AccountID);
            Assert.Equal(["101", "102"], used.AssetIDs);
            Assert.Equal(300, used.Slots);
            Assert.False(HasAlert(host.Window));
            backpack.Used.Clear();
        }, width: 560, height: 1100);
    });

    [Fact]
    public void AllUsableUsesEveryExpanderThatAddsCapacity() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState { Snapshot = Snapshot(3800), CheckedAt = DateTimeOffset.Now });
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.Equal("3 more would pass the 4,000-slot limit, so Vault leaves them unused.", host.Find<TextBlock>("LimitLabel").Text);
            var modes = host.Find<ListBox>("AmountMode");
            Assert.Equal(["Specific amount", "All 2"], modes.Items.Cast<string>());
            host.SavePng(Pictures, "utilities-picker-3800");
            modes.SelectedIndex = 1;
            host.Drain();
            Assert.Equal("+200 slots", host.Find<TextBlock>("AddedSlotsLabel").Text);
            host.Click("ReviewButton");
            var review = (ExpanderReviewView)SheetHost.Current(host.Window)!.Content;
            Assert.Equal("4000 slots", FindIn<TextBlock>(review, "ToSlotsText").Text);
            host.Click(FindIn<Button>(review, "CancelButton"));
            Assert.False(HasAlert(host.Window));
            Assert.Empty(backpack.Used);
        }, width: 560, height: 1100);
    });

    [Fact]
    public void AFullBackpackSaysItIsAtTheMaximum() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState { Snapshot = Snapshot(4000), CheckedAt = DateTimeOffset.Now });
        var backpack = new FakeBackpack();
        ViewHarness.Run(() => backpack.View(account), vault.Model, host =>
        {
            Assert.True(Shows(host, "MaximumText"));
            Assert.False(Shows(host, "ExpanderPicker"));
            Assert.False(Shows(host, "NoExpandersText"));
        }, width: 560, height: 1100);
    });

    [Fact]
    public void ABackpackWithoutExpandersSaysSo() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState { Snapshot = Snapshot(1200, expanders: 0), CheckedAt = DateTimeOffset.Now });
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.True(Shows(host, "NoExpandersText"));
            Assert.False(Shows(host, "ExpanderPicker"));
            host.SavePng(Pictures, "utilities-no-expanders");
        }, width: 560, height: 1100);
    });

    [Fact]
    public void WhileTheHelperWorksNothingLooksFinished() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState
        {
            Snapshot = Snapshot(300),
            CheckedAt = DateTimeOffset.Now,
            Busy = true,
            Phase = "Reading the backpack…",
        });
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.True(Shows(host, "BusyRow"));
            Assert.Equal("Reading the backpack…", host.Find<TextBlock>("PhaseText").Text);
            Assert.False(Shows(host, "IdleRow"));
            Assert.False(Shows(host, "ExpanderPicker"));
            Assert.False(Shows(host, "MaximumText"));
            Assert.False(Shows(host, "MessageRow"));
            host.SavePng(Pictures, "utilities-checking");
            host.Click("CancelButton");
            Assert.Equal(account.Id, Assert.Single(backpack.Cancelled));
            backpack.Cancelled.Clear();
        }, width: 560, height: 1100);
    });

    [Fact]
    public void UsingExpandersCannotBeCancelledHalfway() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState
        {
            Snapshot = Snapshot(300),
            Busy = true,
            UsingItem = true,
            UseTotal = 3,
            UsedCount = 1,
            Phase = "Using expander 2 of 3…",
        });
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.Equal("Using expander 2 of 3…", host.Find<TextBlock>("PhaseText").Text);
            Assert.False(Shows(host, "CancelButton"));
            Assert.False(Shows(host, "InspectButton"));
            host.SavePng(Pictures, "utilities-using");
        }, width: 560, height: 1100);
    });

    [Fact]
    public void TheResultMessageShows() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        SetBackpack(vault, account.Id, new BackpackUtilityState
        {
            Snapshot = Snapshot(500, expanders: 3),
            CheckedAt = DateTimeOffset.Now,
            Message = "All 2 expanders used. Backpack now has 500 slots.",
            Succeeded = true,
        });
        var backpack = new FakeBackpack();
        ViewHarness.RunInLightAndDark(() => backpack.View(account), vault.Model, host =>
        {
            Assert.True(Shows(host, "MessageRow"));
            Assert.Equal("All 2 expanders used. Backpack now has 500 slots.", host.Find<TextBlock>("MessageText").Text);
            host.SavePng(Pictures, "utilities-used");
        }, width: 560, height: 1100);
    });

    [Fact]
    public void TheCopyLinksCopyTheAccountsDetails() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        var backpack = new FakeBackpack();
        ViewHarness.Run(() => backpack.View(account), vault.Model, host =>
        {
            host.Click("CopyLoginButton");
            Assert.Equal("sample", vault.Pasteboard.ReadString());
            host.Click("CopyPasswordButton");
            Assert.Equal("hunter2", vault.Pasteboard.ReadString());
            host.Click("CopySteamIDButton");
            Assert.Equal("76561198000000000", vault.Pasteboard.ReadString());
            host.Click("CopyGuardCodeButton");
            Assert.Equal(vault.Model.Code(account), vault.Pasteboard.ReadString());
        }, width: 560, height: 1100);
    });

    // MARK: ExpanderReviewView

    [Fact]
    public void TheReviewSheetShowsTheSlotsBeforeAndAfter() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        var used = 0;
        ViewHarness.RunInLightAndDark(() => new ExpanderReviewView
        {
            Account = account,
            Review = new ExpanderReview(account.Id, ["101", "102", "103"], 300),
            Use = () => used++,
        }, vault.Model, host =>
        {
            Assert.Equal("Use 3 backpack expanders?", host.Find<TextBlock>("TitleText").Text);
            Assert.Equal("Sample account", host.Find<TextBlock>("AccountNameText").Text);
            Assert.Equal("300", host.Find<TextBlock>("FromSlotsText").Text);
            Assert.Equal("600 slots", host.Find<TextBlock>("ToSlotsText").Text);
            var use = host.Find<Button>("UseButton");
            Assert.False(use.IsDefault);
            Assert.True(host.Find<Button>("CancelButton").IsCancel);
            host.SavePng(Pictures, "review-3");
            host.Click(use);
            Assert.Equal(1, used);
            used = 0;
        });
    });

    [Fact]
    public void TheReviewOfOneExpanderSpeaksOfOne() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        ViewHarness.Run(() => new ExpanderReviewView { Account = account, Review = new ExpanderReview(account.Id, ["101"], 3950) }, vault.Model, host =>
        {
            Assert.Equal("Use one backpack expander?", host.Find<TextBlock>("TitleText").Text);
            Assert.Equal("4000 slots", host.Find<TextBlock>("ToSlotsText").Text);
            Assert.Equal("Use one expander", host.Find<Button>("UseButton").Content);
        });
    });

    // MARK: AccountDetailsView

    [Fact]
    public void TheTabsSwitchSectionsAndANewAccountGoesBackToItsInformation() => AppTest.Run(() =>
    {
        var first = Sample();
        var second = TestVault.Account("Second account", "second");
        using var vault = Vault(first, second);
        ViewHarness.Run(() => new AccountDetailsView { Account = first }, vault.Model, host =>
        {
            var view = (AccountDetailsView)host.View;
            Assert.Equal("account", view.ShownSection);
            Assert.Single(host.All<AccountEditor>());

            foreach (var (tag, type) in new[] { ("utilities", typeof(AccountUtilitiesView)), ("network", typeof(ProxySettingsPane)), ("history", typeof(AccountHistoryView)), ("groups", typeof(GroupsManagerView)) })
            {
                var tabs = host.All<ListBox>().Single(list => System.Windows.Automation.AutomationProperties.GetName(list) == "Account details sections");
                Assert.Equal(["Account information", "Utilities", "Network", "History", "Groups"], tabs.Items.Cast<AccountDetailsView.DetailsTab>().Select(t => t.Title));
                tabs.SelectedValue = tag;
                host.Drain();
                Assert.Equal(tag, view.ShownSection);
                Assert.Single(host.All<FrameworkElement>(), element => element.GetType() == type);
                Assert.Empty(host.All<AccountEditor>());
            }

            // Groups stays when another account is chosen; any other section goes back to the account's information.
            view.Account = second;
            host.Drain();
            Assert.Equal("groups", view.ShownSection);
            var bar = host.All<ListBox>().Single(list => System.Windows.Automation.AutomationProperties.GetName(list) == "Account details sections");
            bar.SelectedValue = "utilities";
            host.Drain();
            view.Account = first;
            host.Drain();
            Assert.Equal("account", view.ShownSection);
            Assert.Single(host.All<AccountEditor>());
        }, width: 720, height: 900);
    });

    [Fact]
    public void EachSectionRenders() => AppTest.Run(() =>
    {
        var account = Sample();
        using var vault = Vault(account);
        foreach (var tag in new[] { "utilities", "network", "groups" })
        {
            ViewHarness.RunInLightAndDark(() => new AccountDetailsView { Account = account }, vault.Model, host =>
            {
                var tabs = host.All<ListBox>().Single(list => System.Windows.Automation.AutomationProperties.GetName(list) == "Account details sections");
                tabs.SelectedValue = tag;
                host.Drain();
                host.SavePng(Pictures, "account-details-" + tag);
            }, width: 720, height: 900);
        }
    });

    [Fact]
    public void GroupsSaveAndRevertOnlyWithChanges() => AppTest.Run(() =>
    {
        using var vault = Vault(Sample());
        ViewHarness.RunInLightAndDark(() => new GroupsManagerView(), vault.Model, host =>
        {
            Assert.False(host.Find<Button>("SaveButton").IsEnabled);
            Assert.False(host.Find<Button>("RevertButton").IsEnabled);
            Assert.True(host.Find<Button>("SaveButton").IsDefault);
            host.SavePng(Pictures, "groups-manager");
        }, width: 560, height: 600);
    });

    // MARK: AccountConfirmationsWindow

    [Fact]
    public void TheConfirmationsWindowShowsTheLockScreenWhileLocked() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        ViewHarness.Run(() => new AccountConfirmationsWindow(Guid.NewGuid()), vault.Model, host =>
        {
            Assert.Single(host.All<LockedView>());
            Assert.Empty(host.All<ConfirmationsView>());
        });
    });

    [Fact]
    public void TheConfirmationsWindowShowsTheAccountAndDoneClosesIt() => AppTest.Run(() =>
    {
        // Signed out: the model's refresh returns before it would reach Steam.
        var account = TestVault.Account("Main trader");
        using var vault = Vault(account);
        var windows = new RecordingWindows();
        ViewHarness.Run(() => new AccountConfirmationsWindow(account.Id), vault.Model, host =>
        {
            var view = Assert.Single(host.All<ConfirmationsView>());
            Assert.Equal(account.Id, view.AccountID);
            host.Click(FindIn<Button>(view, "DoneButton"));
            Assert.Equal((WindowID.Confirmations, (Guid?)account.Id), Assert.Single(windows.Dismissed));
        }, windows);
    });
}
