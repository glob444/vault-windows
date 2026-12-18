using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Vault.App.Platform;

/// <summary>
/// A top-level window of any program, as Windows describes it at one moment: what
/// <c>CGWindowListCopyWindowInfo</c> gives the Swift app. Only geometry and state are read; never the
/// title, the content or anything inside the window.
/// </summary>
/// <param name="Handle">The window handle.</param>
/// <param name="ProcessId">The process that owns the window (<c>kCGWindowOwnerPID</c>).</param>
/// <param name="ThreadId">The thread that owns the window.</param>
/// <param name="Bounds">The visible frame in screen pixels, without the invisible resize border (<c>kCGWindowBounds</c>).</param>
/// <param name="Scale">Pixels per WPF unit for this window.</param>
/// <param name="IsVisible">Shown (not hidden). A minimised window still counts as visible.</param>
/// <param name="IsMinimized">Minimised to the taskbar.</param>
/// <param name="IsCloaked">Hidden by Windows itself: on another virtual desktop, or a suspended app.</param>
/// <param name="IsEnabled">Takes input. A window is disabled while a dialog of its own (file, print, alert) is open in front of it.</param>
/// <param name="IsTopmost">Always above normal windows.</param>
/// <param name="IsToolWindow">A tool window: tooltip, palette, menu; not on the taskbar.</param>
/// <param name="IsNonActivating">Never becomes the active window (menus, tooltips, overlays).</param>
/// <param name="ClassName">The window class.</param>
/// <param name="Owner">The window that owns this one (a dialog's parent window), or 0.</param>
public sealed record ExternalWindow(nint Handle, int ProcessId, int ThreadId, PixelRect Bounds, double Scale, bool IsVisible, bool IsMinimized,
    bool IsCloaked, bool IsEnabled, bool IsTopmost, bool IsToolWindow, bool IsNonActivating, string ClassName, nint Owner)
{
    /// <summary>Really on the screen (<c>.optionOnScreenOnly</c>).</summary>
    public bool IsOnScreen => IsVisible && !IsMinimized && !IsCloaked;

    /// <summary>An ordinary window at the normal level (<c>kCGWindowLayer == 0</c>): not a menu, tooltip, palette or always-on-top window.</summary>
    public bool IsNormalLevel => !IsTopmost && !IsToolWindow && !IsNonActivating;

    /// <summary>A standard Windows dialog box: the file open and save dialogs, message boxes, print dialogs.</summary>
    public bool IsDialog => string.Equals(ClassName, "#32770", StringComparison.Ordinal);
}

/// <summary>
/// Finding windows of other programs: the counterpart of <c>NSWorkspace.shared.frontmostApplication</c> and
/// the <c>CGWindowList</c> calls in BrowserReceiptOverlay.swift. All calls are quick, read-only and may run
/// on any thread.
/// </summary>
public static unsafe class ExternalWindows
{
    /// <summary>The least width a host window must have, in WPF units (360 points in Swift).</summary>
    public const double MinimumHostWidth = 360;

    /// <summary>The least height a host window must have, in WPF units (240 points in Swift).</summary>
    public const double MinimumHostHeight = 240;

    /// <summary>The window the user is working in, or null when none is (the desktop is locked, or between two windows).</summary>
    public static ExternalWindow? Foreground() => Describe(AppNative.GetForegroundWindow());

    /// <summary><c>NSWorkspace.shared.frontmostApplication?.processIdentifier</c>: the process whose window is in front.</summary>
    public static int? ForegroundProcessId()
    {
        var window = AppNative.GetForegroundWindow();
        return window != 0 && AppNative.GetWindowThreadProcessId(window, out var processId) != 0 && processId != 0 ? (int)processId : null;
    }

    /// <summary>True when the window in front belongs to this process.</summary>
    public static bool IsThisAppInForeground() => ForegroundProcessId() == Environment.ProcessId;

    /// <summary>The state of one window now; null when the handle is not a window (any more).</summary>
    public static ExternalWindow? Describe(nint handle)
    {
        if (handle == 0 || !AppNative.IsWindow(handle)) return null;
        var threadId = AppNative.GetWindowThreadProcessId(handle, out var processId);
        if (threadId == 0) return null;
        AppNative.Rect rect;
        if (AppNative.DwmGetWindowAttribute(handle, AppNative.DwmwaExtendedFrameBounds, &rect, sizeof(AppNative.Rect)) != 0
            && !AppNative.GetWindowRect(handle, out rect)) return null;
        var cloaked = 0;
        if (AppNative.DwmGetWindowAttribute(handle, AppNative.DwmwaCloaked, &cloaked, sizeof(int)) != 0) cloaked = 0;
        var style = AppNative.WindowStyle(handle);
        var extended = AppNative.WindowExStyle(handle);
        return new ExternalWindow(
            handle, (int)processId, (int)threadId, PixelRect.From(rect), ScreenUnits.ScaleOf(handle),
            IsVisible: AppNative.IsWindowVisible(handle),
            IsMinimized: AppNative.IsIconic(handle),
            IsCloaked: cloaked != 0,
            IsEnabled: (style & AppNative.WsDisabled) == 0,
            IsTopmost: (extended & AppNative.WsExTopmost) != 0,
            IsToolWindow: (extended & AppNative.WsExToolWindow) != 0,
            IsNonActivating: (extended & AppNative.WsExNoActivate) != 0,
            ClassName: ClassNameOf(handle),
            Owner: AppNative.GetWindow(handle, AppNative.GwOwner));
    }

    /// <summary>
    /// Every top-level window of the process, hidden ones included, the frontmost first (the order of
    /// <c>CGWindowListCopyWindowInfo</c>). Empty when the process has none or is gone.
    /// </summary>
    public static IReadOnlyList<ExternalWindow> TopLevel(int processId)
    {
        var handles = new List<nint>();
        var state = GCHandle.Alloc(new Collector(processId, handles));
        try
        {
            _ = AppNative.EnumWindows(&Collect, GCHandle.ToIntPtr(state));
        }
        finally
        {
            state.Free();
        }
        var windows = new List<ExternalWindow>(handles.Count);
        foreach (var handle in handles)
        {
            if (Describe(handle) is { } window && window.ProcessId == processId) windows.Add(window);
        }
        return windows;
    }

    /// <summary>
    /// <c>BrowserReceiptOverlay.browserFrame(pid:)</c>: the window of the process an overlay is pinned to, or
    /// null to hide the overlay.
    /// </summary>
    public static ExternalWindow? HostWindow(int processId) => HostWindow(TopLevel(processId));

    /// <summary>
    /// The rule of <c>hostWindow(windows:filePanels:)</c>, for windows listed front to back. The host is the
    /// frontmost window that is on the screen, at the normal level and at least
    /// <see cref="MinimumHostWidth"/> by <see cref="MinimumHostHeight"/> units large. There is none while that
    /// window is a dialog box or is disabled because a dialog of its own is open (the Mac detects the file
    /// dialog by its twin window; on Windows the dialog disables the window it belongs to): the overlay would
    /// cover the dialog's buttons.
    /// </summary>
    public static ExternalWindow? HostWindow(IReadOnlyList<ExternalWindow> frontToBack)
    {
        ArgumentNullException.ThrowIfNull(frontToBack);
        foreach (var window in frontToBack)
        {
            if (!window.IsOnScreen || !window.IsNormalLevel) continue;
            if (window.Bounds.Width < MinimumHostWidth * window.Scale || window.Bounds.Height < MinimumHostHeight * window.Scale) continue;
            return window.IsDialog || !window.IsEnabled ? null : window;
        }
        return null;
    }

    private static string ClassNameOf(nint handle)
    {
        var buffer = stackalloc char[256];
        var length = AppNative.GetClassNameW(handle, buffer, 256);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    private sealed record Collector(int ProcessId, List<nint> Handles);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Collect(nint window, nint parameter)
    {
        if (GCHandle.FromIntPtr(parameter).Target is Collector collector
            && AppNative.GetWindowThreadProcessId(window, out var processId) != 0 && processId == (uint)collector.ProcessId)
        {
            collector.Handles.Add(window);
        }
        return 1;
    }
}

/// <summary>
/// Where an overlay sits on its host window: <c>BrowserReceiptOverlay.placement(browser:visible:size:)</c>,
/// in screen pixels (y grows downwards, so "bottom" here is the larger y).
/// </summary>
public static class OverlayPlacement
{
    /// <summary>The distance from the host window's edges, in WPF units (12 points in Swift).</summary>
    public const double Margin = 12;

    /// <summary>
    /// The bottom-right corner of the part of <paramref name="host"/> that is inside
    /// <paramref name="workArea"/>, <see cref="Margin"/> in from both edges. The size shrinks to fit when the
    /// visible part is smaller. Null (hide the overlay) when that part is not more than two margins wide
    /// and high.
    /// </summary>
    /// <param name="host">The host window's frame.</param>
    /// <param name="workArea">The work area of the monitor that shows most of the host (<c>visibleFrame</c>).</param>
    /// <param name="size">The size the overlay would like, in pixels.</param>
    /// <param name="scale">That monitor's pixels per WPF unit.</param>
    public static PixelRect? BottomRight(PixelRect host, PixelRect workArea, PixelSize size, double scale)
    {
        var margin = ScreenUnits.ToPixels(Margin, scale);
        var area = host.Intersect(workArea);
        if (area.IsEmpty || area.Width <= 2 * margin || area.Height <= 2 * margin) return null;
        var width = Math.Min(size.Width, Math.Max(1, area.Width - 2 * margin));
        var height = Math.Min(size.Height, Math.Max(1, area.Height - 2 * margin));
        return new PixelRect(area.Right - width - margin, area.Bottom - margin - height, width, height);
    }
}
