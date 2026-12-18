using System.Globalization;
using System.IO;
using System.Resources;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Vault.App.Platform;

/// <summary>
/// Vault's icon in the notification area of the taskbar: the counterpart of
/// <c>MenuBarExtra("Vault", systemImage: "lock.shield") { PopoverView() }.menuBarExtraStyle(.window)</c>.
/// A left click (or Enter on the icon) opens <see cref="PopupContent"/> in a panel next to the icon; a
/// second click, Escape, or using any other window closes it. A right click opens <see cref="ContextMenu"/>.
/// </summary>
/// <remarks>
/// Create it on the user-interface thread and dispose it on exit. The icon is put back when File Explorer
/// restarts, follows the light or dark taskbar while the app runs, and is taken away when the process
/// ends normally or through an unhandled exception. (When the process is killed, Windows removes the
/// icon itself as soon as the pointer passes over it.)
/// </remarks>
public sealed unsafe class TrayIcon : IDisposable
{
    private const uint IconId = 1;
    private const int CallbackMessage = AppNative.WmApp + 1;
    private const int SmallIconMetric = 49; // SM_CXSMICON
    private const string ThemeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static readonly uint taskbarCreated = AppNative.RegisterWindowMessageW("TaskbarCreated");
    private static readonly ResourceManager resources = new(typeof(TrayIcon).Assembly.GetName().Name + ".g", typeof(TrayIcon).Assembly);

    private readonly HiddenWindow window;
    private readonly nint windowHandle;
    private readonly Func<int?> systemUsesLightTheme;
    private readonly TrayPopupWindow popup;
    private TrayMenuAnchor? menuAnchor;
    private System.Drawing.Icon? icon;
    private string iconFile = "";
    private int iconSize;
    private string toolTip;
    private DispatcherTimer? retry;
    private int retriesLeft;
    private bool added;
    private bool suppressSelect;
    private bool disposed;

    /// <summary>Shows the icon with <paramref name="toolTip"/> ("Vault") as the text under the pointer.</summary>
    public TrayIcon(string toolTip) : this(toolTip, ReadSystemUsesLightTheme) { }

    internal TrayIcon(string toolTip, Func<int?> systemUsesLightTheme)
    {
        ArgumentNullException.ThrowIfNull(toolTip);
        this.toolTip = toolTip;
        this.systemUsesLightTheme = systemUsesLightTheme;
        window = new HiddenWindow("Vault tray icon", OnMessage);
        windowHandle = window.Handle;
        popup = new TrayPopupWindow();
        popup.Dismissed += (_, _) => PopupClosed?.Invoke(this, EventArgs.Empty);
        AppDomain.CurrentDomain.ProcessExit += OnProcessEnding;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        _ = LoadIcon();
        AddOrRetry();
    }

    /// <summary>The text Windows shows when the pointer rests on the icon (at most 127 characters).</summary>
    public string ToolTip
    {
        get => toolTip;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            toolTip = value;
            if (added) _ = Notify(AppNative.NimModify);
        }
    }

    /// <summary>
    /// What the panel shows (<c>PopoverView()</c>). The same element is kept between openings, as SwiftUI keeps
    /// the view; use <see cref="PopupOpened"/> to refresh it. It may not contain a web view or other
    /// child-window control: the panel is a transparent window.
    /// </summary>
    public UIElement? PopupContent { get; set; }

    /// <summary>The menu for a right click (or the menu key) on the icon; null for none. Windows convention; the Mac app has no such menu.</summary>
    public ContextMenu? ContextMenu { get; set; }

    /// <summary>True once Windows accepted the icon. False for a moment at sign-in, before the taskbar exists; the icon is then added as soon as it does.</summary>
    public bool IsVisible => added;

    public bool IsPopupOpen => popup.IsVisible;

    /// <summary>The window that hosts <see cref="PopupContent"/> while it is open: the owner for prompts, alerts and sheets started from the panel.</summary>
    public Window PopupWindow => popup;

    /// <summary>The icon was clicked with the left button or chosen with the keyboard. Raised before the panel opens.</summary>
    public event EventHandler? Clicked;

    /// <summary>The panel is on the screen and has the keyboard (<c>onAppear</c> of the popover).</summary>
    public event EventHandler? PopupOpened;

    /// <summary>The panel was closed, for whatever reason.</summary>
    public event EventHandler? PopupClosed;

    /// <summary>Raised just before <see cref="ContextMenu"/> opens, to bring its items up to date.</summary>
    public event EventHandler? ContextMenuOpening;

    /// <summary>Where the icon is, in screen pixels; null while Windows does not show it (not added yet, or the taskbar is gone).</summary>
    public PixelRect? Bounds
    {
        get
        {
            if (!added || disposed) return null;
            var identifier = new AppNative.NotifyIconIdentifier
            {
                Size = (uint)sizeof(AppNative.NotifyIconIdentifier),
                Window = windowHandle,
                Id = IconId,
            };
            return AppNative.Shell_NotifyIconGetRect(&identifier, out var rect) == 0 ? PixelRect.From(rect) : null;
        }
    }

    /// <summary>Opens the panel next to the icon and gives it the keyboard. Does nothing without <see cref="PopupContent"/> or when it is open.</summary>
    public void ShowPopup() => ShowPopup(null, activate: true);

    /// <summary>Closes the panel. Focus goes wherever Windows puts it; nothing is brought to the front.</summary>
    public void ClosePopup() => popup.Dismiss();

    public void TogglePopup()
    {
        if (popup.IsVisible) popup.Dismiss();
        else ShowPopup();
    }

    /// <param name="point">Where the click was, used when Windows does not tell where the icon is.</param>
    /// <param name="activate">False only in tests, which must not take the keyboard away from the person at the PC.</param>
    internal void ShowPopup(PixelPoint? point, bool activate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (PopupContent is not { } content || popup.IsVisible) return;
        menuAnchor?.CloseMenu();
        popup.Open(content, AnchorFor(point), activate);
        PopupOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Opens <see cref="ContextMenu"/> at the point (or at the icon).</summary>
    internal void ShowContextMenu(PixelPoint? point, bool activate = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ContextMenuOpening?.Invoke(this, EventArgs.Empty);
        if (ContextMenu is not { } menu || menu.Items.Count == 0) return;
        popup.Dismiss();
        var anchor = AnchorFor(point);
        var at = point ?? new PixelPoint(anchor.Left + anchor.Width / 2, anchor.Top + anchor.Height / 2);
        (menuAnchor ??= new TrayMenuAnchor()).Open(menu, at, activate);
    }

    /// <summary>
    /// How long after the panel closed a press on the icon still counts as the click that closed it.
    /// Tests set it instead of waiting.
    /// </summary>
    internal long ReopenGuardMilliseconds { get; set; } = 300;

    /// <summary>False only in tests: what a click on the icon opens then does not take the keyboard from the person at the PC.</summary>
    internal bool ActivatesWindows { get; set; } = true;

    /// <summary>The window that receives the icon's messages, for tests that send them.</summary>
    internal nint MessageWindow => windowHandle;

    internal string IconFile => iconFile;

    internal static uint TaskbarCreatedMessage => taskbarCreated;

    /// <summary>The value of <c>lParam</c> Windows sends for an event of this icon (version 4 layout).</summary>
    internal static nint CallbackLParam(int iconEvent) => (nint)(((long)IconId << 16) | (uint)(iconEvent & 0xFFFF));

    internal static int CallbackMessageNumber => CallbackMessage;

    /// <summary>The icon's rectangle, or failing that the click point, the pointer, or the corner of the primary work area.</summary>
    private PixelRect AnchorFor(PixelPoint? point)
    {
        if (Bounds is { IsEmpty: false } bounds) return bounds;
        if (point is { } clicked) return new PixelRect(clicked.X, clicked.Y, 1, 1);
        var work = Displays.Primary().WorkArea;
        return new PixelRect(work.Right - 1, work.Bottom - 1, 1, 1);
    }

    private nint OnMessage(int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == CallbackMessage)
        {
            handled = true;
            var point = new PixelPoint(AppNative.LowWord(wParam), AppNative.HighWord(wParam));
            OnIconEvent((int)(lParam.ToInt64() & 0xFFFF), point);
            return 0;
        }
        if (taskbarCreated != 0 && (uint)message == taskbarCreated)
        {
            // File Explorer restarted (or the main display's scaling changed): its taskbar is new and empty.
            added = false;
            LoadIcon()?.Dispose();
            AddOrRetry();
        }
        else if (message == AppNative.WmSettingChange)
        {
            if (lParam != 0 && string.Equals(Marshal.PtrToStringUni(lParam), "ImmersiveColorSet", StringComparison.Ordinal)) RefreshIcon();
        }
        else if (message is AppNative.WmDpiChanged or AppNative.WmDisplayChange)
        {
            RefreshIcon();
        }
        return 0;
    }

    private void OnIconEvent(int iconEvent, PixelPoint point)
    {
        switch (iconEvent)
        {
            case AppNative.WmLButtonDown:
                // Pressing the icon takes the foreground away from the panel, which closes it. The release
                // that follows must then not open it again: a click on the icon toggles.
                suppressSelect = popup.IsVisible || Environment.TickCount64 - popup.DismissedAt <= ReopenGuardMilliseconds;
                popup.Dismiss();
                break;
            case AppNative.NinSelect:
                if (suppressSelect)
                {
                    suppressSelect = false;
                    break;
                }
                Clicked?.Invoke(this, EventArgs.Empty);
                if (popup.IsVisible) popup.Dismiss();
                else ShowPopup(point, ActivatesWindows);
                break;
            case AppNative.NinKeySelect:
                // Windows sends this twice for Enter; opening twice is the same as opening once.
                if (popup.IsVisible) break;
                Clicked?.Invoke(this, EventArgs.Empty);
                ShowPopup(null, ActivatesWindows);
                break;
            case AppNative.WmContextMenu:
                ShowContextMenu(point, ActivatesWindows);
                break;
            default:
                break;
        }
    }

    /// <summary>Loads the icon for the current taskbar theme and scaling. Returns the icon it replaced, to dispose once Windows no longer shows it; null when nothing changed.</summary>
    private System.Drawing.Icon? LoadIcon()
    {
        var file = TrayPlacement.IconFileFor(systemUsesLightTheme());
        var dpi = AppNative.GetDpiForWindow(windowHandle);
        var size = AppNative.GetSystemMetricsForDpi(SmallIconMetric, dpi == 0 ? 96 : dpi);
        if (size <= 0) size = 16;
        if (icon is not null && string.Equals(file, iconFile, StringComparison.Ordinal) && size == iconSize) return null;
        using var stream = resources.GetStream("assets/" + file.ToLowerInvariant(), CultureInfo.InvariantCulture)
            ?? throw new FileNotFoundException("The tray icon is not built into the program.", file);
        var previous = icon;
        icon = new System.Drawing.Icon(stream, new System.Drawing.Size(size, size));
        iconFile = file;
        iconSize = size;
        return previous;
    }

    private void RefreshIcon()
    {
        if (disposed) return;
        var previous = LoadIcon();
        if (previous is null) return;
        if (added) _ = Notify(AppNative.NimModify);
        previous.Dispose();
    }

    private void AddOrRetry()
    {
        if (disposed || added) return;
        // After a time-out Windows may have taken the icon although it said no: update first, then add.
        added = Notify(AppNative.NimModify) || Notify(AppNative.NimAdd);
        if (added)
        {
            _ = Notify(AppNative.NimSetVersion);
            retry?.Stop();
            retry = null;
            return;
        }
        // Right after sign-in the taskbar may not exist yet. "TaskbarCreated" announces it; the timer
        // covers a taskbar that exists but was too busy to answer.
        if (retry is not null) return;
        retriesLeft = 120;
        retry = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        retry.Tick += (_, _) =>
        {
            if (disposed || added || --retriesLeft <= 0)
            {
                retry?.Stop();
                retry = null;
                return;
            }
            AddOrRetry();
        };
        retry.Start();
    }

    private bool Notify(uint message)
    {
        var data = new AppNative.NotifyIconData
        {
            Size = (uint)sizeof(AppNative.NotifyIconData),
            Window = windowHandle,
            Id = IconId,
            Flags = AppNative.NifMessage | AppNative.NifIcon | AppNative.NifTip | AppNative.NifShowTip,
            CallbackMessage = CallbackMessage,
            Icon = icon?.Handle ?? 0,
            VersionOrTimeout = AppNative.NotifyIconVersion4,
        };
        toolTip.AsSpan(0, Math.Min(toolTip.Length, 127)).CopyTo(new Span<char>(data.Tip, 128));
        return AppNative.Shell_NotifyIconW(message, &data);
    }

    private void RemoveIcon()
    {
        // Callable from any thread: only the window handle and the number identify the icon.
        var data = new AppNative.NotifyIconData
        {
            Size = (uint)sizeof(AppNative.NotifyIconData),
            Window = windowHandle,
            Id = IconId,
        };
        _ = AppNative.Shell_NotifyIconW(AppNative.NimDelete, &data);
    }

    private void OnProcessEnding(object? sender, EventArgs e) => RemoveIcon();

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) => RemoveIcon();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessEnding;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        retry?.Stop();
        retry = null;
        RemoveIcon();
        added = false;
        menuAnchor?.Destroy();
        menuAnchor = null;
        popup.Destroy();
        window.Dispose();
        icon?.Dispose();
        icon = null;
    }

    private static int? ReadSystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ThemeKey);
            return key?.GetValue("SystemUsesLightTheme") as int?;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null; // As if the value were absent: the default icon.
        }
    }
}
