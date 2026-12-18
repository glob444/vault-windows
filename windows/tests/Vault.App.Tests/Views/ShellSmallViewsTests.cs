using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;

namespace Vault.App.Tests.Views;

/// <summary>The Guard code views, the trade hold badge, Avatar, GroupLogoView, LockedView and FooterBar.</summary>
[Collection(WpfCollection.Name)]
public sealed class ShellSmallViewsTests
{
    /// <summary>A fixed Steam time, so a code can be compared and the ring stands still.</summary>
    private const long Time = 1_781_000_020;

    /// <summary>Room around a few views shown side by side (padding, not a margin: a picture starts at the element's own corner).</summary>
    private static Border Row(StackPanel views) => new() { Padding = new Thickness(8), Child = views };

    // MARK: AccountRowGuard

    [Fact]
    public void RowGuardShowsTheCodeAndFollowsOnlyTheClock() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var account = ShellFix.Find(model, ShellFix.Alpha);
        ViewHarness.RunInLightAndDark(() => new AccountRowGuard { Account = account }, model, host =>
        {
            model.GuardClock.Update(Time);
            host.Drain();
            var code = host.Find<TrimmedText>("CodeText");
            var first = model.GuardClock.Code(account);
            Assert.NotNull(first);
            Assert.Equal(5, first.Length);
            Assert.Equal(first, code.Text);
            Assert.True(ShellFix.Shows(code));
            Assert.False(host.Find<TextBlock>("NoGuardText").IsVisible);
            Assert.False(host.Find<TextBlock>("HiddenCodeText").IsVisible);
            Assert.False(host.Find<Canvas>("CopiedLayer").IsVisible);
            var ring = host.Find<CountdownRing>("Ring");
            Assert.True(ShellFix.Shows(ring));
            Assert.Equal(model.GuardClock.SecondsRemaining, ring.Seconds);
            _ = host.SavePng(ShellFix.Pictures, "row-guard-code", scale: 2);

            // The clock alone moves the view: the next 30 second window has another code.
            model.GuardClock.Update(Time + 30);
            host.Drain();
            Assert.Equal(model.GuardClock.Code(account), code.Text);
            Assert.NotEqual(first, code.Text);
            model.GuardClock.Update(Time + 31);
            host.Drain();
            Assert.Equal(model.GuardClock.SecondsRemaining, ring.Seconds);
            host.AssertQuietRefresh(model.GuardClock);
        });
    });

    [Fact]
    public void RowGuardHidesTheCodeWhenAsked() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var account = ShellFix.Find(vault.Model, ShellFix.Alpha);
        ViewHarness.RunInLightAndDark(() => new AccountRowGuard { Account = account, HideCode = true }, vault.Model, host =>
        {
            Assert.True(ShellFix.Shows(host.Find<TextBlock>("HiddenCodeText")));
            Assert.Equal("•••••", host.Find<TextBlock>("HiddenCodeText").Text);
            Assert.False(host.Find<TrimmedText>("CodeText").IsVisible);
            Assert.False(host.Find<TextBlock>("NoGuardText").IsVisible);
            Assert.True(host.Find<CountdownRing>("Ring").IsVisible);
            _ = host.SavePng(ShellFix.Pictures, "row-guard-hidden", scale: 2);
        });
    });

    [Fact]
    public void RowGuardSaysNoGuardWithoutSecrets() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var account = ShellFix.Find(vault.Model, ShellFix.Charlie);
        // Hiding codes does not hide "no guard": Swift tests `hideCode && account.hasGuard`.
        foreach (var hide in new[] { false, true })
        {
            ViewHarness.RunInLightAndDark(() => new AccountRowGuard { Account = account, HideCode = hide }, vault.Model, host =>
            {
                Assert.True(ShellFix.Shows(host.Find<TextBlock>("NoGuardText")));
                Assert.Equal("no guard", host.Find<TextBlock>("NoGuardText").Text);
                Assert.False(host.Find<TrimmedText>("CodeText").IsVisible);
                Assert.False(host.Find<TextBlock>("HiddenCodeText").IsVisible);
                Assert.False(host.Find<CountdownRing>("Ring").IsVisible);
                if (!hide) _ = host.SavePng(ShellFix.Pictures, "row-guard-none", scale: 2);
            });
        }
    });

    [Fact]
    public void RowGuardShowsCopiedOverTheCodeWithoutMovingAnything() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var account = ShellFix.Find(vault.Model, ShellFix.Alpha);
        ViewHarness.RunInLightAndDark(() => new AccountRowGuard { Account = account }, vault.Model, host =>
        {
            var view = (AccountRowGuard)host.View;
            var slot = host.Find<Grid>("CodeSlot");
            var width = host.View.ActualWidth;
            view.Copied = true;
            host.Drain();
            Assert.True(host.Find<Canvas>("CopiedLayer").IsVisible);
            Assert.Contains("Copied", ShellFix.Texts(host.View));
            Assert.Equal(0, slot.Opacity);
            // The code keeps its room, so nothing next to it moves.
            Assert.Equal(width, host.View.ActualWidth);
            _ = host.SavePng(ShellFix.Pictures, "row-guard-copied", scale: 2);
            view.Copied = false;
            host.Drain();
            Assert.False(host.Find<Canvas>("CopiedLayer").IsVisible);
            Assert.Equal(1, slot.Opacity);
        });
    });

    // MARK: AccountGuardPanel

    [Fact]
    public void GuardPanelShowsCodeAndSecondsAndFollowsTheClock() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var account = ShellFix.Find(model, ShellFix.Alpha);
        ViewHarness.RunInLightAndDark(() => new AccountGuardPanel { Account = account }, model, host =>
        {
            model.GuardClock.Update(Time);
            host.Drain();
            Assert.Contains("LOGIN CODE", ShellFix.Texts(host.View));
            Assert.Equal(model.GuardClock.Code(account), host.Find<TrimmedText>("CodeText").Text);
            Assert.Equal("20", host.Find<TextBlock>("SecondsText").Text);
            Assert.Equal(20, host.Find<CountdownRing>("Ring").Seconds);
            _ = host.SavePng(ShellFix.Pictures, "guard-panel", scale: 2);
            model.GuardClock.Update(Time + 5);
            host.Drain();
            Assert.Equal("15", host.Find<TextBlock>("SecondsText").Text);
            host.AssertQuietRefresh(model.GuardClock);
        }, width: 420, height: 90);
    });

    [Fact]
    public void GuardPanelShowsADashWithoutGuard() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var account = ShellFix.Find(vault.Model, ShellFix.Charlie);
        ViewHarness.RunInLightAndDark(() => new AccountGuardPanel { Account = account }, vault.Model, host =>
        {
            Assert.Equal("—", host.Find<TrimmedText>("CodeText").Text);
            _ = host.SavePng(ShellFix.Pictures, "guard-panel-no-guard", scale: 2);
        }, width: 420, height: 90);
    });

    // MARK: TradeHoldBadge

    [Fact]
    public void TradeHoldBadgeShowsWhatIsLeftAndHidesWhenTheHoldIsOver() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var start = DateTimeOffset.FromUnixTimeSeconds(Time).AddDays(-2);
        ViewHarness.RunInLightAndDark(() => new TradeHoldBadge { Start = start }, model, host =>
        {
            model.GuardClock.Update(Time);
            host.Drain();
            var badge = (TradeHoldBadge)host.View;
            Assert.True(badge.IsVisible);
            Assert.Equal("13d", host.Find<TextBlock>("LabelText").Text);
            var ends = AccountDateText.AbbreviatedShortTime(start.AddDays(15));
            Assert.Equal($"Trade hold ends {ends}", Ui.GetHelp(badge));
            Assert.Equal($"Trade hold, 13d left, ends {ends}", AutomationProperties.GetName(badge));
            _ = host.SavePng(ShellFix.Pictures, "trade-hold-badge", scale: 2);

            // The last hours and minutes, rounded up.
            model.GuardClock.Update(Time + 13 * 86_400 - 5 * 3_600 + 1);
            host.Drain();
            Assert.Equal("5h", host.Find<TextBlock>("LabelText").Text);
            model.GuardClock.Update(Time + 13 * 86_400 - 30);
            host.Drain();
            Assert.Equal("1m", host.Find<TextBlock>("LabelText").Text);

            // Over: the badge takes no room at all.
            model.GuardClock.Update(Time + 13 * 86_400);
            host.Drain();
            Assert.Equal(Visibility.Collapsed, badge.Visibility);
            Assert.Equal("", AutomationProperties.GetName(badge));

            model.GuardClock.Update(Time);
            host.Drain();
            Assert.Equal(Visibility.Visible, badge.Visibility);
            host.AssertQuietRefresh(model.GuardClock);
        });
    });

    [Fact]
    public void TradeHoldBadgeDetailedSpellsItOut() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var start = DateTimeOffset.FromUnixTimeSeconds(Time).AddDays(-2);
        ViewHarness.RunInLightAndDark(() => new TradeHoldBadge { Start = start, Detailed = true }, model, host =>
        {
            model.GuardClock.Update(Time);
            host.Drain();
            var ends = AccountDateText.AbbreviatedShortTime(start.AddDays(15));
            Assert.Equal($"Trade hold · 13d left · ends {ends}", host.Find<TextBlock>("LabelText").Text);
            _ = host.SavePng(ShellFix.Pictures, "trade-hold-badge-detailed", scale: 2);
        });
    });

    [Fact]
    public void TradeHoldBadgeWithoutStartIsGone() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        ViewHarness.Run(() => new StackPanel { Children = { new TradeHoldBadge(), new TextBlock { Text = "after" } } }, vault.Model, host =>
        {
            var badge = host.All<TradeHoldBadge>().Single();
            Assert.Equal(Visibility.Collapsed, badge.Visibility);
            Assert.Equal(0, badge.ActualHeight);
        });
    });

    // MARK: Avatar and GroupLogoView

    [Fact]
    public void AvatarShowsInitialsInTheGroupColor() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => Row(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new Avatar { Account = ShellFix.Find(model, ShellFix.Alpha), Margin = new Thickness(4) },
                new Avatar { Account = ShellFix.Find(model, ShellFix.Golf), Margin = new Thickness(4) },
                new Avatar { Account = ShellFix.Find(model, ShellFix.India), Margin = new Thickness(4) },
                new Avatar { Account = ShellFix.Find(model, ShellFix.Delta), Size = 28, Margin = new Thickness(4) },
            },
        }), model, host =>
        {
            var tiles = host.All<AvatarTile>();
            Assert.Equal(4, tiles.Count);
            Assert.Equal("AT", tiles[0].Initials);
            Assert.Equal(Metrics.Avatar, tiles[0].Size);
            Assert.Equal(ColorHex.Parse("#5E5CE6"), Assert.IsType<System.Windows.Media.SolidColorBrush>(tiles[0].Fill).Color);
            // No group: the tile's own gray.
            Assert.Null(tiles[1].Fill);
            Assert.True(tiles[2].IsArchived);
            Assert.False(tiles[0].IsArchived);
            Assert.Equal(28, tiles[3].Size);
            _ = host.SavePng(ShellFix.Pictures, "avatars", scale: 2);
        });
    });

    [Fact]
    public void GroupLogoViewShowsTheLogoOrTheColorDot() => AppTest.Run(() =>
    {
        var groups = ShellFix.Groups;
        ViewHarness.RunInLightAndDark(() => Row(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new GroupLogoView { Group = groups[0], Margin = new Thickness(4) },
                new GroupLogoView { Group = groups[1], Margin = new Thickness(4) },
                new GroupLogoView { Margin = new Thickness(4) },
                new GroupLogoView { Group = groups[1], Size = 32, Margin = new Thickness(4) },
            },
        }), null, host =>
        {
            var views = host.All<GroupLogoView>();
            // A group without a logo: the dot in the group's color.
            Assert.False(views[0].HasLogo);
            Assert.True(ShellFix.Shows(ShellFix.In<Grid>(views[0], "ColorDot")));
            Assert.False(ShellFix.In<Image>(views[0], "LogoImage").IsVisible);
            Assert.Equal(ColorHex.Parse("#5E5CE6"),
                Assert.IsType<System.Windows.Media.SolidColorBrush>(ShellFix.In<Ellipse>(views[0], "DotFill").Fill).Color);
            // A group with a logo: the picture, at the asked size.
            Assert.True(views[1].HasLogo);
            Assert.True(ShellFix.Shows(ShellFix.In<Image>(views[1], "LogoImage")));
            Assert.False(ShellFix.In<Grid>(views[1], "ColorDot").IsVisible);
            Assert.Equal(16, views[1].ActualWidth);
            Assert.Equal(32, views[3].ActualWidth);
            Assert.Equal(32, views[3].ActualHeight);
            // No group: the gray dot.
            Assert.False(views[2].HasLogo);
            Assert.True(ShellFix.Shows(ShellFix.In<Grid>(views[2], "ColorDot")));
            _ = host.SavePng(ShellFix.Pictures, "group-logo-views", scale: 4);
        });
    });

    // MARK: LockedView

    [Fact]
    public void LockedViewOffersUnlockOnly() => AppTest.Run(() =>
    {
        using var vault = ShellFix.LockedVault();
        ViewHarness.RunInLightAndDark(() => new LockedView(), vault.Model, host =>
        {
            Assert.Equal(["Vault is locked", "Unlock"], ShellFix.Texts(host.View));
            Assert.True(host.Find<Button>("UnlockButton").IsDefault);
            Assert.False(host.Find<Button>("RecoverButton").IsVisible);
            Assert.False(host.Find<TextBlock>("ErrorText").IsVisible);
            _ = host.SavePng(ShellFix.Pictures, "locked");
            // An isolated model has nothing to unlock from: the click reaches the model and changes nothing.
            host.Click("UnlockButton");
            Assert.False(vault.Model.Unlocked);
        }, width: 300, height: 400);
    });

    [Fact]
    public void LockedViewShowsTheErrorAndStartsRecovery() => AppTest.Run(() =>
    {
        var keys = new VaultRecoveryKeys(() => null, () => throw new InvalidOperationException("not in this test"), () => { });
        using var vault = ShellFix.LockedVault(keys);
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new LockedView(), model, host =>
        {
            model.ErrorMessage = "Windows Hello is not set up on this PC. Vault could not check that it is you.";
            host.Drain();
            var error = host.Find<TextBlock>("ErrorText");
            Assert.True(ShellFix.Shows(error));
            Assert.Equal(model.ErrorMessage, error.Text);
            // A long message wraps inside the 300 wide list column.
            Assert.True(error.ActualWidth <= 260);
            Assert.True(error.ActualHeight > 20);
            Assert.True(ShellFix.Shows(host.Find<Button>("RecoverButton")));
            _ = host.SavePng(ShellFix.Pictures, "locked-error-and-recovery");

            host.Click("RecoverButton");
            Assert.True(model.ShowingRecovery);
            model.ShowingRecovery = false;
            model.ErrorMessage = null;
        }, width: 300, height: 400);
    });

    // MARK: FooterBar

    [Fact]
    public void FooterBarOfTheCompactWindow() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var windows = new ShellWindows();
        ViewHarness.RunInLightAndDark(() => new FooterBar(), model, host =>
        {
            model.SelectedID = ShellFix.Alpha;
            model.StatusMessage = null;
            host.Drain();
            Assert.Equal(40, host.View.ActualHeight);
            Assert.False(host.Find<Button>("OpenVaultButton").IsVisible);
            Assert.False(host.Find<Button>("QuitButton").IsVisible);
            Assert.False(host.Find<TextBlock>("StatusText").IsVisible);
            Assert.False(host.Find<ContentControl>("PendingCountBadge").IsVisible);
            var confirmations = host.Find<Button>("ConfirmationsButton");
            Assert.True(confirmations.IsEnabled);
            Assert.Equal("Open confirmations for Alpha Trader", Ui.GetHelp(confirmations));
            Assert.Equal("Confirmations", AutomationProperties.GetName(confirmations));
            Assert.Equal("Show sidebar and details (Ctrl+Shift+D)", Ui.GetHelp(host.Find<Button>("ExpandButton")));
            Assert.Equal("Lock Vault", AutomationProperties.GetName(host.Find<Button>("LockButton")));
            Assert.Equal("lock", Ui.GetIcon(host.Find<Button>("LockButton")));
            _ = host.SavePng(ShellFix.Pictures, "footer-compact");

            // Confirmations: selects the account and opens its window.
            var opened = windows.Opened.Count;
            host.Click("ConfirmationsButton");
            Assert.Equal((WindowID.Confirmations, (Guid?)ShellFix.Alpha), windows.Opened[^1]);
            Assert.Equal(opened + 1, windows.Opened.Count);

            // A pending count and a status message.
            model.Confirmations = model.Confirmations.SetItem(ShellFix.Alpha,
                [new Confirmation { Id = "1", Nonce = "n", Type = 2 }, new Confirmation { Id = "2", Nonce = "n", Type = 3 }]);
            model.StatusMessage = "Imported 3, skipped 1 already present";
            host.Drain();
            Assert.True(ShellFix.Shows(host.Find<ContentControl>("PendingCountBadge")));
            Assert.Equal("2", host.Find<TextBlock>("PendingCountText").Text);
            Assert.Equal("Confirmations, 2 pending", AutomationProperties.GetName(confirmations));
            var status = host.Find<TextBlock>("StatusText");
            Assert.True(ShellFix.Shows(status));
            Assert.Equal("Imported 3, skipped 1 already present", status.Text);
            _ = host.SavePng(ShellFix.Pictures, "footer-compact-pending-and-status");

            // Settings.
            var settings = windows.SettingsOpened;
            host.Click("SettingsButton");
            Assert.Equal(settings + 1, windows.SettingsOpened);

            // No selection, or an archived one: nothing to open.
            model.SelectedID = null;
            host.Drain();
            Assert.False(confirmations.IsEnabled);
            Assert.Equal("Select an account first", Ui.GetHelp(confirmations));
            model.SelectedID = ShellFix.India;
            host.Drain();
            Assert.False(confirmations.IsEnabled);

            model.Confirmations = model.Confirmations.Remove(ShellFix.Alpha);
            model.StatusMessage = null;
            model.SelectedID = ShellFix.Alpha;
        }, windows, width: 300, height: 40);
    });

    [Fact]
    public void FooterBarExpandButtonTogglesTheDetails() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.ShowDetails = false;
        ViewHarness.Run(() => new FooterBar(), model, host =>
        {
            // The harness window is not the main window, so the pane changes at once, without an animation.
            host.Click("ExpandButton");
            Assert.True(model.ShowDetails);
            host.Click("ExpandButton");
            Assert.False(model.ShowDetails);
        }, new ShellWindows(), width: 300, height: 40);
    });

    [Fact]
    public void FooterBarLockButtonLocksAndAsksToUnlock() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new FooterBar(), model, host =>
        {
            host.Click("LockButton");
            Assert.False(model.Unlocked);
            var button = host.Find<Button>("LockButton");
            Assert.Equal("Unlock Vault", AutomationProperties.GetName(button));
            Assert.Equal("Unlock Vault", Ui.GetHelp(button));
            Assert.Equal("lock.open", Ui.GetIcon(button));
            Assert.False(host.Find<Button>("ConfirmationsButton").IsEnabled);
            _ = host.SavePng(ShellFix.Pictures, "footer-compact-locked");
            // Unlock goes to the model; an isolated model has nothing to unlock from.
            host.Click("LockButton");
            Assert.False(model.Unlocked);
        }, new ShellWindows(), width: 300, height: 40);
    });

    [Fact]
    public void FooterBarOfTheTrayPanelOpensVaultAndQuits() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        var windows = new ShellWindows();
        ViewHarness.RunInLightAndDark(() => new FooterBar { ShowOpen = true }, model, host =>
        {
            model.StatusMessage = "A status the tray panel does not show";
            host.Drain();
            Assert.True(ShellFix.Shows(host.Find<Button>("OpenVaultButton")));
            Assert.True(ShellFix.Shows(host.Find<Button>("QuitButton")));
            Assert.False(host.Find<Button>("ExpandButton").IsVisible);
            Assert.False(host.Find<TextBlock>("StatusText").IsVisible);
            Assert.Equal("Quit Vault", AutomationProperties.GetName(host.Find<Button>("QuitButton")));
            _ = host.SavePng(ShellFix.Pictures, "footer-tray");

            var opened = windows.Opened.Count;
            var activations = windows.Activations;
            host.Click("OpenVaultButton");
            Assert.Equal((WindowID.Main, (Guid?)null), windows.Opened[^1]);
            Assert.Equal(opened + 1, windows.Opened.Count);
            Assert.Equal(activations + 1, windows.Activations);

            var quits = windows.Quits;
            host.Click("QuitButton");
            Assert.Equal(quits + 1, windows.Quits);
            model.StatusMessage = null;
        }, windows, width: 320, height: 40);
    });

    [Fact]
    public void FooterBarCtrlQQuitsOnlyInTheTrayPanel() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        foreach (var showOpen in new[] { true, false })
        {
            var windows = new ShellWindows();
            ViewHarness.Run(() => new FooterBar { ShowOpen = showOpen }, vault.Model, host =>
            {
                var binding = host.Window.InputBindings.OfType<System.Windows.Input.KeyBinding>()
                    .Single(candidate => candidate.Key == System.Windows.Input.Key.Q && candidate.Modifiers == System.Windows.Input.ModifierKeys.Control);
                Assert.Equal(showOpen, binding.Command.CanExecute(null));
                if (showOpen) binding.Command.Execute(null);
                Assert.Equal(showOpen ? 1 : 0, windows.Quits);
            }, windows, width: 320, height: 40);
        }
    });
}
