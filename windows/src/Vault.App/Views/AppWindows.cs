using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Size, resizing and position of the windows. SwiftUI derives them from the scenes
// (`.windowResizability(.contentSize)`: the content decides the size and its limits) and AppKit remembers where
// each window was. Here:
//
// - Main window: resizable. Its first size is the content size of the pane state (VaultModel.WindowWidth by
//   Metrics.ContentHeight, plus the toolbar row that the Mac keeps in the title bar), or the size it had when it
//   was last closed. MainWindowView sets the resize limits on every refresh; VaultModel.Attach corrects the width
//   and animates it between compact and expanded. It opens in the middle of the primary monitor, or where it was
//   last closed when that place is still on a monitor (moved back inside when it would hang over the edge).
//   The frame is kept in the preferences under "VaultWindowFrame.main" (AppKit: the window's frame autosave).
// - Settings and Confirmations: their views have a fixed size (which changes with the page or the selection), so
//   the window follows its content for its whole life and cannot be resized. They open in the middle of the
//   primary monitor; their place is not remembered. One that would open exactly on another window of Vault
//   (the Confirmations windows of two accounts) is moved down and right by a step, as AppKit cascades.
// - A Windows window has borders. Every size of the model and of the saved frame is the size of the content (the
//   client area); the first layout sizes the window around the content, so the frame comes out exact at any scaling.

/// <summary>
/// The app's windows: the Swift scenes of VaultApp.swift. One main window, one Settings window, one
/// Confirmations window per account. Opening a window that is open brings it to the front. Created once
/// by App at start; the model and every view reach it through <see cref="IAppWindows"/>.
/// </summary>
public sealed class AppWindows : IAppWindows
{
    private readonly VaultModel model;
    private readonly Action quit;
    private readonly Dictionary<(string Id, Guid? Value), Window> open = [];

    /// <param name="model">The app's model.</param>
    /// <param name="quit">Ends the app through the ordered shutdown (Application.Shutdown).</param>
    public AppWindows(VaultModel model, Action quit)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.quit = quit ?? throw new ArgumentNullException(nameof(quit));
        OpenWindow = Open;
        DismissWindow = Dismiss;
    }

    public OpenWindowAction OpenWindow { get; }

    public DismissWindowAction DismissWindow { get; }

    /// <summary>Makes the content of a window. Replaced by tests, which must not build the real screens.</summary>
    internal Func<string, Guid?, FrameworkElement?> ContentFactory { get; set; } = CreateContent;

    /// <summary>
    /// Shows a window (when it is hidden) and puts it in front. Replaced by tests, which must not take the
    /// keyboard away from the person at the PC.
    /// </summary>
    internal Func<Window, bool> BringToFront { get; set; } = WindowActivation.BringToFront;

    /// <summary>Runs on every new window before it is shown. Tests use it to keep the window off the screen.</summary>
    internal Action<Window>? Configure { get; set; }

    /// <summary>Where the main window's frame is remembered. Replaced by tests.</summary>
    internal UserDefaults Defaults { get; set; } = UserDefaults.Standard;

    /// <summary>The monitors a remembered frame is checked against. Replaced by tests.</summary>
    internal Func<IReadOnlyList<DisplayInfo>> DisplaysNow { get; set; } = Displays.All;

    /// <summary>The preferences key of the main window's frame.</summary>
    internal const string MainFrameKey = "VaultWindowFrame.main";

    /// <summary>The title of the main window: "Vault", or the test app's workspace title.</summary>
    public static string MainWindowTitle(bool isTestApp, bool usesDisposableStorage) =>
        !isTestApp ? "Vault" : usesDisposableStorage ? "Vault Test · Disposable workspace" : "Vault Test · Saved workspace";

    public void OpenSettings() => Open(WindowID.Settings, null);

    public void Activate()
    {
        // NSApp.activate(ignoringOtherApps:): the window the user last used comes forward.
        var window = Application.Current?.Windows.OfType<VaultWindow>().FirstOrDefault(candidate => candidate.IsActive)
            ?? open.Values.LastOrDefault();
        if (window is not null) _ = BringToFront(window);
        else _ = WindowActivation.ActivateApp();
    }

    public void Quit() => quit();

    public Window? Find(string id, Guid? value = null) => open.GetValueOrDefault(Key(id, value));

    private static (string Id, Guid? Value) Key(string id, Guid? value) =>
        (id, id == WindowID.Confirmations ? value : null);

    private void Open(string id, Guid? value)
    {
        var key = Key(id, value);
        if (open.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            _ = BringToFront(existing);
            return;
        }
        if (ContentFactory(id, key.Value) is not { } content) return;
        var window = new VaultWindow(model, this)
        {
            Title = id switch
            {
                WindowID.Main => MainWindowTitle(AppInfo.Current.IsTestApp, model.UsesDisposableStorage),
                WindowID.Confirmations => "Confirmations",
                _ => "Vault Settings",
            },
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = content,
        };
        SavedFrame? remembered = null;
        if (id == WindowID.Main)
        {
            remembered = PrepareMainWindow(window, content);
        }
        else
        {
            // `.windowResizability(.contentSize)` around a view of fixed size: the window follows its content.
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.ResizeMode = ResizeMode.CanMinimize;
            // Once it has its place in the middle of the screen: not exactly on top of another window of Vault.
            window.Loaded += (_, _) => Cascade(window);
        }
        open[key] = window;
        window.Closed += (_, _) =>
        {
            if (open.TryGetValue(key, out var current) && ReferenceEquals(current, window)) _ = open.Remove(key);
        };
        if (remembered is { } frame) MoveTo(window, frame);
        Configure?.Invoke(window);
        _ = BringToFront(window);
    }

    // MARK: Cascading

    /// <summary>How far a window opens from another one that is at the same place, in WPF units: about a title bar, as Windows cascades.</summary>
    private const double CascadeStep = 26;

    /// <summary>
    /// The Confirmations windows of two accounts would open exactly on top of each other, the second hiding the
    /// first. AppKit cascades the windows of a window group; so does this: a window whose corner another window
    /// of Vault has moves down and right by a step, as often as needed and as long as it stays on its monitor.
    /// </summary>
    private void Cascade(Window window)
    {
        if (window.WindowState != WindowState.Normal || ScreenUnits.BoundsOf(window) is not { } frame) return;
        var taken = new List<PixelPoint>();
        foreach (var other in open.Values)
        {
            if (ReferenceEquals(other, window) || !other.IsVisible || other.WindowState != WindowState.Normal) continue;
            if (ScreenUnits.BoundsOf(other) is { } bounds) taken.Add(new PixelPoint(bounds.Left, bounds.Top));
        }
        if (Displays.LargestIntersection(DisplaysNow(), frame) is not { } display) return;
        var place = Cascaded(frame, taken, display.WorkArea, ScreenUnits.ToPixels(CascadeStep, display.Scale));
        if (place != new PixelPoint(frame.Left, frame.Top)) _ = ScreenUnits.Move(window, place);
    }

    /// <summary>
    /// The top-left corner for a window with this frame so that it is not at a corner that is taken: moved by
    /// <paramref name="step"/> down and right until it is free, but never out of <paramref name="workArea"/>.
    /// </summary>
    internal static PixelPoint Cascaded(PixelRect frame, IReadOnlyList<PixelPoint> taken, PixelRect workArea, int step)
    {
        ArgumentNullException.ThrowIfNull(taken);
        var place = new PixelPoint(frame.Left, frame.Top);
        if (step <= 0) return place;
        while (taken.Contains(place))
        {
            var next = new PixelPoint(place.X + step, place.Y + step);
            if (next.X + frame.Width > workArea.Right || next.Y + frame.Height > workArea.Bottom) break;
            place = next;
        }
        return place;
    }

    // MARK: The main window's frame

    /// <summary>
    /// The size of the frame around the content of a window that has been laid out (borders and title bar), in
    /// WPF units; null before the first layout. The root of the window's template fills the client area.
    /// </summary>
    internal static Size? ChromeOf(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return ClientSizeOf(window) is { } client
            ? new Size(Math.Max(0, window.ActualWidth - client.Width), Math.Max(0, window.ActualHeight - client.Height))
            : null;
    }

    private static Size? ClientSizeOf(Window window) =>
        VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is FrameworkElement root
        && root.ActualWidth > 0 && root.ActualHeight > 0 && window.ActualWidth > 0
            ? new Size(root.ActualWidth, root.ActualHeight)
            : null;

    /// <summary>The smallest content of the main window in a pane state: the panes and the toolbar row.</summary>
    internal static Size MainContentMinimum(bool expanded) =>
        new(VaultModel.WindowWidth(expanded), Metrics.ContentHeight + MainWindowView.ToolbarHeight);

    /// <summary>
    /// Gives the main window its first size and starts remembering its frame. Returns the remembered frame
    /// to move the window to, or null when it opens in the middle of the screen.
    /// </summary>
    private SavedFrame? PrepareMainWindow(Window window, FrameworkElement content)
    {
        var expanded = model.ShowDetails;
        var minimum = MainContentMinimum(expanded);
        var remembered = SavedFrame.Parse(Defaults.String(MainFrameKey)) is { } saved
            ? Placement(saved, minimum, widthIsFixed: !expanded, DisplaysNow())
            : null;
        var size = remembered is { } frame ? new Size(frame.Width, frame.Height) : minimum;

        window.ResizeMode = ResizeMode.CanResize;
        // The first layout sizes the window around its content, so the frame is the content plus the borders
        // exactly. Once the window is laid out it keeps that size and the content follows the window.
        content.Width = size.Width;
        content.Height = size.Height;
        window.SizeToContent = SizeToContent.WidthAndHeight;
        void Settle(object sender, RoutedEventArgs e)
        {
            window.Loaded -= Settle;
            window.SizeToContent = SizeToContent.Manual;
            content.ClearValue(FrameworkElement.WidthProperty);
            content.ClearValue(FrameworkElement.HeightProperty);
        }
        window.Loaded += Settle;

        // The frame the window last had as an ordinary window (not minimised, not maximised).
        SavedFrame? last = null;
        void Remember()
        {
            if (window.WindowState != WindowState.Normal || !window.IsVisible) return;
            if (ScreenUnits.BoundsOf(window) is not { } bounds || ClientSizeOf(window) is not { } client) return;
            // Windows parks a window that is being minimised far off the screen before its state changes.
            if (bounds.Left <= -32000 && bounds.Top <= -32000) return;
            last = new SavedFrame(bounds.Left, bounds.Top, client.Width, client.Height);
        }
        window.LocationChanged += (_, _) => Remember();
        window.SizeChanged += (_, _) => Remember();
        // Also when the close is refused ("Keep Vault on the taskbar") and when the app quits.
        window.Closing += (_, _) =>
        {
            if (last is { } current) Defaults.Set(current.ToString(), MainFrameKey);
        };
        return remembered;
    }

    /// <summary>Puts the window's top-left corner where the remembered frame has it (screen pixels).</summary>
    private static void MoveTo(Window window, SavedFrame frame)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        _ = new WindowInteropHelper(window).EnsureHandle();
        _ = ScreenUnits.Move(window, new PixelPoint(frame.Left, frame.Top));
    }

    /// <summary>The frame's borders, roughly, in WPF units: only used to keep a remembered frame on its monitor.</summary>
    private static readonly Size ApproximateChrome = new(16, 40);

    /// <summary>The invisible resize border of a window, roughly: a window at the edge of the screen hangs over by this much.</summary>
    private const double EdgeSlack = 8;

    /// <summary>
    /// Where and how large the main window opens for a remembered frame: on the monitor that shows most of
    /// it, at least <paramref name="minimum"/> large, no larger than that monitor's work area, and moved back
    /// inside when it would hang over the edge. Null when no monitor shows any of the frame (the monitor it was
    /// on is gone): the window then opens as if for the first time.
    /// </summary>
    /// <param name="widthIsFixed">The compact window: always exactly the minimum width.</param>
    internal static SavedFrame? Placement(SavedFrame saved, Size minimum, bool widthIsFixed, IReadOnlyList<DisplayInfo> displays)
    {
        ArgumentNullException.ThrowIfNull(displays);
        var width = widthIsFixed ? minimum.Width : Math.Max(minimum.Width, saved.Width);
        var height = Math.Max(minimum.Height, saved.Height);
        DisplayInfo? display = null;
        long best = 0;
        foreach (var candidate in displays)
        {
            var area = Outer(saved.Left, saved.Top, width, height, candidate.Scale).Intersect(candidate.WorkArea).Area;
            if (area <= best) continue;
            best = area;
            display = candidate;
        }
        if (display is null) return null;
        var scale = display.Scale;
        var work = display.WorkArea;
        if (!widthIsFixed) width = Math.Max(minimum.Width, Math.Min(width, work.Width / scale - ApproximateChrome.Width));
        height = Math.Max(minimum.Height, Math.Min(height, work.Height / scale - ApproximateChrome.Height));
        var slack = ScreenUnits.ToPixels(EdgeSlack, scale);
        var reachable = PixelRect.FromEdges(work.Left - slack, work.Top, work.Right + slack, work.Bottom + slack);
        var moved = Outer(saved.Left, saved.Top, width, height, scale).MovedInside(reachable);
        return new SavedFrame(moved.Left, moved.Top, width, height);
    }

    private static PixelRect Outer(int left, int top, double width, double height, double scale) =>
        new(left, top, ScreenUnits.ToPixelsCeiling(width + ApproximateChrome.Width, scale),
            ScreenUnits.ToPixelsCeiling(height + ApproximateChrome.Height, scale));

    /// <summary>
    /// The main window's frame as it is remembered: the top-left corner of the window in screen pixels and the
    /// size of its content in WPF units (so the size holds on a monitor with another scaling).
    /// </summary>
    internal readonly record struct SavedFrame(int Left, int Top, double Width, double Height)
    {
        /// <summary>"left,top,width,height"; null for anything else.</summary>
        public static SavedFrame? Parse(string? text)
        {
            var parts = (text ?? "").Split(',');
            if (parts.Length != 4) return null;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var left)) return null;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var top)) return null;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var width)) return null;
            if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var height)) return null;
            return double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0
                ? new SavedFrame(left, top, width, height)
                : null;
        }

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Left},{Top},{Width:R},{Height:R}");
    }

    private void Dismiss(string id, Guid? value)
    {
        if (open.TryGetValue(Key(id, value), out var window)) window.Close();
    }

    private static FrameworkElement? CreateContent(string id, Guid? value) => id switch
    {
        WindowID.Main => new MainWindowView(),
        WindowID.Settings => new VaultSettingsView(),
        WindowID.Confirmations when value is { } accountID => new AccountConfirmationsWindow(accountID),
        _ => null,
    };
}
