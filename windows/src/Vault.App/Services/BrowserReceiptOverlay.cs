using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/BrowserReceiptOverlay.swift, the class and the VaultModel extension. Its views
// (ReceiptStackView, ReceiptOverlayView) are in Views/.
//
// Windows notes:
// - The Swift panel re-reads the browser's frame every half second. Here Windows reports each change: which
//   window is in front (ForegroundWatcher), and every move, resize, minimise, hide, disable and close of the
//   browser window the panel is pinned to (WindowTracker). `Tick` is the Swift `tick()`, run on those events.
//   A timer remains only for content that has an `isCurrent` rule (the autofill card goes away seven seconds
//   after its page stopped reporting): it reads that one answer every half second and runs `Tick` when it
//   changed. A change of the content's own size (a card added, the autofill card folded) also runs `Tick`.
// - "Is the program in front this account's browser" is AccountBrowser.IsBrowser on the process that owns the
//   window in front (its real program path, its --user-data-dir, and no --type= switch). MatchesAccount keeps
//   the Swift rule for a bare argument list.
// - The file dialog: macOS finds it by its twin window in the file-panel service. Chrome on Windows shows its
//   open and save dialogs from a helper process (chrome.exe --type=utility); the dialog is a "#32770" window
//   owned by the browser window, which is disabled meanwhile. The panel hides for each of these reasons alone:
//   the window in front belongs to a process that is not the account's browser process; or the browser's own
//   front window is a dialog; or it is disabled. See HostWindow. (Measured with Chrome for Testing 159: class
//   "#32770", owner the browser window, process --type=utility --utility-sub-type=chrome.mojom.UtilWin, and the
//   browser window disabled until the dialog closes.)
// - The panel is an OverlayPanel: its content draws the shadow that the Mac window has (`hasShadow`).
// - diagnose(_:) (DEBUG, standard error) is not ported: a Windows program with a window has no standard error.

/// <summary>A native window above the account browser, not a Steam DOM element.</summary>
public sealed class BrowserReceiptOverlay : IDisposable
{
    /// <summary>The width of every card, in units (Swift: 360 points).</summary>
    internal const double PanelWidth = 360;

    /// <summary>The most the panel grows before its content scrolls (Swift: 480 points).</summary>
    internal const double MaximumPanelHeight = 480;

    /// <summary>Transparent room around the panel for its shadow, as the kit's popover.</summary>
    internal static readonly Thickness ShadowRoom = new(12, 6, 12, 18);

    private OverlayPanel? panel;
    private FrameworkElement? content;
    private ForegroundWatcher? foregroundWatcher;
    private WindowTracker? tracker;
    private TrackedWindowState? trackedState;
    private bool trackedIsHost;
    private DispatcherTimer? currentTimer;
    private bool lastCurrent;
    private Guid? accountID;
    private string? profile;
    private string? executable;
    private Size preferredSize = new(PanelWidth, 300);
    private Func<bool>? contentIsCurrent;
    private string recentSignature = "";
    private double recentAt;
    private ValueList<BrowserCaptureReceipt> receipts = ValueList<BrowserCaptureReceipt>.Empty;
    private bool ticking;
    private bool tickAgain;
    private bool disposed;

    /// <summary>The model whose scope the panel's views get (they copy through its pasteboard). Set by the browser service.</summary>
    internal VaultModel? Model { get; set; }

    /// <summary><c>NSWorkspace.shared.frontmostApplication</c>: the window the user works in.</summary>
    internal Func<ExternalWindow?> ForegroundWindow { get; set; } = ExternalWindows.Foreground;

    /// <summary>The process that owns a window, with its program path and arguments.</summary>
    internal Func<int, BrowserProcessInfo?> ProcessInfo { get; set; } = AccountBrowser.ProcessInfo;

    /// <summary>The top-level windows of a process, front to back.</summary>
    internal Func<int, IReadOnlyList<ExternalWindow>> TopLevelWindows { get; set; } = ExternalWindows.TopLevel;

    /// <summary>The panel while a receipt or the autofill card is up (shown or waiting for its browser window), else null.</summary>
    public OverlayPanel? Panel => panel;

    /// <summary>Receipts on screen for the current account, newest first.</summary>
    public ValueList<BrowserCaptureReceipt> Receipts => receipts;

    /// <summary>The size of the visible panel in units: 360 wide, as high as its content up to 480.</summary>
    internal Size PanelSize => preferredSize;

    public void Show(BrowserCaptureReceipt receipt, Account account, string profile, string executable)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(account);
        if (disposed) return;
        var signature = string.Join("\n", account.Id.UuidString(), receipt.Detail.RawValue(), receipt.Outcome.RawValue(),
            receipt.Value ?? "", receipt.ObservedValue ?? "");
        var now = MonotonicClock.UptimeSeconds;
        if (!(signature != recentSignature || now - recentAt > 8)) return;
        // Keep the cards already shown for this account; another account starts fresh.
        var shown = accountID == account.Id && contentIsCurrent is null ? receipts : ValueList<BrowserCaptureReceipt>.Empty;
        var list = BrowserCaptureReceipt.Merging(receipt, shown);
        PresentReceipts(list, account, profile, executable);
        recentSignature = signature;
        recentAt = now;
    }

    private void PresentReceipts(ValueList<BrowserCaptureReceipt> list, Account account, string profile, string executable)
    {
        var view = new ReceiptStackView(list, account.Login, account.DisplayName, id =>
        {
            var rest = receipts.Filter(other => other.Id != id);
            if (rest.IsEmpty) Dismiss();
            else PresentReceipts(rest, account, profile, executable);
        });
        Present(view, account.Id, profile, executable, "Vault save receipt");
        receipts = list;
    }

    /// <summary>Swift's generic <c>present(_ view: Content, …)</c>.</summary>
    public void Present(FrameworkElement view, Guid accountID, string profile, string executable, string title,
        Func<bool>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(executable);
        Dismiss();
        if (disposed) return;
        this.accountID = accountID;
        this.profile = profile;
        this.executable = executable;
        contentIsCurrent = isCurrent;

        var created = new OverlayPanel { Title = title, ShadowRoom = ShadowRoom };
        if (Model is { } model) VaultScope.Set(created, model);
        // NSScrollView with an autohiding vertical scroller around the hosting view.
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = view,
        };
        // hasShadow: the shadow follows the shape of the cards, as the window shadow of a clear window does.
        scroll.SetResourceReference(UIElement.EffectProperty, "PopupShadow");
        var root = new Grid { Margin = ShadowRoom };
        _ = root.Children.Add(scroll);
        UiFonts.ApplyWindowDefaults(root);
        root.SetResourceReference(TextElement.ForegroundProperty, "LabelPrimaryBrush");
        created.Content = root;

        content = view;
        // At the top of the scroll area rather than stretched over it: a stretched view keeps the height of the
        // panel when its content shrinks (a card folded or closed), so it would never report the change and the
        // panel would keep its old size. At the top its height is its content's, which SizeChanged reports.
        view.VerticalAlignment = VerticalAlignment.Top;
        view.SizeChanged += ContentSizeChanged;
        panel = created;
        Measure();
        foregroundWatcher = new ForegroundWatcher();
        foregroundWatcher.Changed += ForegroundChanged;
        Tick();
        if (isCurrent is null || panel != created) return;
        lastCurrent = isCurrent();
        currentTimer = new DispatcherTimer(DispatcherPriority.Background, created.Dispatcher) { Interval = TimeSpan.FromSeconds(0.5) };
        currentTimer.Tick += CurrentTimerTick;
        currentTimer.Start();
    }

    public void Dismiss(Guid? accountID = null)
    {
        if (accountID is { } id && id != this.accountID) return;
        if (currentTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= CurrentTimerTick;
            currentTimer = null;
        }
        if (foregroundWatcher is { } watcher)
        {
            watcher.Changed -= ForegroundChanged;
            watcher.Dispose();
            foregroundWatcher = null;
        }
        StopTracking();
        if (content is { } view) view.SizeChanged -= ContentSizeChanged;
        content = null;
        if (panel is { } closing)
        {
            panel = null;
            closing.HidePanel();
            closing.Content = null;
            closing.Close();
        }
        contentIsCurrent = null;
        this.accountID = null;
        profile = null;
        executable = null;
        recentSignature = "";
        recentAt = 0;
        receipts = ValueList<BrowserCaptureReceipt>.Empty;
    }

    /// <summary>
    /// True when the window the user works in belongs to the browser process of this profile: the Swift
    /// <c>matchesAccount(arguments: processArguments(pid: frontmostApplication.pid), …)</c>.
    /// </summary>
    internal bool IsFront(string profile, string executable) => FrontBrowser(profile, executable) is not null;

    private ExternalWindow? FrontBrowser(string profile, string executable) =>
        ForegroundWindow() is { } front && ProcessInfo(front.ProcessId) is { } process
        && AccountBrowser.IsBrowser(process, profile, executable) ? front : null;

    private void ForegroundChanged(object? sender, EventArgs e) => Tick();

    private void ContentSizeChanged(object sender, SizeChangedEventArgs e) => Tick();

    private void CurrentTimerTick(object? sender, EventArgs e)
    {
        if (contentIsCurrent is not { } isCurrent) return;
        var current = isCurrent();
        if (current == lastCurrent) return;
        lastCurrent = current;
        Tick();
    }

    private void TrackedChanged(object? sender, EventArgs e)
    {
        if (tracker is not { } tracking || !ReferenceEquals(sender, tracking)) return;
        var previous = trackedState;
        var state = tracking.State;
        trackedState = state;
        // The window only moved or changed size: the panel follows without asking Windows about processes again.
        if (trackedIsHost && panel is { IsVisible: true } && previous is not null && state.IsOnScreen && state.IsEnabled
            && state == previous with { Bounds = state.Bounds } && IsLargeEnough(state.Bounds))
        {
            Place(state.Bounds);
            return;
        }
        Tick();
    }

    /// <summary>
    /// Whether a host window of these bounds is still large enough to hold the panel (<see cref="Candidate"/>'s
    /// rule). A window that became too small goes through <see cref="Tick"/>, which hides the panel.
    /// </summary>
    private static bool IsLargeEnough(PixelRect bounds)
    {
        var scale = Displays.ForRect(bounds).Scale;
        return bounds.Width >= ExternalWindows.MinimumHostWidth * scale && bounds.Height >= ExternalWindows.MinimumHostHeight * scale;
    }

    private void Tick()
    {
        if (ticking)
        {
            tickAgain = true;
            return;
        }
        ticking = true;
        try
        {
            do
            {
                tickAgain = false;
                TickOnce();
            }
            while (tickAgain);
        }
        finally
        {
            ticking = false;
        }
    }

    private void TickOnce()
    {
        if (panel is not { } shown || profile is not { } boundProfile || executable is not { } boundExecutable) return;
        if (contentIsCurrent is { } isCurrent)
        {
            lastCurrent = isCurrent();
            if (!lastCurrent)
            {
                StopTracking();
                shown.HidePanel();
                return;
            }
        }
        // These events only follow the browser; receipts never expire with time.
        // Match the frontmost process to this exact isolated account profile.
        // No Accessibility, page inspection, screenshots, or window titles.
        if (FrontBrowser(boundProfile, boundExecutable) is not { } front)
        {
            StopTracking();
            shown.HidePanel();
            return;
        }
        var windows = TopLevelWindows(front.ProcessId);
        var host = HostWindow(windows);
        // The window whose changes matter next: the host, or the window that keeps the panel away (a dialog in
        // front, the browser window a dialog has disabled, a window that is too small), so that its closing
        // or its change brings the panel back.
        if (host is not null || Candidate(windows) is not null || !TracksOneOf(windows)) Track(host ?? Candidate(windows), isHost: host is not null);
        // Otherwise no window of the browser is on the screen (it was minimised or hidden): the window followed
        // so far is followed on, so that the panel returns when that window does.
        else trackedIsHost = false;
        if (host is null)
        {
            shown.HidePanel();
            return;
        }
        Place(host.Bounds);
    }

    private void Place(PixelRect browser)
    {
        if (panel is not { } shown) return;
        Measure();
        var display = Displays.ForRect(browser);
        if (Placement(browser, display.WorkArea, ScreenUnits.ToPixels(preferredSize, display.Scale), display.Scale) is not { } placement)
        {
            shown.HidePanel();
            return;
        }
        shown.ShowAt(placement);
    }

    /// <summary><c>sizeThatFits(in: NSSize(width: 360, height: 10_000))</c>, and the panel's size from it.</summary>
    private void Measure()
    {
        if (panel is not { } shown || content is not { } view) return;
        view.Measure(new Size(PanelWidth, double.PositiveInfinity));
        var height = view.DesiredSize.Height;
        if (height > 0) preferredSize = new Size(PanelWidth, Math.Min(height, MaximumPanelHeight));
        // The window's own size before it is first shown; ShowAt sets it in pixels afterwards.
        if (!shown.IsVisible)
        {
            shown.Width = preferredSize.Width + ShadowRoom.Left + ShadowRoom.Right;
            shown.Height = preferredSize.Height + ShadowRoom.Top + ShadowRoom.Bottom;
        }
    }

    private void Track(ExternalWindow? window, bool isHost)
    {
        trackedIsHost = isHost;
        if (window is null)
        {
            StopTracking();
            return;
        }
        if (tracker is { } tracking && tracking.Window == window.Handle && !tracking.State.IsDestroyed) return;
        StopTracking();
        trackedIsHost = isHost;
        var created = new WindowTracker(window.Handle);
        created.Changed += TrackedChanged;
        tracker = created;
        trackedState = created.State;
    }

    private void StopTracking()
    {
        trackedIsHost = false;
        trackedState = null;
        if (tracker is not { } tracking) return;
        tracker = null;
        tracking.Changed -= TrackedChanged;
        tracking.Dispose();
    }

    /// <summary>
    /// The window <see cref="HostWindow"/> judges: the frontmost one on the screen, at the normal level, large
    /// enough. When every such window is too small, the frontmost of those: it may grow.
    /// </summary>
    private static ExternalWindow? Candidate(IReadOnlyList<ExternalWindow> windows)
    {
        ExternalWindow? small = null;
        foreach (var window in windows)
        {
            if (!window.IsOnScreen || !window.IsNormalLevel) continue;
            if (window.Bounds.Width < ExternalWindows.MinimumHostWidth * window.Scale
                || window.Bounds.Height < ExternalWindows.MinimumHostHeight * window.Scale)
            {
                small ??= window;
                continue;
            }
            return window;
        }
        return small;
    }

    /// <summary>Whether the window followed now still exists and is one of <paramref name="windows"/>.</summary>
    private bool TracksOneOf(IReadOnlyList<ExternalWindow> windows) =>
        tracker is { } tracking && !tracking.State.IsDestroyed && windows.Any(window => window.Handle == tracking.Window);

    /// <summary>Whether a process with these arguments is this account's browser: this executable with this profile.</summary>
    public static bool MatchesAccount(IReadOnlyList<string> arguments, string profile, string executable)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        // arguments.first == executable.path && arguments.contains("--user-data-dir=\(profile.path)"), with
        // Windows' path comparison; a helper process (--type=) of the same profile is not the browser.
        return AccountBrowser.IsBrowser(new BrowserProcessInfo(0, 0, arguments.ToValueList()), profile, executable);
    }

    /// <summary>
    /// Where the panel goes: the bottom right corner of the browser window, kept inside the display's
    /// work area. Null hides it (the browser window is off that display).
    /// </summary>
    public static PixelRect? Placement(PixelRect browser, PixelRect visible, PixelSize size, double scale) =>
        OverlayPlacement.BottomRight(browser, visible, size, scale);

    /// <summary>
    /// The browser window the receipt is pinned to, or null to hide it.
    /// <paramref name="windows"/> are the browser's own windows, front to back. macOS recognises an open
    /// or save dialog by its twin window in the file-panel service; on Windows such a dialog is a window
    /// of the dialog class, which <see cref="ExternalWindows.HostWindow(IReadOnlyList{ExternalWindow})"/> knows.
    /// </summary>
    public static ExternalWindow? HostWindow(IReadOnlyList<ExternalWindow> windows) => ExternalWindows.HostWindow(windows);

    /// <summary>Closes the panel and stops following the browser window. Windows addition, called at quit.</summary>
    public void Dispose()
    {
        if (disposed) return;
        Dismiss();
        disposed = true;
    }
}

public sealed partial class VaultModel
{
    public void EnableBrowserReceiptOverlay()
    {
        BrowserReceiptDidCapture = (receipt, account) =>
        {
            if (!Unlocked) return;
            Browser.ShowReceipt(receipt, account);
        };
    }
}
