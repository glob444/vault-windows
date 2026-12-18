using System.Windows;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// Port of Tests/VaultAppTests/BrowserReceiptOverlayTests.swift, test for test. Where Swift reads the panel's
/// frame, these read the size the overlay gives the visible panel (<c>PanelSize</c>); the window itself is
/// larger by the transparent room for the shadow. The last test states the Windows rule for a file dialog
/// with window descriptions, where Swift gives the bounds of the dialog's twin window.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class BrowserReceiptOverlayTests
{
    private const string Profile = @"C:\vault-test-no-such-folder\nonexistent-overlay-fixture";
    private const string Executable = @"C:\vault-test-no-such-folder\not-a-running-browser.exe";

    /// <summary><c>NSHostingController(rootView: view).sizeThatFits(in: NSSize(width: 360, height: 10_000))</c>.</summary>
    internal static Size SizeThatFits(FrameworkElement view)
    {
        AppTest.Drain();
        view.Measure(new Size(360, double.PositiveInfinity));
        return view.DesiredSize;
    }

    private static ExternalWindow Window(nint handle, PixelRect bounds, string className = "Chrome_WidgetWin_1", bool enabled = true, nint owner = 0) =>
        new(handle, ProcessId: 4242, ThreadId: 1, bounds, Scale: 1, IsVisible: true, IsMinimized: false, IsCloaked: false, IsEnabled: enabled,
            IsTopmost: false, IsToolWindow: false, IsNonActivating: false, className, owner);

    [Fact]
    public void TestReceiptHasUsableSizeBeforeItsWindowIsShown() => AppTest.Run(() =>
    {
        var receipt = new BrowserCaptureReceipt(SteamDetail.TradeURL, SteamDetailCaptureResult.OutcomeKind.Saved, "Saved",
            "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=fixture1", null, "Trade URL");
        var view = new ReceiptOverlayView { Receipt = receipt, AccountName = "fixture", DisplayName = "Fixture account", Close = () => { } };
        var size = SizeThatFits(view);
        Assert.Equal(360, size.Width);
        Assert.True(size.Height > 180, $"height {size.Height}");
        Assert.True(size.Height < 480, $"height {size.Height}");
        using var overlay = new BrowserReceiptOverlay();
        overlay.Show(receipt, new Account { DisplayName = "Fixture account", Login = "fixture" }, Profile, Executable);
        Assert.Equal(360, overlay.PanelSize.Width);
        Assert.True(overlay.PanelSize.Height > 180, $"height {overlay.PanelSize.Height}");
        Assert.Equal(360 + BrowserReceiptOverlay.ShadowRoom.Left + BrowserReceiptOverlay.ShadowRoom.Right, overlay.Panel?.Width);
        Assert.Equal(overlay.PanelSize.Height + BrowserReceiptOverlay.ShadowRoom.Top + BrowserReceiptOverlay.ShadowRoom.Bottom, overlay.Panel?.Height);
        // canBecomeKey and canBecomeMain: the panel never takes the keyboard and is never activated.
        Assert.Equal(false, overlay.Panel?.Focusable);
        Assert.Equal(false, overlay.Panel?.ShowActivated);
        Assert.Equal(false, overlay.Panel?.IsVisible);
        overlay.Dismiss();
        Assert.Null(overlay.Panel);
    });

    [Fact]
    public void TestSecondReceiptJoinsTheFirstInsteadOfReplacingIt() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fixture account", Login = "fixture" };
        var key = new BrowserCaptureReceipt(SteamDetail.BackpackAPIKey, SteamDetailCaptureResult.OutcomeKind.Saved, "Saved", "fixture-key", null, null);
        var token = new BrowserCaptureReceipt(SteamDetail.BackpackAccessToken, SteamDetailCaptureResult.OutcomeKind.Saved, "Saved", "fixture-token", null, null);
        using var overlay = new BrowserReceiptOverlay();
        overlay.Show(key, account, Profile, Executable);
        var oneHeight = overlay.PanelSize.Height;
        Assert.True(oneHeight > 0);
        overlay.Show(token, account, Profile, Executable);
        Assert.Equal(new[] { SteamDetail.BackpackAccessToken, SteamDetail.BackpackAPIKey }, overlay.Receipts.Select(receipt => receipt.Detail));
        Assert.True(overlay.PanelSize.Height > oneHeight, $"{overlay.PanelSize.Height} > {oneHeight}");
        Assert.True(overlay.PanelSize.Height <= 480);
        overlay.Show(key, new Account { DisplayName = "Other", Login = "other" }, Profile, Executable);
        Assert.Equal(new[] { key.Id }, overlay.Receipts.Select(receipt => receipt.Id)); // another account never inherits these cards
        overlay.Dismiss();
        Assert.True(overlay.Receipts.IsEmpty);
    });

    [Fact]
    public void TestOverlayNeverMatchesAnotherProfileOrPersonalChrome() => AppTest.Run(() =>
    {
        const string profile = @"C:\vault-test-no-such-folder\fixture-profile";
        const string executable = @"C:\vault-test-no-such-folder\Test Chrome\chrome.exe";
        string[] arguments = [executable, $"--user-data-dir={profile}"];
        Assert.True(BrowserReceiptOverlay.MatchesAccount(arguments, profile, executable));
        Assert.False(BrowserReceiptOverlay.MatchesAccount([executable], profile, executable));
        Assert.False(BrowserReceiptOverlay.MatchesAccount([executable, @"--user-data-dir=C:\vault-test-no-such-folder\other-profile"], profile, executable));
        Assert.False(BrowserReceiptOverlay.MatchesAccount([@"C:\vault-test-no-such-folder\Other Chrome\chrome.exe", arguments[1]], profile, executable));
        // Windows: Chrome's helpers are chrome.exe too; one of them is never the browser.
        Assert.False(BrowserReceiptOverlay.MatchesAccount([.. arguments, "--type=utility"], profile, executable));
    });

    [Fact]
    public void TestReceiptStaysInsideBrowserAndVisibleDisplayOnMultipleScreens() => AppTest.Run(() =>
    {
        // A second monitor to the left of the primary one, its taskbar at the bottom. On Windows y grows downwards.
        var display = new PixelRect(-1440, 0, 1440, 876);
        var browser = new PixelRect(-1200, 0, 1000, 900);
        var placed = BrowserReceiptOverlay.Placement(browser, display, new PixelSize(360, 300), 1);
        Assert.NotNull(placed);
        var frame = placed.Value;
        Assert.True(Contains(display, frame));
        Assert.True(Contains(browser, frame));
        Assert.Equal(browser.Right - 12, frame.Right);
        Assert.Equal(display.Bottom - 12, frame.Bottom);
        var offscreen = BrowserReceiptOverlay.Placement(new PixelRect(2000, 0, 800, 600), display, frame.Size, 1);
        Assert.Null(offscreen);
    });

    private static bool Contains(PixelRect outer, PixelRect inner) =>
        inner.Left >= outer.Left && inner.Top >= outer.Top && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

    [Fact]
    public void TestReceiptHidesWhileAFileDialogIsTheFrontBrowserWindow() => AppTest.Run(() =>
    {
        // The windows of one browser process, front to back. An open or save dialog is a window of the
        // dialog class owned by the browser window, which is disabled while the dialog is open.
        var browser = Window(1, new PixelRect(0, 33, 1470, 851));
        var blocked = browser with { IsEnabled = false };
        var dialog = Window(2, new PixelRect(295, 234, 880, 448), className: "#32770", owner: 1);
        Assert.Null(BrowserReceiptOverlay.HostWindow([dialog, blocked]));
        // Chrome shows the dialog from a helper process, so the browser's own list holds only its disabled window.
        Assert.Null(BrowserReceiptOverlay.HostWindow([blocked]));
        // Once the dialog closes the browser window hosts the receipt again.
        Assert.Equal(browser, BrowserReceiptOverlay.HostWindow([browser]));
        // A popup window is a real browser window, also when it sits centred
        // over a full-width window: it is no dialog, so it hosts the receipt.
        var popup = Window(3, new PixelRect(485, 208, 500, 500));
        Assert.Equal(popup, BrowserReceiptOverlay.HostWindow([popup, browser]));
        // Another app's file dialog elsewhere on screen changes nothing: it is not in this browser's list.
        Assert.Equal(browser, BrowserReceiptOverlay.HostWindow([browser]));
        Assert.Null(BrowserReceiptOverlay.HostWindow([]));
    });
}
