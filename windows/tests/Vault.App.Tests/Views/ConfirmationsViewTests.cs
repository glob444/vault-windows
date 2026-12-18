using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.ConfirmTestSupport;

namespace Vault.App.Tests.Views;

/// <summary>
/// ConfirmationsView, ConfirmationRow, ConfirmationActionBar and ConfirmationDetailView. Steam is never asked:
/// the view's refresh, respond, sign-in and details calls go to the fakes below.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class ConfirmationsViewTests
{
    /// <summary>The view's Steam calls, recorded. Respond and details wait for the test when told to.</summary>
    private sealed class FakeSteam
    {
        public List<Guid> Refreshed { get; } = [];
        public List<(List<Confirmation> Confirmations, Guid AccountID, bool Accept)> Responses { get; } = [];
        public List<Guid> SignIns { get; } = [];
        public List<string> DetailRequests { get; } = [];
        public TaskCompletionSource? HoldResponses { get; set; }
        public Func<Confirmation, Task<ConfirmationDetails>> Details { get; set; } = _ => new TaskCompletionSource<ConfirmationDetails>().Task;

        public ConfirmationsView View(Guid accountID, Action? onDone = null) => new()
        {
            AccountID = accountID,
            OnDone = onDone,
            RefreshConfirmations = (account, _) =>
            {
                Refreshed.Add(account.Id);
                return Task.CompletedTask;
            },
            RespondToConfirmations = async (confirmations, account, accept, _) =>
            {
                Responses.Add(([.. confirmations], account.Id, accept));
                if (HoldResponses is { } hold) await hold.Task;
            },
            SignInAccount = account => SignIns.Add(account.Id),
            LoadDetails = (confirmation, _, _) =>
            {
                DetailRequests.Add(confirmation.Id);
                return Details(confirmation);
            },
        };
    }

    private static TestVault Vault(params Account[] accounts) => new(new VaultDocument { Accounts = [.. accounts] });

    private static void SetList(TestVault vault, Guid id, params Confirmation[] list) =>
        vault.Model.Confirmations = vault.Model.Confirmations.SetItem(id, [.. list]);

    private static ConfirmationsView View(ViewHost host) => (ConfirmationsView)host.View;

    // MARK: States

    [Fact]
    public void AMissingAccountSaysItIsUnavailable() => AppTest.Run(() =>
    {
        using var vault = Vault(SignedIn());
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(Guid.NewGuid()), vault.Model, host =>
        {
            Assert.Equal(ConfirmationsState.Unavailable, View(host).State);
            Assert.Equal("Account unavailable", host.Find<TextBlock>("AccountNameText").Text);
            Assert.Equal("Account unavailable", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal("This account is no longer in Vault.", host.Find<TextBlock>("PanelMessageText").Text);
            Assert.False(host.Find<FrameworkElement>("AccountAvatar").IsVisible);
            Assert.False(host.Find<Button>("RefreshButton").IsEnabled);
            Assert.False(host.Find<FrameworkElement>("SignInButton").IsVisible);
            Assert.Empty(steam.Refreshed);
            host.SavePng(Pictures, "confirmations-unavailable");
        });
    });

    [Fact]
    public void SigningInShowsASpinner() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Main trader", guard: true) with { Password = "pw" };
        using var vault = Vault(account);
        vault.Model.SigningIn = vault.Model.SigningIn.Insert(account.Id);
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal(ConfirmationsState.SigningIn, View(host).State);
            Assert.Equal("Signing in…", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal("Connecting this account to Steam.", host.Find<TextBlock>("PanelMessageText").Text);
            Assert.True(host.Find<FrameworkElement>("PanelSpinner").IsVisible);
            Assert.False(host.Find<FrameworkElement>("PanelIcon").IsVisible);
            host.SavePng(Pictures, "confirmations-signing-in");
        });
    });

    [Theory]
    [InlineData(false, false, "Add this account’s password and Steam Guard details in Vault to get started.", "Open account in Vault")]
    [InlineData(false, true, "Add this account’s password in Vault, then sign in to see its confirmations.", "Open account in Vault")]
    [InlineData(true, false, "Add this account’s Steam Guard details in Vault to get started.", "Open account in Vault")]
    [InlineData(true, true, "This account isn’t signed in. Connect to Steam to review its trades and market listings.", "Sign in to Steam")]
    public void ASignedOutAccountSaysWhatIsMissing(bool password, bool guard, string message, string button) => AppTest.Run(() =>
    {
        var account = TestVault.Account("Main trader", guard: guard) with { Password = password ? "pw" : "" };
        using var vault = Vault(account);
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal(ConfirmationsState.SignedOut, View(host).State);
            Assert.Equal("Sign in to Steam", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal(message, host.Find<TextBlock>("PanelMessageText").Text);
            Assert.Equal(button, host.Find<Button>("SignInButton").Content);
            Assert.False(host.Find<FrameworkElement>("SignInErrorText").IsVisible);
            Assert.False(host.Find<Button>("RefreshButton").IsEnabled);
            Assert.False(host.Find<FrameworkElement>("PendingBadge").IsVisible);
        });
    });

    [Fact]
    public void ASignedOutAccountShowsTheSignInErrorAndSignsIn() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Main trader", login: "main_login", guard: true) with { Password = "pw" };
        using var vault = Vault(account);
        vault.Model.ConfirmationErrors = vault.Model.ConfirmationErrors.SetItem(account.Id, "Steam rejected the password.");
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal("Steam rejected the password.", host.Find<TextBlock>("SignInErrorText").Text);
            Assert.True(host.Find<FrameworkElement>("LoginText").IsVisible);
            host.SavePng(Pictures, "confirmations-signed-out-error");
            host.Click("SignInButton");
            Assert.Equal(account.Id, Assert.Single(steam.SignIns));
            steam.SignIns.Clear();
        });
    });

    [Fact]
    public void SignInForAnAccountThatNeedsSetupOpensItInTheMainWindow() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Main trader");
        using var vault = Vault(TestVault.Account("Other"), account);
        var steam = new FakeSteam();
        var windows = new RecordingWindows();
        vault.Model.ShowDetails = false;
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.False(vault.Model.ShowDetails);
            host.Click("SignInButton");
            Assert.Equal(account.Id, vault.Model.SelectedID);
            Assert.True(vault.Model.ShowDetails);
            Assert.Equal((WindowID.Main, (Guid?)null), Assert.Single(windows.Opened));
            Assert.Equal(1, windows.Activations);
            Assert.Empty(steam.SignIns);
        }, windows);
    });

    [Fact]
    public void CheckingShowsUntilTheFirstListArrives() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        vault.Model.LoadingConfirmations = vault.Model.LoadingConfirmations.Insert(account.Id);
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal(ConfirmationsState.Checking, View(host).State);
            Assert.Equal("Checking Steam…", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal("Looking for pending trades and market listings.", host.Find<TextBlock>("PanelMessageText").Text);
            Assert.False(host.Find<Button>("RefreshButton").IsEnabled);
            host.SavePng(Pictures, "confirmations-checking");
        });
    });

    [Fact]
    public void AFailedCheckShowsTheErrorAndTriesAgain() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        vault.Model.ConfirmationErrors = vault.Model.ConfirmationErrors.SetItem(account.Id, "Steam didn’t answer. Check your connection and try again.");
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal(ConfirmationsState.Failed, View(host).State);
            Assert.Equal("Couldn’t load confirmations", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal("Steam didn’t answer. Check your connection and try again.", host.Find<TextBlock>("PanelMessageText").Text);
            host.SavePng(Pictures, "confirmations-error");
            steam.Refreshed.Clear();
            host.Click("TryAgainButton");
            Assert.Equal(account.Id, Assert.Single(steam.Refreshed));
        });
    });

    [Fact]
    public void BeforeTheFirstCheckItOffersOne() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            // .onAppear refreshes once.
            Assert.Equal(account.Id, Assert.Single(steam.Refreshed));
            Assert.Equal(ConfirmationsState.Empty, View(host).State);
            Assert.Equal("Ready to check", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal("Refresh to check this account’s pending confirmations.", host.Find<TextBlock>("PanelMessageText").Text);
            host.SavePng(Pictures, "confirmations-ready-to-check");
            host.Click("CheckButton");
            Assert.Equal(2, steam.Refreshed.Count);
            host.Click("RefreshButton");
            Assert.Equal(3, steam.Refreshed.Count);
            steam.Refreshed.Clear();
        });
    });

    [Fact]
    public void AnEmptyListSaysAllCaughtUp() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        SetList(vault, account.Id);
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal("You’re all caught up", host.Find<TextBlock>("PanelTitleText").Text);
            Assert.Equal("No trades or market listings are waiting for your confirmation.", host.Find<TextBlock>("PanelMessageText").Text);
            Assert.False(host.Find<FrameworkElement>("CheckButton").IsVisible);
            Assert.False(host.Find<FrameworkElement>("PendingBadge").IsVisible);
            host.SavePng(Pictures, "confirmations-empty");
        });
    });

    [Fact]
    public void SeveralConfirmationsOfBothKindsAreListed() => AppTest.Run(() =>
    {
        var account = SignedIn("Main trader", "main_login");
        using var vault = Vault(account);
        SetList(vault, account.Id, Trade("1"), Listing("2"), Trade("3", "Trade with a friend whose name is long enough to need more than one line in the row"));
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal(ConfirmationsState.List, View(host).State);
            Assert.Equal("3 pending", host.Find<TextBlock>("PendingCountText").Text);
            Assert.True(host.Find<FrameworkElement>("PendingBadge").IsVisible);
            Assert.True(host.Find<FrameworkElement>("AcceptAllButton").IsVisible);
            var rows = host.All<ConfirmationRow>();
            Assert.Equal(3, rows.Count);
            var trade = FindIn<ConfirmationActionBar>(rows[0], "ActionBar");
            Assert.Equal("Confirm trade", ButtonText(FindIn<Button>(trade, "AcceptButton")));
            Assert.Equal("Revoke offer", ButtonText(FindIn<Button>(trade, "DenyButton")));
            var listing = FindIn<ConfirmationActionBar>(rows[1], "ActionBar");
            Assert.Equal("Confirm listing", ButtonText(FindIn<Button>(listing, "AcceptButton")));
            Assert.Equal("Cancel listing", ButtonText(FindIn<Button>(listing, "DenyButton")));
            Assert.Equal("1 hr, 35 min", FindIn<TextBlock>(rows[0], "AgeText").Text);
            Assert.Equal("1 day, 2 hr", FindIn<TextBlock>(rows[1], "AgeText").Text);
            Assert.Contains("You will give 2 items", Texts(rows[0]));
            host.SavePng(Pictures, "confirmations-list");
        });
    });

    [Fact]
    public void OneConfirmationHasNoAllButtons() => AppTest.Run(() =>
    {
        // The footer shows the login only when it differs from the name (Swift: account.login != account.displayName).
        var account = SignedIn("trader", login: "trader");
        using var vault = Vault(account);
        SetList(vault, account.Id, Listing("2"));
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal("1 pending", host.Find<TextBlock>("PendingCountText").Text);
            Assert.False(host.Find<FrameworkElement>("AcceptAllButton").IsVisible);
            Assert.False(host.Find<FrameworkElement>("DenyAllButton").IsVisible);
            Assert.False(host.Find<FrameworkElement>("LoginText").IsVisible);
        });
    });

    [Fact]
    public void LongNamesAndSummariesStayInsideTheWindow() => AppTest.Run(() =>
    {
        var account = SignedIn("An account name that is far too long to fit on one line of the header", "a_login_that_is_also_very_long_for_the_footer_line");
        using var vault = Vault(account);
        SetList(vault, account.Id,
            Trade("1", "Trade with SomeoneWithAVeryLongSteamPersonaNameThatKeepsGoing", "You will give 12 items including Strange Professional Killstreak Australium Rocket Launcher", "You will receive nothing"),
            Listing("2", "Strange Unusual Burning Flames Team Captain (Factory New) with a long market name"));
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            Assert.Equal(500, host.View.ActualWidth);
            host.SavePng(Pictures, "confirmations-long-names");
        });
    });

    // MARK: Actions

    [Fact]
    public void RowButtonsActOnExactlyThatConfirmation() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        Confirmation[] list = [Trade("1"), Listing("2")];
        SetList(vault, account.Id, list);
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            var rows = host.All<ConfirmationRow>();
            ClickIn(host, rows[1], "AcceptButton");
            ClickIn(host, host.All<ConfirmationRow>()[0], "DenyButton");
            Assert.Equal(2, steam.Responses.Count);
            Assert.Equal([list[1]], steam.Responses[0].Confirmations);
            Assert.True(steam.Responses[0].Accept);
            Assert.Equal(account.Id, steam.Responses[0].AccountID);
            Assert.Equal([list[0]], steam.Responses[1].Confirmations);
            Assert.False(steam.Responses[1].Accept);
        });
    });

    [Fact]
    public void WhileAResponseRunsTheListIsBusy() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        SetList(vault, account.Id, Trade("1"), Listing("2"), Trade("3"));
        var steam = new FakeSteam { HoldResponses = new TaskCompletionSource() };
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            ClickIn(host, host.All<ConfirmationRow>()[0], "AcceptButton");
            Assert.True(View(host).Busy);
            Assert.True(host.Find<FrameworkElement>("ListSpinner").IsVisible);
            Assert.False(host.Find<FrameworkElement>("ConfirmationList").IsEnabled);
            Assert.False(host.Find<Button>("AcceptAllButton").IsEnabled);
            Assert.False(host.Find<Button>("RefreshButton").IsEnabled);
            host.SavePng(Pictures, "confirmations-batch-running");
            steam.HoldResponses.SetResult();
            WaitFor(() => !View(host).Busy, "the response to finish");
            Assert.True(host.Find<Button>("RefreshButton").IsEnabled);
            Assert.False(host.Find<FrameworkElement>("ListSpinner").IsVisible);
            steam.HoldResponses = new TaskCompletionSource();
            steam.Responses.Clear();
        });
    });

    [Fact]
    public void AcceptAllAsksFirstAndActsOnTheListTheUserSaw() => AppTest.Run(() =>
    {
        var account = SignedIn("Main trader");
        using var vault = Vault(account);
        Confirmation[] shown = [Trade("1"), Listing("2")];
        SetList(vault, account.Id, shown);
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            host.Click("AcceptAllButton");
            var alert = Alert(host.Window);
            Assert.Equal("Accept all 2 for Main trader?", alert.Title);
            Assert.Equal("Steam applies these immediately.", alert.Message);
            Assert.Equal(["Accept all", "Cancel"], alert.Buttons);
            ViewHarness.SavePng(SheetPicture(host.Window), Pictures, "confirmations-accept-all-alert");

            // A third confirmation arrives while the dialog is open: the user did not see it, so it is left alone.
            SetList(vault, account.Id, [.. shown, Trade("3")]);
            host.Drain();
            PressAlert(host.Window, "Accept all");
            var response = Assert.Single(steam.Responses);
            Assert.Equal(shown, response.Confirmations);
            Assert.True(response.Accept);
        });
    });

    [Fact]
    public void DenyAllIsDestructiveAndCancelDoesNothing() => AppTest.Run(() =>
    {
        var account = SignedIn("Main trader");
        using var vault = Vault(account);
        Confirmation[] shown = [Trade("1"), Listing("2"), Trade("3")];
        SetList(vault, account.Id, shown);
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            host.Click("DenyAllButton");
            var alert = Alert(host.Window);
            Assert.Equal("Deny all 3 for Main trader?", alert.Title);
            Assert.Equal(["Deny all", "Cancel"], alert.Buttons);
            var sheet = SheetHost.Current(host.Window)!;
            var deny = Descendants(sheet.Content).OfType<Button>().First(b => (string)b.Content == "Deny all");
            Assert.Equal(AlertRole.Destructive, ((AlertButton)deny.Tag).Role);
            Assert.False(deny.IsDefault);

            PressAlert(host.Window, "Cancel");
            Assert.Empty(steam.Responses);
            Assert.False(HasAlert(host.Window));

            host.Click("DenyAllButton");
            PressAlert(host.Window, "Deny all");
            var response = Assert.Single(steam.Responses);
            Assert.Equal(shown, response.Confirmations);
            Assert.False(response.Accept);
        });
    });

    [Fact]
    public void TheDialogClosesWithTheView() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        SetList(vault, account.Id, Trade("1"), Listing("2"));
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            host.Click("AcceptAllButton");
            Assert.True(HasAlert(host.Window));
            host.Window.Content = null;
            host.Drain();
            Assert.False(HasAlert(host.Window));
            host.Window.Content = host.View;
            host.Drain();
        });
        Assert.Empty(steam.Responses);
    });

    [Fact]
    public void DoneCallsTheWindowsAction() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        var steam = new FakeSteam();
        var done = 0;
        ViewHarness.Run(() => steam.View(account.Id, () => done++), vault.Model, host =>
        {
            var button = host.Find<Button>("DoneButton");
            Assert.True(button.IsCancel);
            host.Click(button);
            Assert.Equal(1, done);
        });
    });

    [Fact]
    public void SigningInRefreshesAndClosesTheDetails() => AppTest.Run(() =>
    {
        var account = SignedIn() with { WebSession = null };
        using var vault = Vault(account);
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            steam.Refreshed.Clear();
            vault.Model.SetSession(Session(), account.Id);
            host.Drain();
            Assert.Equal(account.Id, Assert.Single(steam.Refreshed));
        });
    });

    // MARK: Details

    [Fact]
    public void ARowOpensItsDetailsAndBackCloses() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        var trade = Trade("1");
        SetList(vault, account.Id, trade, Listing("2"));
        var steam = new FakeSteam();
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            ClickIn(host, host.All<ConfirmationRow>()[0], "DetailsButton");
            Assert.Equal(ConfirmationsState.Detail, View(host).State);
            Assert.Equal(680, host.View.ActualWidth);
            Assert.Equal(640, host.View.ActualHeight);
            var detail = Assert.Single(host.All<ConfirmationDetailView>());
            Assert.Equal("Trade with Gabe", FindIn<TextBlock>(detail, "HeadlineText").Text);
            Assert.Equal("1", Assert.Single(steam.DetailRequests));
            Assert.True(FindIn<FrameworkElement>(detail, "LoadingPanel").IsVisible);
            Assert.False(FindIn<FrameworkElement>(detail, "ActionBar").IsEnabled);
            host.SavePng(Pictures, "confirmation-detail-loading");

            host.Click(FindIn<Button>(detail, "BackButton"));
            Assert.Equal(ConfirmationsState.List, View(host).State);
            Assert.Empty(host.All<ConfirmationDetailView>());
            steam.DetailRequests.Clear();
        });
    });

    [Fact]
    public void DetailsThatFailSayWhyAndTryAgain() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        SetList(vault, account.Id, Trade("1"));
        var steam = new FakeSteam { Details = _ => Task.FromException<ConfirmationDetails>(SteamWebError.SessionExpired) };
        ViewHarness.RunInLightAndDark(() => steam.View(account.Id), vault.Model, host =>
        {
            ClickIn(host, host.All<ConfirmationRow>()[0], "DetailsButton");
            var detail = Assert.Single(host.All<ConfirmationDetailView>());
            WaitFor(() => FindIn<FrameworkElement>(detail, "ErrorPanel").IsVisible, "the error");
            Assert.Equal(SteamWebError.SessionExpired.Message, FindIn<TextBlock>(detail, "ErrorText").Text);
            Assert.Contains("Couldn’t load details", Texts(detail));
            Assert.False(FindIn<FrameworkElement>(detail, "Page").IsVisible);
            Assert.False(FindIn<FrameworkElement>(detail, "ActionBar").IsEnabled);
            host.SavePng(Pictures, "confirmation-detail-error");
            host.Click(FindIn<Button>(detail, "TryAgainButton"));
            Assert.Equal(2, steam.DetailRequests.Count);
            steam.DetailRequests.Clear();
        });
    });

    [Fact]
    public void AConfirmationThatLeavesTheListClosesItsDetails() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        SetList(vault, account.Id, Trade("1"), Listing("2"));
        var steam = new FakeSteam();
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            ClickIn(host, host.All<ConfirmationRow>()[0], "DetailsButton");
            // Same id with a new nonce is a different confirmation.
            SetList(vault, account.Id, Trade("1") with { Nonce = "other" }, Listing("2"));
            host.Drain();
            Assert.Equal(ConfirmationsState.List, View(host).State);
            Assert.Empty(host.All<ConfirmationDetailView>());
        });
    });

    [PlatformWebViewFact]
    public void LoadedDetailsShowInTheWebViewAndTheActionsActOnThatConfirmation() => AppTest.Run(() =>
    {
        var account = SignedIn();
        using var vault = Vault(account);
        var trade = Trade("1");
        SetList(vault, account.Id, trade, Listing("2"));
        var steam = new FakeSteam
        {
            Details = _ => Task.FromResult(new ConfirmationDetails { Html = "<html><body><div class=\"tradeoffer\">Gabe offers 1 key</div><img src=\"https://steamcommunity.com/a.png\"></body></html>" }),
        };
        ViewHarness.Run(() => steam.View(account.Id), vault.Model, host =>
        {
            ClickIn(host, host.All<ConfirmationRow>()[0], "DetailsButton");
            var detail = Assert.Single(host.All<ConfirmationDetailView>());
            var page = FindIn<WebContentView>(detail, "Page");
            WaitFor(() => page.State is WebContentState.Ready or WebContentState.Failed or WebContentState.RuntimeMissing, "the page");
            Assert.Equal(WebContentState.Ready, page.State);
            Assert.Contains("Gabe offers 1 key", page.Html);
            // Only the document itself is answered: the page loads nothing from the network.
            Assert.Equal(1, page.AnsweredRequests);
            var bar = FindIn<ConfirmationActionBar>(detail, "ActionBar");
            WaitFor(() => bar.IsEnabled, "the actions to be enabled");
            host.Click(FindIn<Button>(bar, "AcceptButton"));
            var response = Assert.Single(steam.Responses);
            Assert.Equal([trade], response.Confirmations);
            Assert.True(response.Accept);
        });
        var idle = WebContentSession.WhenIdle;
        WaitFor(() => idle.IsCompleted, "the web view engine to exit");
    });

    // MARK: Relative time

    [Theory]
    [InlineData(0, "0 sec")]
    [InlineData(42, "42 sec")]
    [InlineData(60, "1 min")]
    [InlineData(95 * 60, "1 hr, 35 min")]
    [InlineData(3600, "1 hr")]
    [InlineData(3600 + 5, "1 hr")]
    [InlineData(26 * 3600, "1 day, 2 hr")]
    [InlineData(3 * 86400 + 60, "3 days")]
    [InlineData(15 * 86400, "2 wk, 1 day")]
    [InlineData(400 * 86400, "1 yr, 5 wk")]
    public void RelativeAgeUsesTheTwoLargestUnits(int seconds, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, RelativeTime.Format(now.AddSeconds(-seconds), now));
    }
}
