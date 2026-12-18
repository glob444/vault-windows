using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Vault.App.Platform;

/// <summary>A point of the desktop in screen pixels (x grows to the right, y grows downwards).</summary>
public readonly record struct PixelPoint(int X, int Y);

/// <summary>A size in screen pixels.</summary>
public readonly record struct PixelSize(int Width, int Height);

/// <summary>
/// A rectangle of the desktop in screen pixels. The desktop spans every monitor; the primary
/// monitor's top-left corner is (0, 0) and monitors to its left or above it have negative coordinates.
/// </summary>
public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    /// <summary>The first column to the right of the rectangle.</summary>
    public int Right => Left + Width;

    /// <summary>The first row below the rectangle.</summary>
    public int Bottom => Top + Height;

    public PixelSize Size => new(Width, Height);

    /// <summary>True when the rectangle covers no pixel.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>The number of pixels covered (0 for an empty rectangle).</summary>
    public long Area => IsEmpty ? 0 : (long)Width * Height;

    public static PixelRect FromEdges(int left, int top, int right, int bottom) => new(left, top, right - left, bottom - top);

    /// <summary>The part both rectangles cover; <c>default</c> (empty) when they do not overlap.</summary>
    public PixelRect Intersect(PixelRect other)
    {
        var left = Math.Max(Left, other.Left);
        var top = Math.Max(Top, other.Top);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? FromEdges(left, top, right, bottom) : default;
    }

    public bool Contains(PixelPoint point) => point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;

    /// <summary>
    /// The rectangle moved, without resizing, as little as needed to lie inside <paramref name="bounds"/>.
    /// When it is larger than the bounds its top-left corner is kept inside.
    /// </summary>
    public PixelRect MovedInside(PixelRect bounds)
    {
        var left = Math.Max(bounds.Left, Math.Min(Left, bounds.Right - Width));
        var top = Math.Max(bounds.Top, Math.Min(Top, bounds.Bottom - Height));
        return new PixelRect(left, top, Width, Height);
    }

    internal static PixelRect From(AppNative.Rect rect) => FromEdges(rect.Left, rect.Top, rect.Right, rect.Bottom);

    internal AppNative.Rect ToNative() => new() { Left = Left, Top = Top, Right = Right, Bottom = Bottom };
}

/// <summary>One monitor, as <c>NSScreen</c> describes one on macOS.</summary>
/// <param name="Handle">The monitor handle (<c>HMONITOR</c>); only valid until the display configuration changes.</param>
/// <param name="Bounds">The whole monitor (<c>NSScreen.frame</c>).</param>
/// <param name="WorkArea">The monitor without the taskbar and docked bars (<c>NSScreen.visibleFrame</c>).</param>
/// <param name="Scale">Screen pixels per WPF unit: 1.0 at 100 %, 1.5 at 150 % (<c>backingScaleFactor</c>).</param>
/// <param name="IsPrimary">True for the monitor that holds the origin (<c>NSScreen.screens.first</c>).</param>
public sealed record DisplayInfo(nint Handle, PixelRect Bounds, PixelRect WorkArea, double Scale, bool IsPrimary);

/// <summary>
/// The monitors of the desktop. Every call reads the current configuration, so nothing has to be
/// refreshed when a monitor is plugged in, the taskbar moves or the scaling changes.
/// </summary>
public static unsafe class Displays
{
    /// <summary>Every monitor, the primary one first (<c>NSScreen.screens</c>).</summary>
    public static IReadOnlyList<DisplayInfo> All()
    {
        var found = new List<DisplayInfo>();
        var handle = GCHandle.Alloc(found);
        try
        {
            _ = AppNative.EnumDisplayMonitors(0, 0, &Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        found.Sort((a, b) => b.IsPrimary.CompareTo(a.IsPrimary));
        return found;
    }

    /// <summary>The primary monitor (<c>NSScreen.screens.first</c>).</summary>
    public static DisplayInfo Primary() =>
        Describe(AppNative.MonitorFromPoint(default, AppNative.MonitorDefaultToPrimary))
        ?? new DisplayInfo(0, new PixelRect(0, 0, 1280, 720), new PixelRect(0, 0, 1280, 720), 1, true);

    /// <summary>The monitor that holds the point, or the nearest one.</summary>
    public static DisplayInfo ForPoint(PixelPoint point) =>
        Describe(AppNative.MonitorFromPoint(new AppNative.Point { X = point.X, Y = point.Y }, AppNative.MonitorDefaultToNearest)) ?? Primary();

    /// <summary>The monitor that shows most of the rectangle, or the nearest one when none shows it.</summary>
    public static DisplayInfo ForRect(PixelRect rect)
    {
        var native = rect.ToNative();
        return Describe(AppNative.MonitorFromRect(&native, AppNative.MonitorDefaultToNearest)) ?? Primary();
    }

    /// <summary>The monitor that shows most of the window (<c>NSWindow.screen</c>).</summary>
    public static DisplayInfo ForWindow(nint window) =>
        Describe(AppNative.MonitorFromWindow(window, AppNative.MonitorDefaultToNearest)) ?? Primary();

    /// <summary>The monitor that shows most of the WPF window; the primary monitor before the window has a handle.</summary>
    public static DisplayInfo ForWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var handle = new WindowInteropHelper(window).Handle;
        return handle == 0 ? Primary() : ForWindow(handle);
    }

    /// <summary>
    /// The monitor whose <see cref="DisplayInfo.Bounds"/> share the largest area with <paramref name="rect"/>
    /// (the Swift rule <c>NSScreen.screens.max(by: intersection area)</c>); null for an empty list.
    /// With equal areas the later monitor wins, as Swift's <c>max(by:)</c> does.
    /// </summary>
    public static DisplayInfo? LargestIntersection(IReadOnlyList<DisplayInfo> displays, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(displays);
        DisplayInfo? best = null;
        long bestArea = -1;
        foreach (var display in displays)
        {
            var area = display.Bounds.Intersect(rect).Area;
            if (area >= bestArea)
            {
                best = display;
                bestArea = area;
            }
        }
        return best;
    }

    private static DisplayInfo? Describe(nint monitor)
    {
        if (monitor == 0) return null;
        var info = new AppNative.MonitorInfo { Size = (uint)sizeof(AppNative.MonitorInfo) };
        if (!AppNative.GetMonitorInfoW(monitor, &info)) return null;
        var scale = AppNative.GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1.0;
        return new DisplayInfo(monitor, PixelRect.From(info.Monitor), PixelRect.From(info.Work), scale, (info.Flags & AppNative.MonitorInfoPrimary) != 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Collect(nint monitor, nint deviceContext, AppNative.Rect* rect, nint data)
    {
        if (GCHandle.FromIntPtr(data).Target is List<DisplayInfo> found && Describe(monitor) is { } display) found.Add(display);
        return 1;
    }
}

/// <summary>
/// Conversions between WPF units (1/96 inch, what <c>Width</c>, <c>Left</c> and layout use) and screen
/// pixels (what Windows reports for monitors and for windows of other programs).
/// </summary>
public static class ScreenUnits
{
    /// <summary>Screen pixels per WPF unit for the monitor the visual is shown on; 1.0 before it is shown.</summary>
    public static double ScaleOf(Visual visual)
    {
        ArgumentNullException.ThrowIfNull(visual);
        return VisualTreeHelper.GetDpi(visual).DpiScaleX;
    }

    /// <summary>Screen pixels per WPF unit for a window handle (of any program).</summary>
    public static double ScaleOf(nint window)
    {
        var dpi = window == 0 ? 0 : AppNative.GetDpiForWindow(window);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    /// <summary>WPF units to pixels, rounded to the nearest pixel (halves away from zero).</summary>
    public static int ToPixels(double units, double scale) => (int)Math.Round(units * scale, MidpointRounding.AwayFromZero);

    /// <summary>WPF units to pixels, rounded up: a size that must hold its content.</summary>
    public static int ToPixelsCeiling(double units, double scale) => (int)Math.Ceiling(units * scale - 1e-6);

    public static PixelSize ToPixels(Size units, double scale) => new(ToPixelsCeiling(units.Width, scale), ToPixelsCeiling(units.Height, scale));

    /// <summary>Pixels to WPF units.</summary>
    public static double ToUnits(int pixels, double scale) => pixels / scale;

    public static Size ToUnits(PixelSize pixels, double scale) => new(pixels.Width / scale, pixels.Height / scale);

    public static Rect ToUnits(PixelRect pixels, double scale) =>
        new(pixels.Left / scale, pixels.Top / scale, Math.Max(0, pixels.Width / scale), Math.Max(0, pixels.Height / scale));

    /// <summary>The window's outer rectangle in screen pixels, or null before it has a handle.</summary>
    public static PixelRect? BoundsOf(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && AppNative.GetWindowRect(handle, out var rect) ? PixelRect.From(rect) : null;
    }

    /// <summary>
    /// Moves the window so that its top-left corner is at the pixel position, without activating it or
    /// changing its size or place in the stacking order. False when the window has no handle yet.
    /// </summary>
    public static bool Move(Window window, PixelPoint topLeft)
    {
        ArgumentNullException.ThrowIfNull(window);
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && AppNative.SetWindowPos(handle, 0, topLeft.X, topLeft.Y, 0, 0,
            AppNative.SwpNoSize | AppNative.SwpNoZOrder | AppNative.SwpNoActivate | AppNative.SwpNoOwnerZOrder);
    }

    /// <summary>The mouse pointer's position in screen pixels (<c>NSEvent.mouseLocation</c>).</summary>
    public static PixelPoint CursorPosition() => AppNative.GetCursorPos(out var point) ? new PixelPoint(point.X, point.Y) : default;
}
