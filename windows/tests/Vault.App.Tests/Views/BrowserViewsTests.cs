using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Tests.Services;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Outcome = Vault.App.SteamDetailCaptureResult.OutcomeKind;

namespace Vault.App.Tests.Views;

/// <summary>
/// The views of the browser package in their main states, light and dark, with a picture of each under
/// %TEMP%\vault-snap\app-browser-renders, and a click on every button and menu item.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class BrowserViewsTests
{
    private const string Pictures = "app-browser-renders";
    private const string TradeURL = "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=fixture1";
    private const string ApiKey = "0123456789ABCDEF0123456789ABCDEF";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static BrowserCaptureReceipt Receipt(SteamDetail detail, Outcome outcome, string? value, string? observed = null, string? label = null,
        string message = "Saved") => new(detail, outcome, message, value, observed, label);

    private static TestVault NewVault() => new(new VaultDocument { Accounts = [TestVault.Account("Fixture account", "fixture")] });

    private static ReceiptOverlayView Card(BrowserCaptureReceipt receipt, bool showsAccount = true, Action? close = null) => new()
    {
        Receipt = receipt, AccountName = "fixture", DisplayName = "Fixture account", ShowsAccount = showsAccount, Close = close ?? (() => { }),
    };

    private static string Text(ViewHost host, string name) => host.Find<TextBlock>(name).Text;

    private static bool Visible(ViewHost host, string name) => host.Find<FrameworkElement>(name).IsVisible;

    // MARK: ReceiptOverlayView

    [Fact]
    public void AReceiptCardShowsWhatWasSavedForEachOutcome() => AppTest.Run(() =>
    {
        using var vault = NewVault();

        var saved = Receipt(SteamDetail.TradeURL, Outcome.Saved, TradeURL, label: "Trade URL");
        ViewHarness.RunInLightAndDark(() => Card(saved), vault.Model, host =>
        {
            Assert.Equal(360, host.View.ActualWidth);
            Assert.Equal(SteamDetail.TradeURL.Label(), Text(host, "DetailText"));
            Assert.Equal("Saved to your account", Text(host, "OutcomeText"));
            Assert.True(Visible(host, "SavedIcon"));
            Assert.False(Visible(host, "WarningIcon"));
            Assert.True(Visible(host, "AccountRow"));
            Assert.Equal(new Account { DisplayName = "Fixture account", Login = "fixture" }.Initials, Text(host, "InitialsText"));
            Assert.Equal("Fixture account", Text(host, "DisplayNameText"));
            Assert.Equal("fixture", Text(host, "AccountNameText"));
            Assert.Equal("Saved value", Text(host, "ValueTitle"));
            Assert.Equal(TradeURL, Text(host, "ValueText"));
            // The whole value is on the card: it wraps, it is not cut.
            var value = host.Find<TextBlock>("ValueText");
            Assert.Equal(TextWrapping.Wrap, value.TextWrapping);
            Assert.Equal(TextTrimming.None, value.TextTrimming);
            Assert.True(value.ActualHeight > 17, "a long value takes more than one line");
            Assert.Equal("Copy", Text(host, "CopyValueLabel"));
            Assert.False(Visible(host, "ObservedBox"));
            Assert.False(Visible(host, "FootnoteText")); // a field label is shown for redemptions only
            Assert.False(string.IsNullOrWhiteSpace(Text(host, "TimeText")));
            Assert.Equal("Dismiss receipt", AutomationProperties.GetName(host.Find<Button>("DismissButton")));
            Assert.Equal("Dismiss receipt", Ui.GetHelp(host.Find<Button>("DismissButton")));
            Assert.Equal("Copy saved value", AutomationProperties.GetName(host.Find<Button>("CopyValueButton")));
            _ = host.SavePng(Pictures, "receipt-saved");
        });

        var already = Receipt(SteamDetail.ApiKey, Outcome.AlreadySaved, ApiKey, message: "Already saved");
        ViewHarness.RunInLightAndDark(() => Card(already), vault.Model, host =>
        {
            Assert.Equal("Already saved in Vault", Text(host, "OutcomeText"));
            Assert.True(Visible(host, "SavedIcon"));
            Assert.Equal("Saved value", Text(host, "ValueTitle"));
            Assert.False(Visible(host, "FootnoteText"));
            _ = host.SavePng(Pictures, "receipt-already-saved");
        });

        const string keptMessage = "Kept your saved API key. Turn on “Update existing values” for this account to replace it.";
        var kept = Receipt(SteamDetail.ApiKey, Outcome.Kept, "FEDCBA9876543210FEDCBA9876543210", observed: ApiKey, message: keptMessage);
        ViewHarness.RunInLightAndDark(() => Card(kept), vault.Model, host =>
        {
            Assert.Equal("Your saved value was kept", Text(host, "OutcomeText"));
            Assert.True(Visible(host, "WarningIcon"));
            Assert.False(Visible(host, "SavedIcon"));
            Assert.Equal("Saved in Vault", Text(host, "ValueTitle"));
            Assert.Equal("FEDCBA9876543210FEDCBA9876543210", Text(host, "ValueText"));
            Assert.True(Visible(host, "ObservedBox"));
            Assert.Equal("Detected on Steam · not saved", Text(host, "ObservedTitle"));
            Assert.Equal(ApiKey, Text(host, "ObservedText"));
            Assert.Equal("Copy saved in vault", AutomationProperties.GetName(host.Find<Button>("CopyValueButton")));
            Assert.Equal("Copy detected on steam · not saved", AutomationProperties.GetName(host.Find<Button>("CopyObservedButton")));
            Assert.True(Visible(host, "FootnoteText"));
            Assert.Equal(keptMessage, Text(host, "FootnoteText"));
            _ = host.SavePng(Pictures, "receipt-kept");
        });

        const string conflictMessage = "Vault holds more than one API key for this account. Remove the extra one, then open the page again.";
        var conflict = Receipt(SteamDetail.ApiKey, Outcome.Conflict, null, observed: ApiKey, message: conflictMessage);
        ViewHarness.RunInLightAndDark(() => Card(conflict), vault.Model, host =>
        {
            Assert.Equal("Not saved · review needed", Text(host, "OutcomeText"));
            Assert.True(Visible(host, "WarningIcon"));
            Assert.False(Visible(host, "ValueBox"));
            Assert.True(Visible(host, "ObservedBox"));
            Assert.Equal(conflictMessage, Text(host, "FootnoteText"));
            _ = host.SavePng(Pictures, "receipt-conflict");
        });

        var redeemed = Receipt(SteamDetail.WalletCode, Outcome.Saved, "AAAAA-BBBBB-CCCCC", label: "Wallet code redeemed 17 Dec 2026 at 20:41");
        ViewHarness.RunInLightAndDark(() => Card(redeemed, showsAccount: false), vault.Model, host =>
        {
            Assert.Equal(SteamDetail.WalletCode.Label(), Text(host, "DetailText"));
            Assert.False(Visible(host, "AccountRow")); // a card under the first one of its account
            Assert.Equal("AAAAA-BBBBB-CCCCC", Text(host, "ValueText"));
            Assert.True(Visible(host, "FootnoteText"));
            Assert.Equal("Wallet code redeemed 17 Dec 2026 at 20:41", Text(host, "FootnoteText"));
            _ = host.SavePng(Pictures, "receipt-redemption-no-account");
        });
    });

    [Fact]
    public void TheButtonsOfAReceiptCardCopyEachValueAndDismissIt() => AppTest.Run(() =>
    {
        using var vault = NewVault();
        var kept = Receipt(SteamDetail.ApiKey, Outcome.Kept, "FEDCBA9876543210FEDCBA9876543210", observed: ApiKey, message: "Kept your saved API key.");
        var closes = 0;
        ViewHarness.RunInLightAndDark(() => Card(kept, close: () => closes++), vault.Model, host =>
        {
            var before = closes;
            host.Click("CopyValueButton");
            Assert.Equal("FEDCBA9876543210FEDCBA9876543210", vault.Pasteboard.ReadString());
            Assert.Equal("Copied", Text(host, "CopyValueLabel"));
            Assert.Equal("Copy", Text(host, "CopyObservedLabel"));
            _ = host.SavePng(Pictures, "receipt-kept-copied");

            host.Click("CopyObservedButton");
            Assert.Equal(ApiKey, vault.Pasteboard.ReadString());
            Assert.Equal("Copy", Text(host, "CopyValueLabel"));
            Assert.Equal("Copied", Text(host, "CopyObservedLabel"));

            Assert.Equal(before, closes);
            host.Click("DismissButton");
            Assert.Equal(before + 1, closes);
        });

        // Two boxes with the same text are both the copied one, as in Swift (copiedValue == value).
        var same = Receipt(SteamDetail.ApiKey, Outcome.Kept, ApiKey, observed: ApiKey, message: "Kept.");
        ViewHarness.Run(() => Card(same), vault.Model, host =>
        {
            host.Click("CopyObservedButton");
            Assert.Equal("Copied", Text(host, "CopyValueLabel"));
            Assert.Equal("Copied", Text(host, "CopyObservedLabel"));
        });
    });

    // MARK: ReceiptStackView

    [Fact]
    public void AStackShowsEveryReceiptAndNamesTheAccountOnce() => AppTest.Run(() =>
    {
        using var vault = NewVault();
        ValueList<BrowserCaptureReceipt> receipts =
        [
            Receipt(SteamDetail.BackpackAccessToken, Outcome.Saved, new string('b', 24)),
            Receipt(SteamDetail.BackpackAPIKey, Outcome.Saved, new string('a', 24)),
            Receipt(SteamDetail.ApiKey, Outcome.AlreadySaved, ApiKey),
        ];
        List<Guid> closed = [];
        ViewHarness.RunInLightAndDark(() => new ReceiptStackView(receipts, "fixture", "Fixture account", closed.Add), vault.Model, host =>
        {
            closed.Clear();
            var cards = host.All<ReceiptOverlayView>();
            Assert.Equal(receipts.Select(receipt => receipt.Id), cards.Select(card => card.Receipt!.Id));
            Assert.Equal(new[] { true, false, false }, cards.Select(card => card.ShowsAccount));
            Assert.Equal(new[] { 0.0, 8, 8 }, cards.Select(card => card.Margin.Top));
            Assert.All(cards, card => Assert.Equal(360, card.ActualWidth));
            Assert.Equal(cards.Sum(card => card.ActualHeight) + 16, host.View.ActualHeight, 3);
            _ = Assert.Single(host.All<TextBlock>(), text => text.Name == "DisplayNameText" && text.IsVisible);
            _ = host.SavePng(Pictures, "receipt-stack");

            // Each card's own button dismisses that card.
            var dismiss = host.All<Button>().Where(button => button.Name == "DismissButton").ToList();
            Assert.Equal(3, dismiss.Count);
            host.Click(dismiss[1]);
            Assert.Equal(new[] { receipts[1].Id }, closed);
            host.Click(dismiss[0]);
            host.Click(dismiss[2]);
            Assert.Equal(new[] { receipts[1].Id, receipts[0].Id, receipts[2].Id }, closed);
        });
    });

    // MARK: BrowserAutofillOverlayView

    private static BrowserAutofillState Autofill(string? screen, bool password = true, bool guard = false)
    {
        var state = new BrowserAutofillState();
        var account = TestVault.Account("Fixture account", "fixture", guard) with { Password = password ? "fixture-password" : "" };
        state.Update(account, screen is null
            ? new BrowserAutofillState.Page { TabID = 1 }
            : new BrowserAutofillState.Page { TabID = 1, DocumentID = "doc", PageURL = "https://steamcommunity.com/login/home/", Screen = screen });
        return state;
    }

    [Fact]
    public void TheAutofillCardOffersWhatThePageCanTake() => AppTest.Run(() =>
    {
        using var vault = NewVault();
        void Show(BrowserAutofillState state, string picture, Action<ViewHost> check) =>
            ViewHarness.RunInLightAndDark(() => new BrowserAutofillOverlayView(state), vault.Model, host =>
            {
                Assert.Equal(360, host.View.ActualWidth);
                Assert.Equal("Fixture account", Text(host, "DisplayNameText"));
                Assert.Equal("fixture", Text(host, "AccountNameText"));
                check(host);
                _ = host.SavePng(Pictures, picture);
            });
        bool Enabled(ViewHost host, string name) => host.Find<Button>(name).IsEnabled;

        Show(Autofill("login"), "autofill-login", host =>
        {
            Assert.True(Enabled(host, "FillLoginButton"));
            Assert.False(Enabled(host, "FillCodeButton"));
            Assert.Equal("Autofill login", host.Find<Button>("FillLoginButton").Content);
            Assert.Equal("Autofill code", host.Find<Button>("FillCodeButton").Content);
            Assert.Equal("Fill this account’s Steam login.", Text(host, "HintText"));
            Assert.False(Visible(host, "ReceiptSection"));
            Assert.Equal("Minimize autofill", AutomationProperties.GetName(host.Find<Button>("CollapseButton")));
        });
        Show(Autofill("guard", guard: true), "autofill-guard", host =>
        {
            Assert.False(Enabled(host, "FillLoginButton"));
            Assert.True(Enabled(host, "FillCodeButton"));
            Assert.Equal("Your Steam Guard code is ready to fill.", Text(host, "HintText"));
        });
        Show(Autofill("login", password: false), "autofill-no-password", host =>
        {
            Assert.False(Enabled(host, "FillLoginButton"));
            Assert.False(Enabled(host, "FillCodeButton"));
            Assert.Equal("Save this account’s password in Vault to fill.", Text(host, "HintText"));
        });
        Show(Autofill("guard"), "autofill-no-guard", host =>
        {
            Assert.False(Enabled(host, "FillCodeButton"));
            Assert.Equal("Add this account’s Steam Guard authenticator to Vault to fill codes.", Text(host, "HintText"));
        });
        Show(Autofill("guardChoice", guard: true), "autofill-guard-choice", host =>
        {
            Assert.False(Enabled(host, "FillCodeButton"));
            Assert.Equal("Choose “Enter a code instead” on Steam to fill a Guard code.", Text(host, "HintText"));
        });
        Show(Autofill("otherAccount"), "autofill-other-account", host =>
            Assert.Equal("This Steam page belongs to another account.", Text(host, "HintText")));
        // The longest hint: it wraps inside the card.
        Show(Autofill(null), "autofill-other-site", host =>
        {
            Assert.False(Enabled(host, "FillLoginButton"));
            Assert.Equal("Choose “Sign in through Steam” on this site. Autofill becomes available on Steam’s login page.", Text(host, "HintText"));
            Assert.True(host.Find<TextBlock>("HintText").ActualHeight > 20, "the long hint takes two lines");
        });

        var busy = Autofill("login");
        busy.Request("login");
        Show(busy, "autofill-busy", host =>
        {
            Assert.False(Enabled(host, "FillLoginButton"));
            Assert.Equal("Filling login…", Text(host, "HintText"));
        });

        var withReceipts = Autofill("login");
        withReceipts.Receipts = [Receipt(SteamDetail.BackpackAccessToken, Outcome.Saved, new string('b', 24)), Receipt(SteamDetail.BackpackAPIKey, Outcome.Saved, new string('a', 24))];
        Show(withReceipts, "autofill-with-receipts", host =>
        {
            Assert.True(Visible(host, "ReceiptSection"));
            var cards = host.All<ReceiptOverlayView>();
            Assert.Equal(withReceipts.Receipts.Select(receipt => receipt.Id), cards.Select(card => card.Receipt!.Id));
            // The account is named once, by the autofill card.
            Assert.All(cards, card => Assert.False(card.ShowsAccount));
            // .padding(.horizontal, -16): a card is as wide as the autofill card itself.
            Assert.All(cards, card => Assert.Equal(360, card.ActualWidth));
        });

        var folded = Autofill("login");
        folded.Receipts = withReceipts.Receipts;
        folded.Collapsed = true;
        ViewHarness.RunInLightAndDark(() => new BrowserAutofillOverlayView(folded), vault.Model, host =>
        {
            Assert.False(Visible(host, "ExpandedContent"));
            Assert.False(Visible(host, "FillLoginButton"));
            Assert.DoesNotContain(host.All<ReceiptOverlayView>(), card => card.IsVisible);
            Assert.Equal("Expand autofill", AutomationProperties.GetName(host.Find<Button>("CollapseButton")));
            Assert.True(host.View.ActualHeight < 70, $"folded height {host.View.ActualHeight}");
            _ = host.SavePng(Pictures, "autofill-folded");
        });
    });

    [Fact]
    public void TheButtonsOfTheAutofillCardQueueOneFillAndFoldTheCard() => AppTest.Run(() =>
    {
        using var vault = NewVault();

        var login = Autofill("login");
        ViewHarness.Run(() => new BrowserAutofillOverlayView(login), vault.Model, host =>
        {
            host.Click("FillLoginButton");
            Assert.True(login.Busy);
            Assert.Equal("Filling login…", Text(host, "HintText"));
            Assert.False(host.Find<Button>("FillLoginButton").IsEnabled); // one click, one fill
            var command = login.TakeCommand();
            Assert.Equal("login", command?["kind"]?.GetValue<string>());
            login.Complete(SwiftUuid.Parse(command!["id"]!.GetValue<string>())!.Value, success: true);
            host.Drain();
            Assert.Equal("Filled. Continue on Steam.", Text(host, "HintText"));
            Assert.True(host.Find<Button>("FillLoginButton").IsEnabled);
        });

        var guard = Autofill("guard", guard: true);
        ViewHarness.Run(() => new BrowserAutofillOverlayView(guard), vault.Model, host =>
        {
            host.Click("FillCodeButton");
            Assert.Equal("Getting a fresh Guard code…", Text(host, "HintText"));
            var command = guard.TakeCommand();
            Assert.Equal("guardCode", command?["kind"]?.GetValue<string>());
            guard.Complete(SwiftUuid.Parse(command!["id"]!.GetValue<string>())!.Value, success: false);
            host.Drain();
            Assert.Equal("Could not fill. Check the Steam page and try again.", Text(host, "HintText"));
        });

        var state = Autofill("login");
        var first = Receipt(SteamDetail.BackpackAccessToken, Outcome.Saved, new string('b', 24));
        var second = Receipt(SteamDetail.BackpackAPIKey, Outcome.Saved, new string('a', 24));
        state.Receipts = [first, second];
        ViewHarness.Run(() => new BrowserAutofillOverlayView(state), vault.Model, host =>
        {
            var open = host.View.ActualHeight;
            host.Click("CollapseButton");
            Assert.True(state.Collapsed);
            Assert.False(Visible(host, "ExpandedContent"));
            Assert.True(host.View.ActualHeight < open);
            host.Click("CollapseButton");
            Assert.False(state.Collapsed);
            Assert.True(Visible(host, "ExpandedContent"));
            Assert.Equal(open, host.View.ActualHeight, 3);

            // A card's own button takes that receipt off the card; its copy button copies.
            var copy = host.All<Button>().Where(button => button.Name == "CopyValueButton").ToList();
            host.Click(copy[1]);
            Assert.Equal(new string('a', 24), vault.Pasteboard.ReadString());
            var dismiss = host.All<Button>().Where(button => button.Name == "DismissButton").ToList();
            Assert.Equal(2, dismiss.Count);
            host.Click(dismiss[0]);
            Assert.Equal(new[] { second.Id }, state.Receipts.Select(receipt => receipt.Id));
            Assert.Equal(new[] { second.Id }, host.All<ReceiptOverlayView>().Select(card => card.Receipt!.Id));
            host.Click(host.All<Button>().Single(button => button.Name == "DismissButton"));
            Assert.True(state.Receipts.IsEmpty);
            Assert.False(Visible(host, "ReceiptSection"));
        });
    });

    // MARK: BrowserLinkButton

    [Fact]
    public void ALinkButtonOpensOnAClickAndOffersItsTwoActionsInItsMenu() => AppTest.Run(() =>
    {
        var url = new Uri("https://steamcommunity.com/my/tradeoffers/privacy");
        var opens = 0;
        var copies = 0;
        BrowserLinkButton Link(string title = "Trade URL page", bool enabled = true) => new()
        {
            Title = title, Url = url, Open = () => opens++, Copy = () => copies++, IsEnabled = enabled,
        };

        ViewHarness.RunInLightAndDark(() => Link(), null, host =>
        {
            var before = (opens, copies);
            var view = (BrowserLinkButton)host.View;
            var button = host.Find<Button>("LinkButton");
            Assert.Equal("Trade URL page", button.Content);
            Assert.Equal("arrow.up.right", Ui.GetIcon(button));
            Assert.Equal("Open in new tab · https://steamcommunity.com/my/tradeoffers/privacy\nMiddle-click, Ctrl-click, or right-click for options.", button.ToolTip);
            Assert.Equal("Open Trade URL page in a new tab in this account’s Chrome window.", AutomationProperties.GetHelpText(button));
            _ = host.SavePng(Pictures, "link-button");

            host.Click("LinkButton");
            Assert.Equal((before.opens + 1, before.copies), (opens, copies));
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            Assert.Same(menu, view.MenuFor());
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "OpenItem", "CopyItem" }, items.Select(item => item.Name));
            items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal((before.opens + 2, before.copies), (opens, copies));
            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal((before.opens + 2, before.copies + 1), (opens, copies));

            // The middle button is taken by the link itself, wherever the pointer is; another button is not.
            var middle = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Middle) { RoutedEvent = UIElement.MouseDownEvent };
            button.RaiseEvent(middle);
            Assert.True(middle.Handled);
            var release = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Middle) { RoutedEvent = UIElement.MouseUpEvent };
            button.RaiseEvent(release);
            Assert.True(release.Handled);
            Assert.False(button.IsMouseCaptured);
            var right = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.MouseDownEvent };
            button.RaiseEvent(right);
            Assert.False(right.Handled);
        });

        ViewHarness.RunInLightAndDark(() => Link(enabled: false), null, host =>
        {
            var before = (opens, copies);
            var view = (BrowserLinkButton)host.View;
            Assert.False(host.Find<Button>("LinkButton").IsEnabled);
            Assert.Null(view.MenuFor());
            view.OpenInNewTab();
            view.CopyURL();
            Assert.Equal(before, (opens, copies));
            _ = host.SavePng(Pictures, "link-button-disabled");
        });

        // In a row of links, as the account screen shows them.
        ViewHarness.RunInLightAndDark(() => new Border
        {
            Padding = new Thickness(12, 12, 4, 4),
            Child = new WrapPanel
            {
                Width = 420,
                Children = { Row(Link("Profile")), Row(Link("Inventory")), Row(Link("Trade offers")), Row(Link("backpack.tf API access")), Row(Link("Buy backpack expanders")) },
            },
        }, null, host => _ = host.SavePng(Pictures, "link-button-row"));
    });

    private static FrameworkElement Row(FrameworkElement element)
    {
        element.Margin = new Thickness(0, 0, 8, 8);
        return element;
    }

    // MARK: BrowserLoginButton

    [Fact]
    public void TheLoginButtonOpensSteamsLoginInTheAccountsBrowser() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        var account = fixture.First;

        ViewHarness.RunInLightAndDark(() => new BrowserLoginButton { Account = account }, fixture.Model, host =>
        {
            var button = host.Find<Button>("LoginButton");
            Assert.Equal("Log in in browser", button.Content);
            Assert.Equal("person.crop.circle.badge.checkmark", Ui.GetIcon(button));
            Assert.Equal("Open Steam login in First’s Chrome profile. Vault fills the login.", Ui.GetHelp(button));
            Assert.True(button.IsEnabled);
            Assert.Same(host.View.FindResource(typeof(Button)), button.Style);
            _ = host.SavePng(Pictures, "login-button");
        });
        ViewHarness.RunInLightAndDark(() => new BrowserLoginButton { Account = account, Prominent = true }, fixture.Model, host =>
        {
            Assert.Same(host.View.FindResource("ProminentButton"), host.Find<Button>("LoginButton").Style);
            _ = host.SavePng(Pictures, "login-button-prominent");
        });

        ViewHarness.Run(() => new BrowserLoginButton { Account = account }, fixture.Model, host =>
        {
            fixture.Model.SelectedID = fixture.Model.Accounts[1].Id;
            fixture.Model.ErrorMessage = "An older message";
            host.Click("LoginButton");
            Assert.Equal(account.Id, fixture.Model.SelectedID);
            StaTest.PumpUntil(() => fixture.Launches.Count == 1, Patience, "the browser to be started");
            Assert.Equal(BrowserAction.Login.Url().OriginalString, fixture.Payload.Text("targetUrl"));
            Assert.Equal(account.Id.UuidString(), fixture.Payload.Text("accountID"));
            Assert.Equal("Opened Steam login for First", fixture.Model.StatusMessage);
            host.Drain();
            Assert.Null(fixture.Model.ErrorMessage);
            Assert.Null(SheetHost.Current(host.Window));

            // The same button as an item of a context menu.
            var menu = new ContextMenu { PlacementTarget = host.View };
            var item = BrowserLoginButton.MenuItem(fixture.Model, account);
            _ = menu.Items.Add(item);
            Assert.Equal("BrowserLoginItem", item.Name);
            Assert.Equal("Log in in browser", item.Header);
            Assert.Equal("person.crop.circle.badge.checkmark", Ui.GetIcon(item));
            Assert.Equal("Open Steam login in First’s Chrome profile. Vault fills the login.", Ui.GetHelp(item));
            Assert.True(item.IsEnabled);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            StaTest.PumpUntil(() => fixture.Launches.Count == 2, Patience, "the browser to be started from the menu item");

            // What stops the browser is shown as an alert on the window of the button, and cleared with it.
            fixture.Browser.LocateChrome = () => null;
            host.Click("LoginButton");
            var alert = WaitForAlert(host.Window);
            Assert.Equal(new[] { "Account browser", "Missing: Chrome browser. Neither Google Chrome nor Chrome for Testing was found on this PC." }, alert.Texts);
            Assert.NotNull(fixture.Model.ErrorMessage);
            DismissAlert(host, alert.Ok, fixture.Model);
            Assert.Equal(2, fixture.Launches.Count);

            // The same from the menu item: the alert is on the window the menu belongs to.
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            DismissAlert(host, WaitForAlert(host.Window).Ok, fixture.Model);
        });

        // A locked vault: nothing to click.
        fixture.Model.Lock();
        Assert.False(BrowserLoginButton.MenuItem(fixture.Model, account).IsEnabled);
        ViewHarness.RunInLightAndDark(() => new BrowserLoginButton { Account = account, Prominent = true }, fixture.Model, host =>
        {
            Assert.False(host.Find<Button>("LoginButton").IsEnabled);
            _ = host.SavePng(Pictures, "login-button-locked");
        });
    });

    // MARK: BrowserMenu

    private static readonly string[] Pages =
    [
        "Profile", "Inventory", "Trade offers", "Trade URL page", "API key page", "backpack.tf API access", "Buy backpack expanders",
        "Redeem wallet code", "Activate game key", "Edit profile", "Groups", "Account details", "Steam Community",
    ];

    private static string Title(object item) => item switch
    {
        Separator => "-",
        MenuItem { Header: TextBlock text } => text.Text,
        MenuItem { Header: string text } => text,
        _ => throw new InvalidOperationException($"Unexpected {item.GetType().Name} in the menu."),
    };

    private static void Choose(MenuItem item)
    {
        Assert.True(item.IsEnabled, $"{item.Name} is disabled");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    /// <summary>The items as the menu draws them, for a picture: the kit's menu surface around them.</summary>
    private static FrameworkElement MenuPicture(IEnumerable<Control> items)
    {
        // As wide as its longest item, as an open menu is; the padding leaves room for the surface's shadow.
        var column = new StackPanel { MinWidth = 220 };
        foreach (var item in items) _ = column.Children.Add(item);
        var surface = new ContentControl { Content = column, Focusable = false, HorizontalAlignment = HorizontalAlignment.Left };
        surface.SetResourceReference(Control.TemplateProperty, "MenuSurface");
        return new Border { Padding = new Thickness(16), Child = surface };
    }

    [Fact]
    public void TheMiscMenuListsEveryPageAndToolInSwiftsOrder() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        var account = fixture.First;
        string[] expected = ["Create Steam account", "-", .. Pages, "-", "Chrome passwords", "Close account browser", "Check browser status", "-", "Choose Chrome…", "Show Vault browser extension"];

        ViewHarness.RunInLightAndDark(() => new BrowserMenu { Account = account }, fixture.Model, host =>
        {
            var view = (BrowserMenu)host.View;
            var button = host.Find<MenuButton>("MiscButton");
            Assert.Equal("Misc", button.Content);
            Assert.Equal("ellipsis.circle", Ui.GetIcon(button));
            Assert.Equal("Other pages and browser tools for First’s Chrome profile", Ui.GetHelp(button));
            Assert.True(button.IsEnabled);
            _ = host.SavePng(Pictures, "misc-button");
            // The menu fills itself when it opens.
            var menu = button.Menu!;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Assert.Equal(expected, menu.Items.Cast<object>().Select(Title));
            Assert.Same(button, menu.PlacementTarget);
            view.FillMenu();
            Assert.Equal(expected, menu.Items.Cast<object>().Select(Title));
        });
        ViewHarness.RunInLightAndDark(() => MenuPicture(BrowserMenu.MenuItems(fixture.Model, account)), fixture.Model,
            host => _ = host.SavePng(Pictures, "misc-menu"));

        // As the submenu of a row's context menu.
        var submenu = BrowserMenu.MenuItem(fixture.Model, account);
        Assert.Equal("BrowserMenuItem", submenu.Name);
        Assert.Equal("Misc", submenu.Header);
        Assert.Equal("ellipsis.circle", Ui.GetIcon(submenu));
        Assert.Equal("Other pages and browser tools for First’s Chrome profile", Ui.GetHelp(submenu));
        Assert.True(submenu.IsEnabled);
        Assert.Equal(expected, submenu.Items.Cast<object>().Select(Title));
        Assert.Equal(
            new[] { "CreateSteamAccountMenuItem" }.Concat(SwiftEnum.AllCases<BrowserAction>().Where(action => action != BrowserAction.Login).Select(action => "Open" + action + "MenuItem"))
                .Concat(["ChromePasswordsMenuItem", "CloseBrowserMenuItem", "BrowserStatusMenuItem", "ChooseChromeMenuItem", "ShowExtensionMenuItem"]),
            submenu.Items.OfType<MenuItem>().Select(item => item.Name));
        Assert.Equal("Open a fresh Chrome profile and automatically save the Steam signup details in Vault", Ui.GetHelp(submenu.Items.OfType<MenuItem>().First()));

        // A signup draft can be reconnected, and an account with a proxy of its own says so.
        var draft = fixture.Model.CreateSteamRegistrationDraft();
        Assert.NotNull(draft);
        var settings = new ProxySettings { Enabled = true };
        settings = settings with { Endpoint = settings.Endpoint with { Host = "proxy.test", Port = "8080" } };
        fixture.Model.ReplaceDocument(fixture.Model.Document! with { ProxySettings = settings });
        var pending = fixture.Model.Accounts.First(candidate => candidate.Id == draft);
        Assert.True(fixture.Model.ProxyProtected(pending.Id));
        var items = BrowserMenu.MenuItems(fixture.Model, pending);
        string[] withDraft = ["Create Steam account", "Open / reconnect signup", "-", "Uses this account’s saved proxy", .. expected.Skip(2)];
        Assert.Equal(withDraft, items.Select(Title));
        var note = Assert.IsType<MenuItem>(items[3]);
        Assert.Equal("ProxyNoteMenuItem", note.Name);
        Assert.False(note.IsEnabled);
        Assert.Equal("ResumeSignupMenuItem", items[1].Name);
        ViewHarness.RunInLightAndDark(() => MenuPicture(BrowserMenu.MenuItems(fixture.Model, pending)), fixture.Model,
            host => _ = host.SavePng(Pictures, "misc-menu-signup-and-proxy"));

        // A locked vault: the button and the submenu are disabled.
        fixture.Model.Lock();
        Assert.False(BrowserMenu.MenuItem(fixture.Model, account).IsEnabled);
        ViewHarness.RunInLightAndDark(() => new BrowserMenu { Account = account }, fixture.Model, host =>
        {
            Assert.False(host.Find<MenuButton>("MiscButton").IsEnabled);
            _ = host.SavePng(Pictures, "misc-button-locked");
        });
    });

    [Fact]
    public void EveryItemOfTheMiscMenuDoesWhatItSays() => AppTest.Run(() =>
    {
        using var fixture = new BrowserFixture();
        var account = fixture.First;
        ViewHarness.Run(() => new BrowserMenu { Account = account }, fixture.Model, host =>
        {
            var view = (BrowserMenu)host.View;
            var menu = host.Find<MenuButton>("MiscButton").Menu!;
            view.FillMenu();
            MenuItem Named(string name) => menu.Items.OfType<MenuItem>().Single(item => item.Name == name);
            var launches = 0;
            void WaitForLaunch(string what) => StaTest.PumpUntil(() => fixture.Launches.Count == launches + 1 && fixture.Model.StatusMessage?.StartsWith("Opened", StringComparison.Ordinal) == true,
                Patience, what);

            // Every page opens in this account's browser and selects the account.
            foreach (var action in SwiftEnum.AllCases<BrowserAction>().Where(action => action != BrowserAction.Login))
            {
                fixture.Model.SelectedID = fixture.Model.Accounts[1].Id;
                fixture.Model.StatusMessage = null;
                fixture.Model.ErrorMessage = "An older message";
                var item = Named("Open" + action + "MenuItem");
                Assert.Equal(action.Title(), Title(item));
                Choose(item);
                Assert.Equal(account.Id, fixture.Model.SelectedID);
                WaitForLaunch($"{action} to open");
                launches++;
                Assert.Equal(action.Url().OriginalString, fixture.Payload.Text("targetUrl"));
                Assert.Equal(account.Id.UuidString(), fixture.Payload.Text("accountID"));
                Assert.Equal($"Opened {action.Title()} for First", fixture.Model.StatusMessage);
                host.Drain();
                Assert.Null(fixture.Model.ErrorMessage);
            }
            Assert.Equal(13, launches);
            Assert.Null(SheetHost.Current(host.Window));

            fixture.Model.StatusMessage = null;
            Choose(Named("ChromePasswordsMenuItem"));
            WaitForLaunch("Chrome's password manager to open");
            launches++;
            Assert.Equal("passwords", fixture.Payload.Text("purpose"));
            Assert.Equal("Opened Chrome passwords for First", fixture.Model.StatusMessage);

            // Check browser status reads the processes that run.
            Choose(Named("BrowserStatusMenuItem"));
            Assert.Equal("Browser closed for First", fixture.Model.StatusMessage);
            fixture.Running.Add(new BrowserProcessInfo(4242, 1, [fixture.Chrome, "--user-data-dir=" + fixture.Profile]));
            Choose(Named("BrowserStatusMenuItem"));
            Assert.Equal("Browser running for First", fixture.Model.StatusMessage);
            Assert.True(fixture.Model.BrowserRunning.Contains(account.Id));

            // Close account browser: revoked in the click, closed, and said.
            var token = fixture.NativeToken;
            fixture.Model.ErrorMessage = "An older message";
            Choose(Named("CloseBrowserMenuItem"));
            Assert.Null(fixture.Model.ErrorMessage);
            Assert.Equal(new[] { (fixture.Profile, fixture.Chrome) }, fixture.CloseRequests);
            _ = Assert.ThrowsAny<AssistError>(() => fixture.Browser.CredentialGrants.AccountID(token));
            StaTest.PumpUntil(() => fixture.Model.StatusMessage == "Closed this account’s browser", Patience, "the browser to be closed");
            Assert.False(fixture.Model.BrowserRunning.Contains(account.Id));
            host.Drain();
            Assert.Null(SheetHost.Current(host.Window));

            // Choose Chrome… asks for a program.
            var asked = 0;
            fixture.Browser.OpenFiles = (_, _) =>
            {
                asked++;
                return [];
            };
            Choose(Named("ChooseChromeMenuItem"));
            Assert.Equal(1, asked);

            // Show Vault browser extension opens its folder in File Explorer.
            Choose(Named("ShowExtensionMenuItem"));
            StaTest.PumpUntil(() => fixture.OpenedFolders.Count == 1, Patience, "the extension folder to be opened");
            Assert.Equal(System.IO.Path.Combine(fixture.Model.BrowserDirectory, "LoginAssist"), fixture.OpenedFolders[0]);

            // Create Steam account makes a draft, selects nothing else and opens Steam's signup in a fresh profile.
            fixture.Model.StatusMessage = null;
            Choose(Named("CreateSteamAccountMenuItem"));
            StaTest.PumpUntil(() => fixture.Launches.Count == launches + 1, Patience, "the signup to open");
            launches++;
            Assert.Equal(3, fixture.Model.Accounts.Count);
            var draft = fixture.Model.Accounts.Single(candidate => candidate.SteamRegistration?.Pending == true);
            Assert.Equal("signup", fixture.Payload.Text("purpose"));
            Assert.Equal(draft.Id.UuidString(), fixture.Payload.Text("accountID"));
            Assert.Equal("--user-data-dir=" + AccountBrowser.ProfileDirectory(fixture.Browser.ProfileRoot, draft.Id), fixture.Launches[^1].Arguments[0]);
            Assert.Equal("Complete Steam signup in Chrome. Vault saves the email, country, login and password as you enter them.", fixture.Model.StatusMessage);

            // Open / reconnect signup, in the menu of the draft.
            var resume = Assert.IsType<MenuItem>(BrowserMenu.MenuItems(fixture.Model, draft).Single(item => item.Name == "ResumeSignupMenuItem"));
            var draftMenu = new ContextMenu { PlacementTarget = host.View };
            _ = draftMenu.Items.Add(resume);
            Choose(resume);
            StaTest.PumpUntil(() => fixture.Launches.Count == launches + 1, Patience, "the signup to open again");
            launches++;
            Assert.Equal("signup", fixture.Payload.Text("purpose"));
            Assert.Equal(draft.Id.UuidString(), fixture.Payload.Text("accountID"));
            host.Drain();
            Assert.Null(SheetHost.Current(host.Window));

            // What stops a page is shown as an alert on the window of the menu, and cleared with it.
            fixture.Browser.LocateChrome = () => null;
            foreach (var name in new[] { "OpenSteamMenuItem", "ChromePasswordsMenuItem" })
            {
                Choose(Named(name));
                var alert = WaitForAlert(host.Window);
                Assert.Equal(new[] { "Account browser", "Missing: Chrome browser. Neither Google Chrome nor Chrome for Testing was found on this PC." }, alert.Texts);
                DismissAlert(host, alert.Ok, fixture.Model);
            }
            Choose(resume);
            DismissAlert(host, WaitForAlert(host.Window).Ok, fixture.Model);

            // The extension's files are missing from the app: said in the same alert.
            fixture.Browser.LocateChrome = () => fixture.Chrome;
            using var broken = new BrowserFixture();
            broken.Browser.ResourcesFolder = System.IO.Path.Combine(broken.Root, "no-resources");
            var show = Assert.IsType<MenuItem>(BrowserMenu.MenuItems(broken.Model, broken.First).Single(item => item.Name == "ShowExtensionMenuItem"));
            var brokenMenu = new ContextMenu { PlacementTarget = host.View };
            _ = brokenMenu.Items.Add(show);
            Choose(show);
            var missing = WaitForAlert(host.Window);
            Assert.Equal("Account browser", missing.Texts[0]);
            Assert.Equal(broken.Model.ErrorMessage, missing.Texts[1]);
            DismissAlert(host, missing.Ok, broken.Model);
            Assert.Empty(broken.OpenedFolders);
            Assert.Equal(launches, fixture.Launches.Count);
        });
    });

    /// <summary>The alert on <paramref name="owner"/>: its texts in order (title, message) and its OK button.</summary>
    private static (IReadOnlyList<string> Texts, Button Ok) WaitForAlert(Window owner)
    {
        StaTest.PumpUntil(() => SheetHost.Current(owner) is not null, Patience, "an alert to open");
        StaTest.Flush();
        var content = (DependencyObject)SheetHost.Current(owner)!.Content;
        var buttons = Descendants(content).OfType<Button>().ToList();
        var ok = Assert.Single(buttons);
        Assert.Equal("OK", ok.Content);
        List<string> texts = [.. Descendants(content).OfType<TextBlock>().Where(text => text.IsVisible && !buttons.Any(button => button.IsAncestorOf(text))).Select(text => text.Text)];
        return (texts, ok);
    }

    /// <summary>Presses OK and waits until the alert is gone and has cleared the error it showed.</summary>
    private static void DismissAlert(ViewHost host, Button ok, VaultModel model)
    {
        host.Click(ok);
        StaTest.PumpUntil(() => SheetHost.Current(host.Window) is null && model.ErrorMessage is null, Patience, "the alert to close and clear its error");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }
}
