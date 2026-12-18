using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

[Collection(WpfCollection.Name)]
public sealed unsafe class PlatformTrayIconTests
{
    private static nint Send(TrayIcon tray, int iconEvent, PixelPoint at = default) =>
        PlatformTestNative.SendMessageW(tray.MessageWindow, TrayIcon.CallbackMessageNumber,
            (nint)(((at.Y & 0xFFFF) << 16) | (at.X & 0xFFFF)), TrayIcon.CallbackLParam(iconEvent));

    private static TrayIcon NewTray(Func<int?>? theme = null) =>
        new("Vault platform test", theme ?? (() => 1)) { ActivatesWindows = false };

    private static Border Content(double width = 320, double height = 240) =>
        new() { Width = width, Height = height, Background = Brushes.Gray };

    private static TrayPopupWindow Popup(TrayIcon tray) => (TrayPopupWindow)tray.PopupWindow;

    [Fact]
    public void TheStructuresHaveTheSizesWindowsExpects()
    {
        Assert.Equal(8, sizeof(nint)); // x64 and arm64.
        Assert.Equal(976, sizeof(AppNative.NotifyIconData));
        Assert.Equal(40, sizeof(AppNative.NotifyIconIdentifier));
    }

    [Fact]
    public void TheEventNumberIsTheLowWordOfTheCallback()
    {
        Assert.Equal((nint)0x00010400, TrayIcon.CallbackLParam(AppNative.NinSelect));
        Assert.Equal((nint)0x0001007B, TrayIcon.CallbackLParam(AppNative.WmContextMenu));
        Assert.Equal(0x8001, TrayIcon.CallbackMessageNumber);
        Assert.NotEqual(0u, TrayIcon.TaskbarCreatedMessage);
    }

    [Fact]
    public void TheIconAppearsInTheTrayAndIsGoneAfterDispose() => StaTest.Run(() =>
    {
        var hooks = WinEventHook.LiveCountOnThisThread;
        var tray = NewTray();
        nint window;
        try
        {
            Assert.True(tray.IsVisible, "Windows did not take the icon. Is File Explorer (the taskbar) running?");
            Assert.Equal("TrayLight.ico", tray.IconFile);
            var bounds = tray.Bounds;
            Assert.NotNull(bounds);
            Assert.False(bounds.Value.IsEmpty);
            window = tray.MessageWindow;
            Assert.True(PlatformTestNative.IsWindow(window));
            Assert.False(tray.IsPopupOpen);
            Assert.NotSame(Application.Current.MainWindow, tray.PopupWindow);

            tray.ToolTip = "Vault";
            Assert.Equal("Vault", tray.ToolTip);
            tray.ToolTip = new string('x', 300); // Longer than Windows shows: cut, not an error.
            Assert.True(tray.IsVisible);
        }
        finally
        {
            tray.Dispose();
        }
        Assert.False(tray.IsVisible);
        Assert.Null(tray.Bounds);
        Assert.False(PlatformTestNative.IsWindow(window));
        Assert.Equal(hooks, WinEventHook.LiveCountOnThisThread);
        tray.Dispose(); // Twice is fine.
        Assert.Throws<ObjectDisposedException>(() => tray.ShowPopup());
    });

    [Fact]
    public void TheGlyphFollowsTheTaskbarColour() => StaTest.Run(() =>
    {
        int? light = 0;
        using var tray = NewTray(() => light);
        Assert.Equal("TrayDark.ico", tray.IconFile);

        var colours = Marshal.StringToHGlobalUni("ImmersiveColorSet");
        var other = Marshal.StringToHGlobalUni("Policy");
        try
        {
            light = 1;
            // Another setting changed: the icon is not touched.
            _ = PlatformTestNative.SendMessageW(tray.MessageWindow, AppNative.WmSettingChange, 0, other);
            _ = PlatformTestNative.SendMessageW(tray.MessageWindow, AppNative.WmSettingChange, 0, 0);
            Assert.Equal("TrayDark.ico", tray.IconFile);

            _ = PlatformTestNative.SendMessageW(tray.MessageWindow, AppNative.WmSettingChange, 0, colours);
            Assert.Equal("TrayLight.ico", tray.IconFile);

            light = null;
            _ = PlatformTestNative.SendMessageW(tray.MessageWindow, AppNative.WmSettingChange, 0, colours);
            Assert.Equal("Tray.ico", tray.IconFile);
            Assert.True(tray.IsVisible);
            Assert.NotNull(tray.Bounds);
        }
        finally
        {
            Marshal.FreeHGlobal(colours);
            Marshal.FreeHGlobal(other);
        }
    });

    [Fact]
    public void WhenFileExplorerRestartsTheIconIsPutBack() => StaTest.Run(() =>
    {
        using var tray = NewTray();
        Assert.NotNull(tray.Bounds);

        // What a restarted File Explorer leaves: no icon, and the announcement of its new taskbar.
        var data = new AppNative.NotifyIconData { Size = (uint)sizeof(AppNative.NotifyIconData), Window = tray.MessageWindow, Id = 1 };
        Assert.True(AppNative.Shell_NotifyIconW(AppNative.NimDelete, &data));
        Assert.Null(tray.Bounds);

        _ = PlatformTestNative.SendMessageW(tray.MessageWindow, (int)TrayIcon.TaskbarCreatedMessage, 0, 0);

        Assert.True(tray.IsVisible);
        Assert.NotNull(tray.Bounds);
        // Announced although the icon is still there (a scaling change does that): nothing breaks.
        _ = PlatformTestNative.SendMessageW(tray.MessageWindow, (int)TrayIcon.TaskbarCreatedMessage, 0, 0);
        Assert.True(tray.IsVisible);
        Assert.NotNull(tray.Bounds);
    });

    [Fact]
    public void AClickOpensThePanelNextToTheIconAndTheNextClickClosesIt() => StaTest.Run(() =>
    {
        using var tray = NewTray();
        var content = Content();
        var clicked = 0;
        var opened = 0;
        var closed = 0;
        tray.Clicked += (_, _) => clicked++;
        tray.PopupOpened += (_, _) => opened++;
        tray.PopupClosed += (_, _) => closed++;
        // Without content a click is only reported.
        _ = Send(tray, AppNative.NinSelect);
        Assert.Equal(1, clicked);
        Assert.False(tray.IsPopupOpen);

        tray.PopupContent = content;
        _ = Send(tray, AppNative.WmLButtonDown);
        _ = Send(tray, AppNative.NinSelect);
        Assert.Equal(2, clicked);
        Assert.Equal(1, opened);
        Assert.True(tray.IsPopupOpen);

        // Where the arithmetic says, for the icon, its monitor and that monitor's scaling.
        var icon = tray.Bounds!.Value;
        var display = Displays.ForRect(icon);
        var handle = PlatformTestWindow.HandleOf(tray.PopupWindow);
        var scale = ScreenUnits.ScaleOf(handle);
        var panel = Popup(tray).PanelBounds!.Value;
        // The content and the one-unit line around it.
        Assert.InRange(panel.Width, (int)(322 * scale) - 2, (int)(322 * scale) + 2);
        Assert.InRange(panel.Height, (int)(242 * scale) - 2, (int)(242 * scale) + 2);
        // Opened by a test, it did not take the keyboard.
        Assert.NotEqual(handle, PlatformTestNative.GetForegroundWindow());
        Assert.Equal(TrayPlacement.Place(panel.Size, icon, display.Bounds, display.WorkArea, scale), panel);
        Assert.Equal(panel, panel.Intersect(display.WorkArea));
        var style = PlatformTestNative.GetWindowLongPtrW(handle, PlatformTestNative.GwlExStyle).ToInt64();
        Assert.NotEqual(0, style & PlatformTestNative.WsExToolWindow);
        Assert.NotEqual(0, style & PlatformTestNative.WsExTopmost);
        Assert.False(tray.PopupWindow.ShowInTaskbar);

        // The second click: the press closes the panel, the release must not open it again.
        _ = Send(tray, AppNative.WmLButtonDown);
        Assert.False(tray.IsPopupOpen);
        Assert.Equal(1, closed);
        _ = Send(tray, AppNative.NinSelect);
        Assert.False(tray.IsPopupOpen);
        Assert.Equal(2, clicked);
        Assert.Equal(1, opened);

        // A press that arrives just after the panel closed, because the press itself took the foreground
        // away, is still the click that closed it.
        Assert.Equal(300, tray.ReopenGuardMilliseconds);
        tray.ReopenGuardMilliseconds = 3_600_000;
        _ = Send(tray, AppNative.WmLButtonDown);
        _ = Send(tray, AppNative.NinSelect);
        Assert.False(tray.IsPopupOpen);
        Assert.Equal(1, opened);

        // A later click opens it again, with the same content.
        tray.ReopenGuardMilliseconds = -1;
        _ = Send(tray, AppNative.WmLButtonDown);
        _ = Send(tray, AppNative.NinSelect);
        Assert.True(tray.IsPopupOpen);
        Assert.Equal(2, opened);
        Assert.Same(content, tray.PopupContent);
        Assert.Equal(panel, Popup(tray).PanelBounds);

        tray.ClosePopup();
        Assert.False(tray.IsPopupOpen);
        Assert.Equal(2, closed);
        tray.ClosePopup();
        Assert.Equal(2, closed);
    });

    [Fact]
    public void TheKeyboardOpensThePanelOnceAlthoughWindowsReportsEnterTwice() => StaTest.Run(() =>
    {
        using var tray = NewTray();
        tray.PopupContent = Content();
        var clicked = 0;
        tray.Clicked += (_, _) => clicked++;

        _ = Send(tray, AppNative.NinKeySelect);
        _ = Send(tray, AppNative.NinKeySelect);

        Assert.True(tray.IsPopupOpen);
        Assert.Equal(1, clicked);
    });

    [Fact]
    public void ThePanelClosesOnEscapeAndWhenAnotherWindowComesToTheFront() => StaTest.Run(() =>
    {
        using var tray = NewTray();
        tray.PopupContent = Content();
        var closed = 0;
        tray.PopupClosed += (_, _) => closed++;
        var other = PlatformTestWindow.Show(width: 100, height: 100);
        try
        {
            tray.ShowPopup(null, activate: false);
            Assert.True(tray.IsPopupOpen);
            var popup = Popup(tray);
            var handle = PlatformTestWindow.HandleOf(popup);

            // The panel itself coming to the front is not a reason to close.
            popup.OnForegroundChanged(handle);
            Assert.True(tray.IsPopupOpen);
            popup.OnForegroundChanged(PlatformTestWindow.HandleOf(other));
            Assert.False(tray.IsPopupOpen);
            Assert.Equal(1, closed);

            tray.ShowPopup(null, activate: false);
            popup.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(popup)!, 0, Key.A) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.True(tray.IsPopupOpen);
            popup.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(popup)!, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.False(tray.IsPopupOpen);
            Assert.Equal(2, closed);

            // A control inside that uses Escape itself keeps the panel open.
            var field = new TextBox();
            field.KeyDown += (_, e) => e.Handled = e.Key == Key.Escape;
            tray.PopupContent = field;
            tray.ShowPopup(null, activate: false);
            field.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(popup)!, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.True(tray.IsPopupOpen);
            tray.TogglePopup();
            Assert.False(tray.IsPopupOpen);
            Assert.Equal(3, closed);
        }
        finally
        {
            other.Close();
        }
    });

    [Fact]
    public void WhileAWindowsPromptBelongsToThePanelItStaysOpen() => StaTest.Run(() =>
    {
        using var tray = NewTray();
        tray.PopupContent = Content();
        var other = PlatformTestWindow.Show(width: 100, height: 100);
        try
        {
            tray.ShowPopup(null, activate: false);
            var popup = Popup(tray);
            IPromptOwner owner = popup;

            var first = owner.HoldOpen();
            var second = owner.HoldOpen();
            popup.OnForegroundChanged(PlatformTestWindow.HandleOf(other));
            tray.ClosePopup();
            Assert.True(tray.IsPopupOpen);

            first.Dispose();
            first.Dispose(); // Twice counts once.
            popup.OnForegroundChanged(PlatformTestWindow.HandleOf(other));
            Assert.True(tray.IsPopupOpen);

            // The prompt is over. The panel was never the window in use here, so it closes by itself,
            // as it does when the user went on to another program while the prompt was open.
            second.Dispose();
            Assert.True(tray.IsPopupOpen);
            PlatformWait.Until(() => !tray.IsPopupOpen, "the panel to close after the prompt");
        }
        finally
        {
            other.Close();
        }
    });

    [Fact]
    public void ARightClickOpensTheMenu() => StaTest.Run(() =>
    {
        using var tray = NewTray();
        tray.PopupContent = Content();
        var opening = 0;
        var menu = new ContextMenu();
        tray.ContextMenuOpening += (_, _) =>
        {
            opening++;
            // Filled when it is asked for, as an app does that shows the current state in its menu.
            if (opening == 2) _ = menu.Items.Add(new MenuItem { Header = "Quit Vault" });
        };
        // No menu, then an empty menu: nothing opens.
        _ = Send(tray, AppNative.WmContextMenu, new PixelPoint(-20000, -20000));
        tray.ContextMenu = menu;
        Assert.Equal(1, opening);
        Assert.False(menu.IsOpen);

        tray.ShowPopup(null, activate: false);
        _ = Send(tray, AppNative.WmContextMenu, new PixelPoint(-20000, -20000));
        Assert.Equal(2, opening);
        Assert.True(menu.IsOpen);
        // The menu takes the panel's place.
        Assert.False(tray.IsPopupOpen);

        // Opening the panel closes the menu.
        tray.ShowPopup(null, activate: false);
        Assert.False(menu.IsOpen);
        Assert.True(tray.IsPopupOpen);

        // A right-click, and a second one while the menu is open: the menu is open after both, also once
        // WPF has reported the closing in between.
        _ = Send(tray, AppNative.WmContextMenu, new PixelPoint(-20000, -20000));
        _ = Send(tray, AppNative.WmContextMenu, new PixelPoint(-20010, -20010));
        Assert.True(menu.IsOpen);
        StaTest.Flush();
        Assert.True(menu.IsOpen);
        Assert.NotNull(menu.PlacementTarget);

        menu.IsOpen = false;
        PlatformWait.Until(() => menu.PlacementTarget is null, "the closed menu to be let go");

        _ = Send(tray, AppNative.WmContextMenu, new PixelPoint(-20000, -20000));
        Assert.True(menu.IsOpen);
        tray.Dispose();
        Assert.False(menu.IsOpen);
    });

    [Fact]
    public void AHelperWindowNeverBecomesTheMainWindow() => StaTest.Run(() =>
    {
        var application = Application.Current;
        var before = application.MainWindow;
        application.MainWindow = null;
        try
        {
            using var tray = NewTray();
            var panel = new OverlayPanel();
            Assert.Null(application.MainWindow);
            panel.Close();
        }
        finally
        {
            application.MainWindow = before;
        }
    });

    [Fact]
    public void OwnedWindowsAreRecognisedThroughSeveralOwners() => StaTest.Run(() =>
    {
        var owner = PlatformTestWindow.Show(width: 100, height: 100);
        var child = new Window { Owner = owner, Width = 50, Height = 50, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -30000, Top = -30000 };
        var grandchild = new Window { Width = 50, Height = 50, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -30000, Top = -30000 };
        var stranger = PlatformTestWindow.Show(width: 100, height: 100);
        try
        {
            child.Show();
            grandchild.Owner = child;
            grandchild.Show();
            var ownerHandle = PlatformTestWindow.HandleOf(owner);
            Assert.True(TrayWindows.IsOwnedBy(PlatformTestWindow.HandleOf(child), ownerHandle));
            Assert.True(TrayWindows.IsOwnedBy(PlatformTestWindow.HandleOf(grandchild), ownerHandle));
            Assert.False(TrayWindows.IsOwnedBy(PlatformTestWindow.HandleOf(stranger), ownerHandle));
            Assert.False(TrayWindows.IsOwnedBy(ownerHandle, ownerHandle));
            Assert.False(TrayWindows.IsOwnedBy(0, ownerHandle));
            Assert.False(TrayWindows.IsOwnedBy(ownerHandle, 0));
        }
        finally
        {
            grandchild.Close();
            child.Close();
            stranger.Close();
            owner.Close();
        }
    });
}

[Collection(WpfCollection.Name)]
public sealed class PlatformWindowTrackingTests
{
    private const int ShowMinimizedNoActivate = 7;
    private const int ShowNoActivate = 4;

    [Fact]
    public void AWindowIsDescribedAsWindowsSeesIt() => StaTest.Run(() =>
    {
        var window = PlatformTestWindow.Show(width: 400, height: 300);
        var front = PlatformTestWindow.Show(width: 400, height: 300);
        nint handle;
        try
        {
            front.Topmost = true;
            handle = PlatformTestWindow.HandleOf(window);
            var described = ExternalWindows.Describe(handle);
            Assert.NotNull(described);
            Assert.Equal(handle, described.Handle);
            Assert.Equal(Environment.ProcessId, described.ProcessId);
            Assert.Equal((int)AppNative.GetCurrentThreadId(), described.ThreadId);
            Assert.Equal(ScreenUnits.BoundsOf(window), described.Bounds);
            Assert.Equal(ScreenUnits.ScaleOf(handle), described.Scale);
            Assert.True(described.IsVisible);
            Assert.False(described.IsMinimized);
            Assert.False(described.IsCloaked);
            Assert.True(described.IsEnabled);
            Assert.False(described.IsTopmost);
            Assert.True(described.IsToolWindow);
            Assert.True(described.IsNonActivating);
            Assert.StartsWith("HwndWrapper", described.ClassName, StringComparison.Ordinal);
            Assert.False(described.IsDialog);
            Assert.True(described.IsOnScreen);
            Assert.False(described.IsNormalLevel);

            var frontHandle = PlatformTestWindow.HandleOf(front);
            Assert.True(ExternalWindows.Describe(frontHandle)!.IsTopmost);
            var all = ExternalWindows.TopLevel(Environment.ProcessId).Select(each => each.Handle).ToList();
            Assert.Contains(handle, all);
            Assert.Contains(frontHandle, all);
            // Front to back: an always-on-top window comes before an ordinary one.
            Assert.True(all.IndexOf(frontHandle) < all.IndexOf(handle));
            Assert.All(ExternalWindows.TopLevel(Environment.ProcessId), each => Assert.Equal(Environment.ProcessId, each.ProcessId));

            _ = PlatformTestNative.EnableWindow(handle, false);
            Assert.False(ExternalWindows.Describe(handle)!.IsEnabled);
            _ = PlatformTestNative.EnableWindow(handle, true);
        }
        finally
        {
            front.Close();
            window.Close();
        }
        Assert.Null(ExternalWindows.Describe(handle));
        Assert.Null(ExternalWindows.Describe(0));
        Assert.Empty(ExternalWindows.TopLevel(-1));
        Assert.Null(ExternalWindows.HostWindow(-1));
        // The window in front, whichever it is at this moment, can be asked for without an error.
        var foreground = ExternalWindows.Foreground();
        Assert.True(foreground is null || foreground.Handle != 0);
        _ = ExternalWindows.ForegroundProcessId();
        _ = ExternalWindows.IsThisAppInForeground();
    });

    [Fact]
    public void EveryChangeOfAWindowIsReportedOnceAndNothingIsLeftHooked() => StaTest.Run(() =>
    {
        var hooks = WinEventHook.LiveCountOnThisThread;
        var window = PlatformTestWindow.Show(width: 400, height: 300);
        var bystander = PlatformTestWindow.Show(width: 200, height: 200);
        var handle = PlatformTestWindow.HandleOf(window);
        var tracker = new WindowTracker(handle);
        var changes = 0;
        var destroyed = 0;
        tracker.Changed += (_, _) => changes++;
        tracker.Destroyed += (_, _) => destroyed++;
        try
        {
            Assert.Equal(handle, tracker.Window);
            Assert.True(WinEventHook.LiveCountOnThisThread > hooks);
            var start = tracker.State;
            Assert.Equal(ScreenUnits.BoundsOf(window), start.Bounds);
            Assert.True(start.IsVisible && start.IsEnabled && start.IsOnScreen);
            Assert.False(start.IsMinimized || start.IsCloaked || start.IsDestroyed || start.IsForeground);

            // Another window of the same thread moving is none of the tracker's business.
            Assert.True(ScreenUnits.Move(bystander, new PixelPoint(-25000, -25000)));

            Assert.True(ScreenUnits.Move(window, new PixelPoint(-22000, -21000)));
            PlatformWait.Until(() => tracker.State.Bounds.Left == -22000, "the move to be reported");
            Assert.Equal(new PixelRect(-22000, -21000, start.Bounds.Width, start.Bounds.Height), tracker.State.Bounds);
            Assert.Equal(1, changes);

            window.Width = 500;
            PlatformWait.Until(() => tracker.State.Bounds == ScreenUnits.BoundsOf(window) && tracker.State.Bounds.Width != start.Bounds.Width, "the new size to be reported");
            Assert.True(changes >= 2);

            var seen = changes;
            window.Hide();
            PlatformWait.Until(() => !tracker.State.IsVisible, "hiding to be reported");
            Assert.False(tracker.State.IsOnScreen);
            Assert.True(changes > seen);

            seen = changes;
            window.Show();
            PlatformWait.Until(() => tracker.State.IsVisible, "showing to be reported");
            Assert.True(changes > seen);

            _ = AppNative.ShowWindow(handle, ShowMinimizedNoActivate);
            PlatformWait.Until(() => tracker.State.IsMinimized, "minimising to be reported");
            Assert.False(tracker.State.IsOnScreen);
            _ = AppNative.ShowWindow(handle, ShowNoActivate);
            PlatformWait.Until(() => !tracker.State.IsMinimized && tracker.State.Bounds.Left == -22000, "restoring to be reported");
            Assert.True(tracker.State.IsOnScreen);

            // A dialog of the window disables it.
            _ = PlatformTestNative.EnableWindow(handle, false);
            PlatformWait.Until(() => !tracker.State.IsEnabled, "disabling to be reported");
            _ = PlatformTestNative.EnableWindow(handle, true);
            PlatformWait.Until(() => tracker.State.IsEnabled, "enabling to be reported");

            // Nothing changed: asking again reports nothing.
            var before = changes;
            tracker.Refresh();
            Assert.Equal(before, changes);
            Assert.Equal(0, destroyed);

            window.Close();
            PlatformWait.Until(() => destroyed > 0, "the end of the window to be reported");
            Assert.Equal(1, destroyed);
            Assert.True(tracker.State.IsDestroyed);
            Assert.False(tracker.State.IsVisible);
            Assert.False(tracker.State.IsOnScreen);
            // Its hooks are gone already.
            Assert.Equal(hooks, WinEventHook.LiveCountOnThisThread);
            var after = changes;
            tracker.Refresh();
            Assert.Equal(after, changes);
        }
        finally
        {
            tracker.Dispose();
            tracker.Dispose();
            bystander.Close();
            window.Close(); // Closing a closed window does nothing.
        }
        Assert.Equal(hooks, WinEventHook.LiveCountOnThisThread);
    });

    [Fact]
    public void DisposingATrackerOrWatcherRemovesItsHooks() => StaTest.Run(() =>
    {
        var hooks = WinEventHook.LiveCountOnThisThread;
        var window = PlatformTestWindow.Show(width: 200, height: 200);
        try
        {
            var tracker = new WindowTracker(PlatformTestWindow.HandleOf(window));
            var changes = 0;
            tracker.Changed += (_, _) => changes++;
            Assert.Equal(hooks + 6, WinEventHook.LiveCountOnThisThread);
            tracker.Dispose();
            Assert.Equal(hooks, WinEventHook.LiveCountOnThisThread);
            // Disposed: silent, whatever happens to the window.
            Assert.True(ScreenUnits.Move(window, new PixelPoint(-26000, -26000)));
            tracker.Refresh();
            StaTest.Flush();
            Assert.Equal(0, changes);

            using (new ForegroundWatcher())
            {
                Assert.Equal(hooks + 1, WinEventHook.LiveCountOnThisThread);
            }
            Assert.Equal(hooks, WinEventHook.LiveCountOnThisThread);

            // Not a window at all: destroyed from the start, nothing hooked.
            using var none = new WindowTracker(0x7FFF0001);
            Assert.True(none.State.IsDestroyed);
            Assert.Equal(hooks, WinEventHook.LiveCountOnThisThread);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void AnOverlayPanelIsPlacedInPixelsAndNeverTakesTheKeyboard() => StaTest.Run(() =>
    {
        var panel = new OverlayPanel { Content = new Border { Background = Brushes.Gray }, ShadowRoom = new Thickness(10, 4, 10, 16) };
        try
        {
            Assert.Null(panel.PanelBounds);
            Assert.Throws<ArgumentException>(() => panel.ShowAt(new PixelRect(0, 0, 0, 10)));

            var place = new PixelRect(-20000, -20000, 300, 200);
            panel.ShowAt(place);
            var handle = PlatformTestWindow.HandleOf(panel);
            var scale = Displays.ForRect(place).Scale;
            int Room(double units) => ScreenUnits.ToPixels(units, scale);

            Assert.True(panel.IsVisible);
            Assert.Equal(place, panel.PanelBounds);
            Assert.Equal(new PixelRect(place.Left - Room(10), place.Top - Room(4), place.Width + Room(10) + Room(10), place.Height + Room(4) + Room(16)), ScreenUnits.BoundsOf(panel));
            var style = PlatformTestNative.GetWindowLongPtrW(handle, PlatformTestNative.GwlExStyle).ToInt64();
            Assert.NotEqual(0, style & PlatformTestNative.WsExNoActivate);
            Assert.NotEqual(0, style & PlatformTestNative.WsExToolWindow);
            Assert.NotEqual(0, style & PlatformTestNative.WsExTopmost);
            // Clicks reach the panel (the Swift panel does not pass them through either).
            Assert.Equal(0, style & PlatformTestNative.WsExTransparent);
            Assert.Equal(0, style & PlatformTestNative.WsExAppWindow);
            Assert.False(panel.IsActive);
            Assert.NotEqual(handle, PlatformTestNative.GetForegroundWindow());
            // A click does not make it the active window.
            Assert.Equal((nint)AppNative.MaNoActivate, PlatformTestNative.SendMessageW(handle, AppNative.WmMouseActivate, handle, 0));

            // The host moved and became smaller.
            var moved = new PixelRect(-21000, -19500, 240, 160);
            panel.ShowAt(moved);
            Assert.Equal(moved, panel.PanelBounds);
            Assert.Equal(moved.Left - Room(10), ScreenUnits.BoundsOf(panel)!.Value.Left);
            Assert.Equal(moved.Width + 2 * Room(10), ScreenUnits.BoundsOf(panel)!.Value.Width);
            panel.ShowAt(moved);

            panel.HidePanel();
            Assert.False(panel.IsVisible);
            Assert.Null(panel.PanelBounds);
            panel.HidePanel();

            panel.ShowAt(place);
            Assert.True(panel.IsVisible);
            Assert.Equal(place.Left - Room(10), ScreenUnits.BoundsOf(panel)!.Value.Left);
            Assert.NotEqual(handle, PlatformTestNative.GetForegroundWindow());
        }
        finally
        {
            panel.Close();
        }
    });
}
