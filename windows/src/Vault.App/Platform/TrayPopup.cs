using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Vault.App.Design;

namespace Vault.App.Platform;

/// <summary>
/// The panel the tray icon opens: a borderless window with the design kit's popover look (rounded, raised)
/// that sizes itself to its content. It is kept, hidden, between openings.
/// </summary>
internal sealed class TrayPopupWindow : Window, IPromptOwner
{
    /// <summary>Transparent room around the panel for its shadow, in WPF units (as the kit's Popover).</summary>
    internal static readonly Thickness ShadowRoom = new(12, 6, 12, 18);

    private const double CornerRadiusUnits = 10;
    private const int WaInactive = 0;

    private readonly ContentPresenter presenter = new();
    private readonly Grid root;
    private readonly Border clipHost;
    private PixelRect anchor;
    private WinEventHook? foregroundHook;
    private DispatcherTimer? releaseCheck;
    private int holds;
    private bool destroyed;

    public TrayPopupWindow()
    {
        Title = "Vault";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        clipHost = new Border { Child = presenter };
        clipHost.SizeChanged += (_, _) => UpdateClip();
        var surface = new Border
        {
            CornerRadius = new CornerRadius(CornerRadiusUnits),
            BorderThickness = new Thickness(1),
            Child = clipHost,
        };
        surface.SetResourceReference(Border.BackgroundProperty, "PopoverBackgroundBrush");
        surface.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        // The shadow sits on a background-only sibling, as in the kit's Popover.
        var shadow = new Border { CornerRadius = new CornerRadius(CornerRadiusUnits) };
        shadow.SetResourceReference(Border.BackgroundProperty, "PopoverBackgroundBrush");
        shadow.SetResourceReference(EffectProperty, "PopupShadow");
        root = new Grid { Margin = ShadowRoom };
        _ = root.Children.Add(shadow);
        _ = root.Children.Add(surface);
        UiFonts.ApplyWindowDefaults(root);
        root.SetResourceReference(TextElement.ForegroundProperty, "LabelPrimaryBrush");
        Content = root;

        KeyDown += OnKeyDown;
        SizeChanged += (_, _) => Reposition();
        DpiChanged += (_, _) => Reposition();
        TrayWindows.KeepOutOfMainWindow(this);
    }

    /// <summary><see cref="Environment.TickCount64"/> when the panel was last closed; long ago before the first time.</summary>
    public long DismissedAt { get; private set; } = long.MinValue / 2;

    /// <summary>Raised after the panel was hidden.</summary>
    public event EventHandler? Dismissed;

    /// <summary>Shows <paramref name="content"/> next to <paramref name="anchor"/> (the tray icon, in screen pixels).</summary>
    public void Open(UIElement content, PixelRect anchor, bool activate)
    {
        if (destroyed) return;
        if (!ReferenceEquals(presenter.Content, content)) presenter.Content = content;
        this.anchor = anchor;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        // Onto the icon's monitor first: the size in pixels depends on that monitor's scaling.
        var work = Displays.ForRect(anchor).WorkArea;
        _ = AppNative.SetWindowPos(handle, 0, work.Left, work.Top, 0, 0,
            AppNative.SwpNoSize | AppNative.SwpNoZOrder | AppNative.SwpNoActivate | AppNative.SwpNoOwnerZOrder);
        Reposition();
        ShowActivated = activate;
        Show();
        Reposition();
        foregroundHook ??= new WinEventHook(AppNative.EventSystemForeground, AppNative.EventSystemForeground, 0, 0,
            (_, window, _, _) => OnForegroundChanged(window));
        if (!activate) return;
        _ = Activate();
        _ = AppNative.SetForegroundWindow(handle);
        // The keyboard works at once: focus goes to the first control of the content.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsVisible && !IsKeyboardFocusWithin) _ = root.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        });
    }

    /// <summary>
    /// Hides the panel. Ignored while a Windows prompt that belongs to the panel is open
    /// (see <see cref="HoldOpen"/>). Nothing is activated in its place.
    /// </summary>
    public void Dismiss()
    {
        if (!IsVisible || holds > 0) return;
        Conceal();
    }

    public IDisposable HoldOpen()
    {
        holds++;
        return new Hold(this);
    }

    /// <summary>Closes the window for good and lets go of the content.</summary>
    public void Destroy()
    {
        if (destroyed) return;
        if (IsVisible) Conceal();
        destroyed = true;
        presenter.Content = null;
        Close();
    }

    /// <summary>Another window became the one in use. Called by the foreground hook; internal for tests.</summary>
    internal void OnForegroundChanged(nint window)
    {
        if (!IsVisible || holds > 0) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (window == handle || TrayWindows.IsOwnedBy(window, handle)) return;
        Conceal();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        TrayWindows.HideFromTaskSwitcher(handle);
        HwndSource.FromHwnd(handle)?.AddHook(OnWindowMessage);
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != AppNative.WmActivate || (wParam.ToInt64() & 0xFFFF) != WaInactive) return 0;
        if (!IsVisible || holds > 0) return 0;
        // A sheet, alert or file dialog of the panel taking over is not the user leaving the panel.
        if (lParam != 0 && TrayWindows.IsOwnedBy(lParam, window)) return 0;
        // Decided after Windows has finished moving the activation.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!IsVisible || holds > 0 || IsForegroundOurs()) return;
            Conceal();
        });
        return 0;
    }

    private void Conceal()
    {
        foregroundHook?.Dispose();
        foregroundHook = null;
        releaseCheck?.Stop();
        releaseCheck = null;
        DismissedAt = Environment.TickCount64;
        Hide();
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    private void EndHold()
    {
        if (holds > 0) holds--;
        if (holds > 0 || !IsVisible || destroyed) return;
        // The prompt has closed. Windows gives the keyboard back to the panel; if it went elsewhere
        // instead, the panel is no longer in use and closes like on any other click outside it.
        releaseCheck?.Stop();
        releaseCheck = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        releaseCheck.Tick += (_, _) =>
        {
            releaseCheck?.Stop();
            releaseCheck = null;
            if (IsVisible && holds == 0 && !IsForegroundOurs()) Conceal();
        };
        releaseCheck.Start();
    }

    private bool IsForegroundOurs()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var foreground = AppNative.GetForegroundWindow();
        return foreground != 0 && (foreground == handle || TrayWindows.IsOwnedBy(foreground, handle));
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // Bubbling: a control inside that uses Escape itself (an open list, a text field) comes first.
        if (e.Key != Key.Escape || e.Handled) return;
        e.Handled = true;
        Dismiss();
    }

    private void UpdateClip() =>
        clipHost.Clip = new RectangleGeometry(new Rect(0, 0, clipHost.ActualWidth, clipHost.ActualHeight), CornerRadiusUnits - 1, CornerRadiusUnits - 1);

    /// <summary>Puts the window where <see cref="TrayPlacement"/> says, for its size and the icon's monitor as they are now.</summary>
    private void Reposition()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || destroyed || anchor.IsEmpty) return;
        var display = Displays.ForRect(anchor);
        var scale = ScreenUnits.ScaleOf(handle);
        PixelSize size;
        if (IsVisible && AppNative.GetWindowRect(handle, out var rect))
        {
            size = PixelRect.From(rect).Size;
        }
        else
        {
            root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            size = ScreenUnits.ToPixels(root.DesiredSize, scale);
        }
        var left = ScreenUnits.ToPixels(ShadowRoom.Left, scale);
        var top = ScreenUnits.ToPixels(ShadowRoom.Top, scale);
        var right = ScreenUnits.ToPixels(ShadowRoom.Right, scale);
        var bottom = ScreenUnits.ToPixels(ShadowRoom.Bottom, scale);
        var panel = new PixelSize(Math.Max(1, size.Width - left - right), Math.Max(1, size.Height - top - bottom));
        var placed = TrayPlacement.Place(panel, anchor, display.Bounds, display.WorkArea, scale);
        _ = AppNative.SetWindowPos(handle, 0, placed.Left - left, placed.Top - top, 0, 0,
            AppNative.SwpNoSize | AppNative.SwpNoZOrder | AppNative.SwpNoActivate | AppNative.SwpNoOwnerZOrder);
    }

    /// <summary>The visible panel (without the shadow room) in screen pixels; for tests.</summary>
    internal PixelRect? PanelBounds
    {
        get
        {
            if (ScreenUnits.BoundsOf(this) is not { } bounds) return null;
            var scale = ScreenUnits.ScaleOf(new WindowInteropHelper(this).Handle);
            var left = ScreenUnits.ToPixels(ShadowRoom.Left, scale);
            var top = ScreenUnits.ToPixels(ShadowRoom.Top, scale);
            return new PixelRect(bounds.Left + left, bounds.Top + top,
                bounds.Width - left - ScreenUnits.ToPixels(ShadowRoom.Right, scale),
                bounds.Height - top - ScreenUnits.ToPixels(ShadowRoom.Bottom, scale));
        }
    }

    private sealed class Hold(TrayPopupWindow owner) : IDisposable
    {
        private bool released;

        public void Dispose()
        {
            if (released) return;
            released = true;
            if (owner.Dispatcher.CheckAccess()) owner.EndHold();
            else if (!owner.Dispatcher.HasShutdownStarted) _ = owner.Dispatcher.BeginInvoke(owner.EndHold);
        }
    }
}

/// <summary>
/// An invisible one-pixel window at the click point that carries the tray icon's menu: WPF places a menu
/// relative to an element (so the monitor's scaling is right), and a menu only closes on a click elsewhere
/// when its window is the active one.
/// </summary>
internal sealed class TrayMenuAnchor : Window
{
    private ContextMenu? current;
    private bool destroyed;

    public TrayMenuAnchor()
    {
        Title = "Vault";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 1;
        Height = 1;
        WindowStartupLocation = WindowStartupLocation.Manual;
        TrayWindows.KeepOutOfMainWindow(this);
    }

    public bool IsMenuOpen => current is { IsOpen: true };

    public void Open(ContextMenu menu, PixelPoint at, bool activate)
    {
        if (destroyed) return;
        CloseMenu();
        var handle = new WindowInteropHelper(this).EnsureHandle();
        _ = AppNative.SetWindowPos(handle, 0, at.X, at.Y, 0, 0,
            AppNative.SwpNoSize | AppNative.SwpNoZOrder | AppNative.SwpNoActivate | AppNative.SwpNoOwnerZOrder);
        ShowActivated = activate;
        Show();
        if (activate)
        {
            _ = Activate();
            _ = AppNative.SetForegroundWindow(handle);
        }
        current = menu;
        menu.Closed -= OnMenuClosed;
        menu.Closed += OnMenuClosed;
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    public void CloseMenu()
    {
        if (current is { } menu) menu.IsOpen = false;
    }

    public void Destroy()
    {
        if (destroyed) return;
        CloseMenu();
        destroyed = true;
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        TrayWindows.HideFromTaskSwitcher(new WindowInteropHelper(this).Handle);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        CloseMenu();
    }

    private void OnMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            // WPF reports a closing a moment later. Opened again meanwhile (a second right-click on the
            // icon), the menu is in use and this is the report of the earlier closing.
            if (menu.IsOpen && ReferenceEquals(current, menu)) return;
            menu.Closed -= OnMenuClosed;
            if (ReferenceEquals(menu.PlacementTarget, this)) menu.PlacementTarget = null;
            if (ReferenceEquals(current, menu)) current = null;
        }
        if (!destroyed && current is null) Hide();
    }
}

internal static class TrayWindows
{
    /// <summary>Makes the window a tool window: no taskbar button and not in Alt+Tab.</summary>
    public static void HideFromTaskSwitcher(nint window)
    {
        if (window == 0) return;
        var style = AppNative.WindowExStyle(window) | AppNative.WsExToolWindow;
        _ = AppNative.SetWindowLongPtr(window, AppNative.GwlExStyle, (nint)style);
    }

    /// <summary>True when <paramref name="window"/> is owned, directly or through other owned windows, by <paramref name="owner"/>.</summary>
    public static bool IsOwnedBy(nint window, nint owner)
    {
        if (window == 0 || owner == 0) return false;
        var current = window;
        for (var depth = 0; depth < 32; depth++)
        {
            current = AppNative.GetWindow(current, AppNative.GwOwner);
            if (current == 0) return false;
            if (current == owner) return true;
        }
        return false;
    }

    /// <summary>
    /// WPF makes the first window an application creates its main window. A helper window made before the
    /// real main window must not take that place.
    /// </summary>
    public static void KeepOutOfMainWindow(Window helper)
    {
        var application = Application.Current;
        if (application is not null && ReferenceEquals(application.MainWindow, helper)) application.MainWindow = null;
    }
}
