using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Main window".
//
// What differs from the Mac, and why:
//
// - Width. A Mac window has no side borders, so Swift compares and sets the frame width. Here every
//   width of the model is the width of the content (the client area); the borders are measured from the
//   window and added when the frame is set.
// - Who does what. The view (MainWindowView, package "shell and sidebar") creates the window, sets its
//   size limits from the pane state and, while ResizeLockWidth is set, lifts the width limits and pins the
//   content at that width. The model remembers the window, corrects its width and animates it.
// - The animation starts one dispatcher turn after ResizeLockWidth is set, so that the view has lifted
//   the limits before the first step (Windows clamps a resize to the limits; AppKit's animator does not).
//   Each step is one SetWindowPos, so width and position never disagree on screen.
// - A maximised window leaves the maximised state and takes the new width at once. A minimised one only
//   changes the pane state; its width is corrected when it is restored.
// - "Keep Vault in the Dock" is "Keep Vault on the taskbar": with the setting on, closing the main window
//   leaves it as a button on the taskbar (minimised) instead of closing it. To the model the window is
//   then closed (WindowDidDisappear ran); restoring it is opening it (WindowDidAppear runs). Quitting is
//   Application.Shutdown, which closes a window whatever its Closing handler says.
public sealed partial class VaultModel
{
    private WeakReference<Window>? mainWindow;
    private bool detailsAnimating;
    private double? resizeLockWidth;
    private bool debugHooksInstalled;
    private DispatcherTimer? detailsTimer;
    private LocalNotificationCenter? debugNotifications;

    /// <summary>
    /// True while the main window is only a taskbar button: the user closed it with "Keep Vault on the
    /// taskbar" on. The window is then minimised and counts as closed.
    /// </summary>
    private bool keptOnTaskbar;

    /// <summary>Width the user last gave the expanded window, restored when leaving compact view.</summary>
    private const string ExpandedWidthKey = "VaultExpandedWindowWidth";

    /// <summary>The window animates for this long between compact and expanded (Swift: 0.22 s, ease in and out).</summary>
    private static readonly TimeSpan DetailsAnimationDuration = TimeSpan.FromSeconds(0.22);

    /// <summary><c>CAMediaTimingFunction(name: .easeInEaseOut)</c>.</summary>
    private static readonly KeySpline EaseInEaseOut = FrozenSpline(0.42, 0, 0.58, 1);

    /// <summary>
    /// The main window, given by <see cref="Attach"/>, so expand/collapse can
    /// animate the frame instead of letting the layout snap it. Held weakly, as in Swift.
    /// </summary>
    public Window? MainWindow
    {
        get => mainWindow is not null && mainWindow.TryGetTarget(out var window) ? window : null;
        set => mainWindow = value is null ? null : new WeakReference<Window>(value);
    }

    /// <summary>
    /// Set only while the window animates between compact and expanded: the content
    /// keeps this width so it does not stretch with the moving frame.
    /// </summary>
    public double? ResizeLockWidth
    {
        get => resizeLockWidth;
        private set => SetProperty(ref resizeLockWidth, value);
    }

    /// <summary>
    /// Window content width for the current pane state, in device-independent pixels. Unlike macOS, a
    /// Windows window has borders: this is the width of the client area, not of the frame.
    /// </summary>
    private double TargetWindowWidth => WindowWidth(ShowDetails);

    /// <summary>Expanded: sidebar + list + details with two 1 px dividers. Compact: the list alone.</summary>
    public static double WindowWidth(bool expanded) =>
        expanded ? Metrics.SidebarWidth + Metrics.ListWidth + Metrics.DetailsWidth + 2 : Metrics.ListWidth;

    /// <summary>
    /// Called whenever the main window is (re)created. Pins the
    /// window to the content width so a frame restored from a previous run
    /// cannot disagree with the pane state.
    /// </summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        // Only act when a new window instance shows up.
        if (ReferenceEquals(window, MainWindow)) return;
        if (MainWindow is { } previous) Detach(previous);
        MainWindow = window;
        MainWindowRequest.Window = window;
        keptOnTaskbar = false;
        window.Closing += MainWindowClosing;
        window.StateChanged += MainWindowStateChanged;
        window.Closed += MainWindowClosed;
        if (window.ResizeMode is ResizeMode.NoResize or ResizeMode.CanMinimize) window.ResizeMode = ResizeMode.CanResize;
        // The model owns the width from here on: a window that takes its width from its content would undo it.
        if (window.SizeToContent == SizeToContent.WidthAndHeight) window.SizeToContent = SizeToContent.Height;
        else if (window.SizeToContent == SizeToContent.Width) window.SizeToContent = SizeToContent.Manual;
        if (detailsAnimating) return;
        PinWidthToPaneState(window);
    }

    /// <summary>
    /// Expanded mode may be any width from its minimum up; compact is always the list width. Does nothing
    /// for a window that is not laid out yet, or is maximised or minimised (no frame of its own to correct).
    /// </summary>
    private void PinWidthToPaneState(Window window)
    {
        if (window.WindowState != WindowState.Normal || ContentWidth(window) is not { } width) return;
        var tooNarrow = width < TargetWindowWidth - 0.5;
        var wrongCompact = !ShowDetails && Math.Abs(width - TargetWindowWidth) > 0.5;
        if (tooNarrow || wrongCompact) window.Width = TargetWindowWidth + (window.ActualWidth - width);
    }

    /// <summary>
    /// The width of the window's content (its client area) in device-independent pixels: Swift's
    /// <c>window.frame.width</c> and <c>contentLayoutRect.width</c>. Null before the first layout. The root
    /// of the window's template fills the client area whatever the view inside does.
    /// </summary>
    private static double? ContentWidth(Window window) =>
        VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is FrameworkElement root
        && root.ActualWidth > 0 && window.ActualWidth > 0
            ? root.ActualWidth
            : null;

    private void Detach(Window window)
    {
        window.Closing -= MainWindowClosing;
        window.StateChanged -= MainWindowStateChanged;
        window.Closed -= MainWindowClosed;
    }

    private void MainWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not Window window) return;
        Detach(window);
        if (!ReferenceEquals(window, MainWindow)) return;
        // Swift holds the window weakly and it is released when closed: a closed window is no window.
        MainWindow = null;
        if (ReferenceEquals(MainWindowRequest.Window, window)) MainWindowRequest.Window = null;
        keptOnTaskbar = false;
    }

    /// <summary>"Keep Vault on the taskbar": closing the main window leaves its taskbar button.</summary>
    private void MainWindowClosing(object? sender, CancelEventArgs e)
    {
        // A model that was disposed belongs to an app that is quitting: nothing is kept.
        if (disposed || e.Cancel || sender is not Window window || !ReferenceEquals(window, MainWindow)) return;
        // A window without a taskbar button has nothing to keep (and a test window must close).
        if (!Preferences.KeepInDock || !window.ShowInTaskbar) return;
        e.Cancel = true;
        // Not here: when the app quits, WPF closes the window although the close was cancelled, and a
        // window must not be minimised on its way out. One turn later a window that is quitting is closed.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => KeepOnTaskbar(window)));
    }

    private void KeepOnTaskbar(Window window)
    {
        if (disposed || !ReferenceEquals(window, MainWindow) || keptOnTaskbar) return;
        if (!Preferences.KeepInDock)
        {
            // The setting was switched off in the turn between: the close the user asked for happens.
            window.Close();
            return;
        }
        keptOnTaskbar = true;
        // To the model the window is closed, as on the Mac, where only the Dock icon stays.
        WindowDidDisappear("main");
        if (ReferenceEquals(window, MainWindow)) window.WindowState = WindowState.Minimized;
    }

    private void MainWindowStateChanged(object? sender, EventArgs e)
    {
        if (sender is not Window window || !ReferenceEquals(window, MainWindow)) return;
        if (window.WindowState == WindowState.Minimized) return;
        if (window.WindowState == WindowState.Normal && !detailsAnimating)
        {
            // The pane may have changed while the window was minimised.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ReferenceEquals(window, MainWindow) && !detailsAnimating) PinWidthToPaneState(window);
            }));
        }
        if (!keptOnTaskbar) return;
        // The taskbar button was used (or the window was asked for): the main window opens again.
        keptOnTaskbar = false;
        WindowDidAppear("main");
    }

    private double LastExpandedWidth
    {
        get
        {
            var saved = UserDefaults.Standard.Double(ExpandedWidthKey);
            return Math.Max(saved, WindowWidth(expanded: true));
        }
        set => UserDefaults.Standard.Set(value, ExpandedWidthKey);
    }

    public void ToggleDetails()
    {
        // The ledger needs its details column: collapsing goes back to the account list.
        if (ShowDetails && CustomersFilter) ShowList(new ListFilter.Group(null));
        if (MainWindow is not { } window || detailsAnimating
            || window.WindowState == WindowState.Minimized
            || new WindowInteropHelper(window).Handle == 0
            || ContentWidth(window) is not { } contentWidth)
        {
            ShowDetails = !ShowDetails;
            return;
        }
        var expanding = !ShowDetails;
        if (!expanding) LastExpandedWidth = contentWidth;
        var targetWidth = expanding ? LastExpandedWidth : WindowWidth(expanded: false);
        // The frame is that much wider than the content (the borders).
        var chrome = Math.Max(0, window.ActualWidth - contentWidth);
        detailsAnimating = true;
        ResizeLockWidth = contentWidth;
        // After the views have seen ResizeLockWidth (they refresh at DataBind priority) and lifted the limits.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => AnimateDetails(window, expanding, targetWidth + chrome)));
    }

    /// <summary>Moves the frame to the new width, then switches the pane state. <paramref name="frameWidth"/> is in device-independent pixels.</summary>
    private void AnimateDetails(Window window, bool expanding, double frameWidth)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (disposed || !ReferenceEquals(window, MainWindow) || handle == 0 || window.WindowState == WindowState.Minimized
            || ScreenUnits.BoundsOf(window) is not { } outer)
        {
            FinishDetails(expanding);
            return;
        }
        // What is drawn of the frame: Windows adds invisible resize borders to the left, right and bottom.
        var visible = ExternalWindows.Describe(handle)?.Bounds ?? outer;
        var maximized = window.WindowState == WindowState.Maximized;
        if (maximized)
        {
            // A maximised window hangs over the screen edges on every side. As a normal window it keeps
            // the left edge, the top of what was visible and the bottom.
            window.WindowState = WindowState.Normal;
            outer = PixelRect.FromEdges(outer.Left, visible.Top, outer.Right, outer.Bottom);
        }
        var display = Displays.ForWindow(handle);
        var from = outer;
        var width = ScreenUnits.ToPixels(frameWidth, ScreenUnits.ScaleOf(handle));
        var left = from.Left;
        var insetLeft = Math.Max(0, visible.Left - from.Left);
        var insetRight = Math.Max(0, from.Right - visible.Right);
        if (expanding && left + width - insetRight > display.WorkArea.Right)
            left = Math.Max(display.WorkArea.Left - insetLeft, display.WorkArea.Right + insetRight - width);
        var to = new PixelRect(left, from.Top, width, from.Height);

        if (maximized || !Motion.AnimationsEnabled || !window.IsVisible)
        {
            _ = SetFrame(handle, to);
            FinishDetails(expanding);
            return;
        }
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(8) };
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(timer, detailsTimer)) return;
            var progress = Math.Min(1, clock.Elapsed / DetailsAnimationDuration);
            var eased = EaseInEaseOut.GetSplineProgress(progress);
            var frame = progress >= 1 ? to : new PixelRect(
                (int)Math.Round(from.Left + (to.Left - from.Left) * eased),
                to.Top,
                (int)Math.Round(from.Width + (to.Width - from.Width) * eased),
                to.Height);
            var moved = ReferenceEquals(window, MainWindow) && SetFrame(handle, frame);
            if (moved && progress < 1) return;
            FinishDetails(expanding);
        };
        detailsTimer = timer;
        timer.Start();
    }

    /// <summary>Swift's completion handler of the animation.</summary>
    private void FinishDetails(bool expanding)
    {
        detailsTimer?.Stop();
        detailsTimer = null;
        ShowDetails = expanding;
        ResizeLockWidth = null;
        detailsAnimating = false;
    }

    /// <summary><c>window.setFrame(frame, display: true)</c> in screen pixels. False when the window is gone.</summary>
    private static bool SetFrame(nint handle, PixelRect frame) =>
        AppNative.IsWindow(handle) && AppNative.SetWindowPos(handle, 0, frame.Left, frame.Top, frame.Width, frame.Height,
            AppNative.SwpNoZOrder | AppNative.SwpNoActivate | AppNative.SwpNoOwnerZOrder);

    private static KeySpline FrozenSpline(double x1, double y1, double x2, double y2)
    {
        var spline = new KeySpline(x1, y1, x2, y2);
        spline.Freeze();
        return spline;
    }

    public void ApplyAppearance() => AppTheme.Apply(Preferences.Appearance switch
    {
        VaultPreferencesAppearance.Light => AppearanceMode.Light,
        VaultPreferencesAppearance.Dark => AppearanceMode.Dark,
        _ => AppearanceMode.System,
    });

    /// <summary>
    /// Swift's Dock visibility (<c>keepInDock</c>): on Windows, whether Vault keeps a taskbar button while
    /// no window is open. See PORTING.md, "App architecture".
    /// </summary>
    /// <remarks>
    /// Swift: <c>keepInDock || !desktopWindows.isEmpty ? .regular : .accessory</c>. A Windows program is
    /// on the taskbar exactly while it has a window there, so "regular" needs nothing. "Accessory" removes
    /// the one button that is not a window in use: the main window kept minimised by
    /// <see cref="MainWindowClosing"/>. The tray icon stays in both.
    /// </remarks>
    private void UpdateDockVisibility()
    {
        if (IsRegular || !keptOnTaskbar || MainWindow is not { } window) return;
        // In a later turn: this runs inside window events (a closing Settings window, the app quitting),
        // where a window must not be closed. A window that is closed by then is left alone.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (disposed || IsRegular || !keptOnTaskbar || !ReferenceEquals(window, MainWindow)) return;
            keptOnTaskbar = false;
            window.Close();
        }));
    }

    /// <summary>Swift's <c>.regular</c> activation policy: Vault shows in the Dock, here on the taskbar.</summary>
    private bool IsRegular => Preferences.KeepInDock || desktopWindows.Count != 0;

    public void WindowDidAppear(string kind = "main")
    {
        _ = desktopWindows.Add(kind);
        UpdateDockVisibility();
        Windows.Activate();
        InstallDebugHooks();
        // Opening the main window while locked asks for Windows Hello straight away,
        // instead of waiting for a click on Unlock. The test app keeps its own flow.
        if (kind == "main" && !Unlocked && !AppInfo.Current.IsTestApp) Unlock();
    }

    public void WindowDidDisappear(string kind = "main")
    {
        _ = FlushAllHistory();
        _ = desktopWindows.Remove(kind);
        UpdateDockVisibility();
    }

    /// <summary>
    /// Starting Vault with the environment variable VAULT_DEBUG_HOOKS=1 lets a script toggle the pane
    /// (used to check the resize animation). Swift listens on DistributedNotificationCenter; here it is
    /// <c>LocalNotificationCenter</c> with the same names.
    /// </summary>
    private void InstallDebugHooks()
    {
        if (debugHooksInstalled || Environment.GetEnvironmentVariable("VAULT_DEBUG_HOOKS") != "1") return;
        debugHooksInstalled = true;
        var center = new LocalNotificationCenter(AppInfo.Current.BundleIdentifier ?? "local.vault");
        debugNotifications = center;
        _ = center.AddObserver("local.vault.debug.toggleDetails", _ => ToggleDetails());
        _ = center.AddObserver("local.vault.debug.closeMain", _ => MainWindow?.Close());
        // The object is "WIDTHxHEIGHT". Resizes the main window, then reports its resize limits in the status line.
        _ = center.AddObserver("local.vault.debug.resize", text =>
        {
            var parts = new List<double>();
            foreach (var part in (text ?? "").Split('x', StringSplitOptions.RemoveEmptyEntries))
            {
                if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) parts.Add(number);
            }
            if (MainWindow is not { } window) return;
            var chrome = ContentWidth(window) is { } content ? Math.Max(0, window.ActualWidth - content) : 0;
            if (parts.Count == 2)
            {
                // The top-left corner stays, as in Swift (which moves the origin because its y axis points up).
                window.Width = parts[0] + chrome;
                window.Height = parts[1];
            }
            var minimum = Math.Max(0, window.MinWidth - chrome);
            var maximum = window.MaxWidth - chrome;
            var resizable = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
            StatusMessage = string.Create(CultureInfo.InvariantCulture,
                $"{(resizable ? "R" : "F")} {(int)minimum}-{(maximum > 9999 ? "inf" : ((int)maximum).ToString(CultureInfo.InvariantCulture))}");
        });
    }
}
