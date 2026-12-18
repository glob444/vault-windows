using System.Runtime.InteropServices;
using System.Windows;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// Windows only: the overlay follows the browser window through events where the Mac asks every half second.
/// The "browser window" is a real window of this test (never activated, on the screen because a panel is
/// only shown inside the work area of a display). Which program is in front, whose process that is and
/// which windows it has are answered by the test; the changes of the window itself (move, minimise,
/// disable, close) and the foreground event are real Windows events.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed partial class BrowserOverlayTrackingTests
{
    private const string Executable = @"C:\vault-test-no-such-folder\Test Chrome\chrome.exe";
    private const string Profile = @"C:\vault-test-no-such-folder\fixture-profile";
    private const int BrowserProcess = 424_242;
    private const int HelperProcess = 434_343;
    private const int OtherProcess = 444_444;
    private const int ShowMinimizedNoActivate = 7;
    private const int ShowNoActivate = 4;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private enum Front { Browser, Helper, Other, Nothing }

    [LibraryImport("user32.dll")]
    private static partial void NotifyWinEvent(uint winEvent, nint window, int objectId, int childId);

    private sealed class Scene : IDisposable
    {
        public Scene()
        {
            var display = Displays.Primary();
            BrowserWindow = PlatformTestWindow.Show(width: 520, height: 560,
                left: ScreenUnits.ToUnits(display.WorkArea.Left, display.Scale) + 40, top: ScreenUnits.ToUnits(display.WorkArea.Top, display.Scale) + 40);
            Handle = PlatformTestWindow.HandleOf(BrowserWindow);
            Overlay.ForegroundWindow = () => ++Looked > 0 ? Foreground() : null;
            Overlay.ProcessInfo = process => process switch
            {
                BrowserProcess => new BrowserProcessInfo(process, 1, [Executable, "--user-data-dir=" + Profile]),
                // Chrome's helper that shows the file dialog: the same program and profile, with a --type switch.
                HelperProcess => new BrowserProcessInfo(process, BrowserProcess, [Executable, "--type=utility", "--user-data-dir=" + Profile]),
                _ => new BrowserProcessInfo(process, 1, [@"C:\Windows\explorer.exe"]),
            };
            Overlay.TopLevelWindows = process => process != BrowserProcess ? [] : Windows ?? (Browser() is { } window ? [window] : []);
        }

        /// <summary>The hooks this thread held before the scene was made.</summary>
        public int Hooks { get; } = WinEventHook.LiveCountOnThisThread;

        private ExternalWindow? Foreground() => InFront switch
        {
            Front.Browser => Windows?.FirstOrDefault() ?? Browser(),
            Front.Helper => Descriptor(2, HelperProcess, new PixelRect(0, 0, 880, 448), "#32770", owner: Handle),
            Front.Other => Descriptor(3, OtherProcess, new PixelRect(0, 0, 900, 700), "CabinetWClass"),
            _ => null,
        };

        public Window BrowserWindow { get; }

        public nint Handle { get; }

        public BrowserReceiptOverlay Overlay { get; } = new();

        public Account Account { get; } = new() { DisplayName = "Fixture account", Login = "fixture" };

        /// <summary>The program whose window is in front.</summary>
        public Front InFront { get; set; } = Front.Browser;

        /// <summary>The browser's windows front to back, when they are not just its one real window.</summary>
        public IReadOnlyList<ExternalWindow>? Windows { get; set; }

        /// <summary>How often the overlay asked which window is in front.</summary>
        public int Looked { get; private set; }

        public bool Shown => Overlay.Panel?.IsVisible == true;

        /// <summary>The real window as Windows describes it now, as a browser window of the fixture process. Null once it is closed.</summary>
        public ExternalWindow? Browser() => ExternalWindows.Describe(Handle) is { } real
            ? real with { ProcessId = BrowserProcess, IsToolWindow = false, IsNonActivating = false, ClassName = "Chrome_WidgetWin_1" }
            : null;

        public ExternalWindow Descriptor(nint handle, int process, PixelRect bounds, string className, nint owner = 0, bool enabled = true) =>
            new(handle, process, ThreadId: 1, bounds, Scale: 1, IsVisible: true, IsMinimized: false, IsCloaked: false, IsEnabled: enabled,
                IsTopmost: false, IsToolWindow: false, IsNonActivating: false, className, owner);

        /// <summary>Where the panel belongs for the browser window as it is now.</summary>
        public PixelRect? Expected()
        {
            if (Browser() is not { } browser) return null;
            var display = Displays.ForRect(browser.Bounds);
            return BrowserReceiptOverlay.Placement(browser.Bounds, display.WorkArea, ScreenUnits.ToPixels(Overlay.PanelSize, display.Scale), display.Scale);
        }

        /// <summary>
        /// Windows tells every listener that a window came to the front; which one, the overlay asks (and the
        /// test answers). Returns when the overlay has asked.
        /// </summary>
        public void RaiseForegroundChanged()
        {
            var before = Looked;
            NotifyWinEvent(AppNative.EventSystemForeground, Handle, 0, 0);
            StaTest.PumpUntil(() => Looked > before, Patience, "the overlay to look at the window in front");
        }

        public void WaitUntilShown(string what)
        {
            StaTest.PumpUntil(() => Shown && Overlay.Panel?.PanelBounds == Expected(), Patience, what);
            Assert.NotNull(Expected());
        }

        public void WaitUntilHidden(string what)
        {
            StaTest.PumpUntil(() => !Shown, Patience, what);
            // Hidden, not gone: a receipt waits for its browser window.
            Assert.NotNull(Overlay.Panel);
            Assert.Null(Overlay.Panel.PanelBounds);
        }

        public BrowserCaptureReceipt Receipt(SteamDetail detail = SteamDetail.ApiKey, string value = "0123456789ABCDEF0123456789ABCDEF") =>
            new(detail, SteamDetailCaptureResult.OutcomeKind.Saved, "Saved", value, null, null);

        public void Dispose()
        {
            Overlay.Dispose();
            BrowserWindow.Close();
            AppTest.Drain();
        }
    }

    [Fact]
    public void TheReceiptSitsInTheCornerOfTheBrowserWindowInFrontAndFollowsIt() => AppTest.Run(() =>
    {
        using var scene = new Scene();
        scene.Overlay.Show(scene.Receipt(), scene.Account, Profile, Executable);
        // No waiting: the panel is up when Show returns.
        Assert.True(scene.Shown);
        var first = scene.Expected();
        Assert.NotNull(first);
        Assert.Equal(first, scene.Overlay.Panel?.PanelBounds);
        var browser = scene.Browser()!.Bounds;
        var scale = Displays.ForRect(browser).Scale;
        Assert.Equal(browser.Right - ScreenUnits.ToPixels(12, scale), first.Value.Right);
        Assert.Equal(browser.Bottom - ScreenUnits.ToPixels(12, scale), first.Value.Bottom);
        Assert.Equal(ScreenUnits.ToPixels(scene.Overlay.PanelSize, scale).Width, first.Value.Width);
        // It never takes the keyboard from the browser.
        var panel = PlatformTestWindow.HandleOf(scene.Overlay.Panel!);
        Assert.False(scene.Overlay.Panel!.IsActive);
        Assert.NotEqual(panel, PlatformTestNative.GetForegroundWindow());

        // The browser window moves: the panel follows.
        Assert.True(ScreenUnits.Move(scene.BrowserWindow, new PixelPoint(browser.Left + 60, browser.Top + 30)));
        StaTest.PumpUntil(() => scene.Overlay.Panel?.PanelBounds is { } moved && moved != first, Patience, "the panel to follow the window");
        scene.WaitUntilShown("the panel at the moved window");
        Assert.Equal(first.Value.Left + 60, scene.Overlay.Panel?.PanelBounds?.Left);
        Assert.Equal(first.Value.Top + 30, scene.Overlay.Panel?.PanelBounds?.Top);

        // It becomes larger: the corner moves with it.
        scene.BrowserWindow.Width = 600;
        scene.BrowserWindow.Height = 600;
        scene.WaitUntilShown("the panel at the resized window");

        // Minimised: nothing to sit on. Restored: back in the corner.
        _ = AppNative.ShowWindow(scene.Handle, ShowMinimizedNoActivate);
        scene.WaitUntilHidden("the panel to hide with the minimised window");
        _ = AppNative.ShowWindow(scene.Handle, ShowNoActivate);
        scene.WaitUntilShown("the panel to return with the restored window");

        // Too small to be a browser window (under 360 by 240): no host.
        scene.BrowserWindow.Width = 300;
        scene.WaitUntilHidden("the panel to hide on a window that is too small");
        scene.BrowserWindow.Width = 600;
        scene.WaitUntilShown("the panel to return on a window that is large enough");

        // Off the display: hidden. Back: shown.
        var place = scene.Browser()!.Bounds;
        Assert.True(ScreenUnits.Move(scene.BrowserWindow, new PixelPoint(-30_000, -30_000)));
        scene.WaitUntilHidden("the panel to hide when the window left the display");
        Assert.True(ScreenUnits.Move(scene.BrowserWindow, new PixelPoint(place.Left, place.Top)));
        scene.WaitUntilShown("the panel to return with the window");

        // The browser window closes: the panel hides and nothing fails; a dismissal ends it.
        scene.BrowserWindow.Close();
        scene.WaitUntilHidden("the panel to hide when the window closed");
        _ = Assert.Single(scene.Overlay.Receipts);
        scene.Overlay.Dismiss(Guid.NewGuid());
        Assert.NotNull(scene.Overlay.Panel);
        Assert.True(WinEventHook.LiveCountOnThisThread > scene.Hooks);
        scene.Overlay.Dismiss(scene.Account.Id);
        Assert.Null(scene.Overlay.Panel);
        Assert.True(scene.Overlay.Receipts.IsEmpty);
        // A dismissed overlay listens to nothing.
        Assert.Equal(scene.Hooks, WinEventHook.LiveCountOnThisThread);
    });

    [Fact]
    public void TheReceiptHidesWhileAFileDialogBlocksTheBrowserAndReturnsWhenItCloses() => AppTest.Run(() =>
    {
        using var scene = new Scene();
        scene.Overlay.Show(scene.Receipt(), scene.Account, Profile, Executable);
        Assert.True(scene.Shown);

        // Chrome's open and save dialogs: the browser window is disabled, and the dialog that comes to the
        // front belongs to Chrome's helper process. Each of the two alone hides the panel.
        _ = PlatformTestNative.EnableWindow(scene.Handle, false);
        scene.WaitUntilHidden("the panel to hide when the browser window was disabled");
        scene.InFront = Front.Helper;
        scene.RaiseForegroundChanged();
        Assert.False(scene.Shown);
        // The dialog closes: the browser window takes input again and is in front.
        _ = PlatformTestNative.EnableWindow(scene.Handle, true);
        AppTest.Drain();
        Assert.False(scene.Shown); // the helper's dialog is still the window in front
        scene.InFront = Front.Browser;
        scene.RaiseForegroundChanged();
        scene.WaitUntilShown("the panel to return after the file dialog");

        // The helper's dialog in front while the browser window was never disabled (the order Windows reports is not promised).
        scene.InFront = Front.Helper;
        scene.RaiseForegroundChanged();
        scene.WaitUntilHidden("the panel to hide under a helper's dialog");
        scene.InFront = Front.Browser;
        scene.RaiseForegroundChanged();
        scene.WaitUntilShown("the panel to return after the helper's dialog");

        // A dialog of the browser process itself (print, a certificate question): it is the front window of the
        // browser, and the panel comes back when that dialog is closed, without any change of the foreground.
        var dialog = PlatformTestWindow.Show(width: 400, height: 300);
        try
        {
            var blocked = scene.Browser()! with { IsEnabled = false };
            scene.Windows = [scene.Descriptor(PlatformTestWindow.HandleOf(dialog), BrowserProcess, new PixelRect(300, 200, 880, 448), "#32770", owner: scene.Handle), blocked];
            scene.RaiseForegroundChanged();
            scene.WaitUntilHidden("the panel to hide under the browser's own dialog");
            scene.Windows = null;
            dialog.Close();
            scene.WaitUntilShown("the panel to return when the browser's own dialog closed");
        }
        finally
        {
            dialog.Close();
        }

        // A small dialog (an alert) does not count as a host; the disabled window behind it decides.
        scene.Windows = [scene.Descriptor(9, BrowserProcess, new PixelRect(300, 200, 300, 160), "#32770", owner: scene.Handle), scene.Browser()! with { IsEnabled = false }];
        scene.RaiseForegroundChanged();
        scene.WaitUntilHidden("the panel to hide behind a small dialog");
        scene.Windows = null;
        scene.RaiseForegroundChanged();
        scene.WaitUntilShown("the panel to return after the small dialog");

        // Small windows of the browser process above its window (a real Chrome has two of 50 by 50): not hosts,
        // and they do not hide the panel either.
        scene.Windows =
        [
            scene.Descriptor(7, BrowserProcess, new PixelRect(0, 0, 50, 50), "UAC_InputIndicatorOverlayWnd"),
            scene.Descriptor(8, BrowserProcess, new PixelRect(0, 0, 50, 50), "UAC Input Indicator"),
            scene.Browser()!,
        ];
        scene.RaiseForegroundChanged();
        scene.WaitUntilShown("the panel to stay on the browser window behind two small windows");
    });

    [Fact]
    public void TheReceiptWaitsWhileAnotherProgramIsInFront() => AppTest.Run(() =>
    {
        using var scene = new Scene();
        scene.InFront = Front.Other;
        scene.Overlay.Show(scene.Receipt(SteamDetail.BackpackAPIKey, "fixture-key"), scene.Account, Profile, Executable);
        // Saved while the user looks at another program: nothing covers that program.
        Assert.NotNull(scene.Overlay.Panel);
        Assert.False(scene.Shown);
        var one = scene.Overlay.PanelSize.Height;
        scene.Overlay.Show(scene.Receipt(SteamDetail.BackpackAccessToken, "fixture-token"), scene.Account, Profile, Executable);
        Assert.False(scene.Shown);
        Assert.Equal(2, scene.Overlay.Receipts.Count);

        scene.InFront = Front.Browser;
        scene.RaiseForegroundChanged();
        scene.WaitUntilShown("both receipts when the browser came to the front");
        Assert.True(scene.Overlay.PanelSize.Height > one);
        Assert.Equal(new[] { SteamDetail.BackpackAccessToken, SteamDetail.BackpackAPIKey }, scene.Overlay.Receipts.Select(receipt => receipt.Detail));

        scene.InFront = Front.Other;
        scene.RaiseForegroundChanged();
        scene.WaitUntilHidden("the panel to hide when another program came to the front");
        // Nothing in front at all (the desktop is locked).
        scene.InFront = Front.Nothing;
        scene.RaiseForegroundChanged();
        Assert.False(scene.Shown);
        // Another profile's browser in front is another program.
        scene.InFront = Front.Browser;
        scene.Overlay.ProcessInfo = process => new BrowserProcessInfo(process, 1, [Executable, "--user-data-dir=" + Profile + "-other"]);
        scene.RaiseForegroundChanged();
        Assert.False(scene.Shown);
        // A process Windows will not describe (it ended, or belongs to another user).
        scene.Overlay.ProcessInfo = _ => null;
        scene.RaiseForegroundChanged();
        Assert.False(scene.Shown);
    });

    [Fact]
    public void TheAutofillCardGoesWhenItsPageStopsReportingAndGrowsWithItsReceipts() => AppTest.Run(() =>
    {
        using var scene = new Scene();
        var state = new BrowserAutofillState();
        state.Update(scene.Account, new BrowserAutofillState.Page { TabID = 1, DocumentID = "doc", PageURL = "https://steamcommunity.com/login/home/", Screen = "login" });
        var current = false;
        scene.Overlay.Present(new BrowserAutofillOverlayView(state), scene.Account.Id, Profile, Executable, "Vault Autofill", isCurrent: () => current);
        Assert.Equal("Vault Autofill", scene.Overlay.Panel?.Title);
        Assert.False(scene.Shown);
        // The rule is read again without any event from Windows.
        current = true;
        scene.WaitUntilShown("the autofill card when its page reported");
        var small = scene.Overlay.PanelSize.Height;

        // A save on that page adds a card: the panel grows upwards from the same corner.
        var corner = scene.Overlay.Panel!.PanelBounds!.Value;
        state.Receipts = BrowserCaptureReceipt.Merging(scene.Receipt(), state.Receipts);
        StaTest.PumpUntil(() => scene.Overlay.PanelSize.Height > small, Patience, "the panel to grow with a receipt");
        scene.WaitUntilShown("the larger panel");
        var grown = scene.Overlay.Panel!.PanelBounds!.Value;
        Assert.Equal(corner.Right, grown.Right);
        Assert.Equal(corner.Bottom, grown.Bottom);
        Assert.True(grown.Top < corner.Top);
        // Folded: small again.
        state.Collapsed = true;
        StaTest.PumpUntil(() => scene.Overlay.PanelSize.Height < small, Patience, "the panel to shrink when folded");
        scene.WaitUntilShown("the folded panel");

        current = false;
        scene.WaitUntilHidden("the autofill card to go when its page stopped reporting");
        current = true;
        scene.WaitUntilShown("the autofill card to return");

        // A receipt of the plain kind replaces the card; the rule of the card no longer applies.
        scene.Overlay.Show(scene.Receipt(), scene.Account, Profile, Executable);
        Assert.Equal("Vault save receipt", scene.Overlay.Panel?.Title);
        current = false;
        scene.RaiseForegroundChanged();
        Assert.True(scene.Shown);

        // After the end of the app nothing is shown any more and nothing is listened to.
        scene.Overlay.Dispose();
        Assert.Null(scene.Overlay.Panel);
        Assert.Equal(scene.Hooks, WinEventHook.LiveCountOnThisThread);
        scene.Overlay.Show(scene.Receipt(SteamDetail.TradeURL, "https://steamcommunity.com/tradeoffer/new/?partner=1&token=fixture1"), scene.Account, Profile, Executable);
        Assert.Null(scene.Overlay.Panel);
        Assert.True(scene.Overlay.Receipts.IsEmpty);
    });

    [Fact]
    public void DismissingACardWithItsButtonKeepsTheOthersAndTheLastOneClosesThePanel() => AppTest.Run(() =>
    {
        using var scene = new Scene();
        scene.Overlay.Show(scene.Receipt(SteamDetail.BackpackAPIKey, "fixture-key"), scene.Account, Profile, Executable);
        scene.Overlay.Show(scene.Receipt(SteamDetail.BackpackAccessToken, "fixture-token"), scene.Account, Profile, Executable);
        Assert.True(scene.Shown);
        var two = scene.Overlay.PanelSize.Height;
        AppTest.Drain();
        var stack = Descendants<ReceiptStackView>(scene.Overlay.Panel!).Single();
        Assert.Equal(2, stack.Receipts.Count);
        var cards = Descendants<ReceiptOverlayView>(scene.Overlay.Panel!).ToList();
        Assert.Equal(2, cards.Count);
        Assert.Equal(new[] { true, false }, cards.Select(card => card.ShowsAccount)); // only the top card names the account

        cards[0].Close!();
        Assert.Equal(new[] { SteamDetail.BackpackAPIKey }, scene.Overlay.Receipts.Select(receipt => receipt.Detail));
        Assert.True(scene.Shown);
        Assert.True(scene.Overlay.PanelSize.Height < two);
        AppTest.Drain();
        var left = Assert.Single(Descendants<ReceiptOverlayView>(scene.Overlay.Panel!));
        Assert.True(left.ShowsAccount);
        left.Close!();
        Assert.Null(scene.Overlay.Panel);
        Assert.True(scene.Overlay.Receipts.IsEmpty);

        // The same save reported again within eight seconds of a card that is up is not shown twice…
        var receipt = scene.Receipt();
        scene.Overlay.Show(receipt, scene.Account, Profile, Executable);
        var panel = scene.Overlay.Panel;
        scene.Overlay.Show(scene.Receipt(), scene.Account, Profile, Executable);
        Assert.Same(panel, scene.Overlay.Panel);
        // …and after a dismissal it is a new card.
        scene.Overlay.Dismiss();
        scene.Overlay.Show(scene.Receipt(), scene.Account, Profile, Executable);
        Assert.NotNull(scene.Overlay.Panel);
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }
}
