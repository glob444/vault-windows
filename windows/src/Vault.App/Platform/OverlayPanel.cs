using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Vault.App.Platform;

/// <summary>
/// A borderless panel that floats above other programs' windows and never takes the keyboard away from
/// them: the counterpart of <c>ReceiptPanel</c>, an <c>NSPanel</c> with
/// <c>[.borderless, .nonactivatingPanel]</c>, <c>level = .floating</c> and <c>canBecomeKey == false</c>.
/// Derive from it or set <see cref="Window.Content"/>; place it with <see cref="ShowAt"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Clicking its buttons works, but the window it floats over stays the active one; the panel never
/// receives keyboard input.</item>
/// <item>It has no taskbar button and is not in Alt+Tab (<c>.ignoresCycle</c>).</item>
/// <item>While shown it is above all normal windows (topmost). The Swift rule "only while the account's
/// browser is in front" is the caller's: hide the panel when another program comes to the front.</item>
/// <item>The window is transparent; draw the rounded background and the shadow in the content and
/// reserve room for the shadow with <see cref="ShadowRoom"/>.</item>
/// <item>Mouse events are never passed through to the window below (the Swift panel does not do that either).</item>
/// </list>
/// </remarks>
public class OverlayPanel : Window
{
    private PixelRect? requested;

    public OverlayPanel()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        TrayWindows.KeepOutOfMainWindow(this);
    }

    /// <summary>
    /// Transparent room around the visible panel, in WPF units, for a shadow drawn by the content. The
    /// rectangle given to <see cref="ShowAt"/> is the visible panel; the window is larger by this much.
    /// </summary>
    public Thickness ShadowRoom { get; set; }

    /// <summary>The visible panel's rectangle in screen pixels while it is shown; null otherwise.</summary>
    public PixelRect? PanelBounds => IsVisible ? requested : null;

    /// <summary>
    /// <c>setFrame(_:display:)</c> and <c>orderFrontRegardless()</c>: puts the visible panel at
    /// <paramref name="panel"/> (screen pixels) and shows the window without activating it. Call it again
    /// whenever the host window moves; nothing happens when the rectangle is unchanged.
    /// </summary>
    public void ShowAt(PixelRect panel)
    {
        if (panel.IsEmpty) throw new ArgumentException("The panel rectangle is empty.", nameof(panel));
        var handle = new WindowInteropHelper(this).EnsureHandle();
        if (IsVisible && requested == panel) return;
        requested = panel;
        Apply(handle, panel);
        if (!IsVisible)
        {
            ShowActivated = false;
            Show();
        }
        // On a monitor with another scaling, Windows and WPF resize the window as it arrives there;
        // the rectangle asked for is set once more now that the window is on that monitor.
        Apply(handle, panel);
    }

    /// <summary><c>orderOut(nil)</c>: takes the panel off the screen; it can be shown again.</summary>
    public void HidePanel()
    {
        requested = null;
        if (IsVisible) Hide();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = AppNative.WindowExStyle(handle) | AppNative.WsExNoActivate | AppNative.WsExToolWindow;
        _ = AppNative.SetWindowLongPtr(handle, AppNative.GwlExStyle, (nint)style);
        HwndSource.FromHwnd(handle)?.AddHook(OnWindowMessage);
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != AppNative.WmMouseActivate) return 0;
        // A click is delivered to the content but does not make this window the active one.
        handled = true;
        return AppNative.MaNoActivate;
    }

    private void Apply(nint handle, PixelRect panel)
    {
        var display = Displays.ForRect(panel);
        var scale = display.Scale;
        var left = ScreenUnits.ToPixels(ShadowRoom.Left, scale);
        var top = ScreenUnits.ToPixels(ShadowRoom.Top, scale);
        var right = ScreenUnits.ToPixels(ShadowRoom.Right, scale);
        var bottom = ScreenUnits.ToPixels(ShadowRoom.Bottom, scale);
        _ = AppNative.SetWindowPos(handle, AppNative.HwndTopmost, panel.Left - left, panel.Top - top,
            panel.Width + left + right, panel.Height + top + bottom, AppNative.SwpNoActivate | AppNative.SwpNoOwnerZOrder);
    }
}
