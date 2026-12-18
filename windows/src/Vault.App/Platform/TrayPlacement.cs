namespace Vault.App.Platform;

/// <summary>The screen edge the taskbar is docked to.</summary>
public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right,
}

/// <summary>
/// Where the tray popup goes: next to the tray icon, on the side away from the taskbar, inside the work
/// area. Pure arithmetic in screen pixels, so it is the same on every monitor and at every scaling.
/// </summary>
public static class TrayPlacement
{
    /// <summary>The gap between the popup and the taskbar, and the least distance to the other work-area edges, in WPF units.</summary>
    public const double Margin = 8;

    /// <summary>
    /// The edge of <paramref name="monitor"/> the taskbar occupies, judged from where the tray icon
    /// (<paramref name="anchor"/>) is: the strip between the monitor edge and the work area that holds the
    /// icon's centre. When the icon is in none (a taskbar that hides itself reserves no strip; an icon in the
    /// overflow panel floats above the taskbar), the widest strip is taken, and without any strip the edge
    /// nearest to the icon.
    /// </summary>
    public static TaskbarEdge EdgeOf(PixelRect monitor, PixelRect workArea, PixelRect anchor)
    {
        var x = anchor.Left + anchor.Width / 2;
        var y = anchor.Top + anchor.Height / 2;
        if (y >= workArea.Bottom && monitor.Bottom > workArea.Bottom) return TaskbarEdge.Bottom;
        if (y < workArea.Top && workArea.Top > monitor.Top) return TaskbarEdge.Top;
        if (x < workArea.Left && workArea.Left > monitor.Left) return TaskbarEdge.Left;
        if (x >= workArea.Right && monitor.Right > workArea.Right) return TaskbarEdge.Right;

        Span<(TaskbarEdge Edge, int Strip, int Distance)> edges =
        [
            (TaskbarEdge.Bottom, monitor.Bottom - workArea.Bottom, Math.Abs(monitor.Bottom - y)),
            (TaskbarEdge.Right, monitor.Right - workArea.Right, Math.Abs(monitor.Right - x)),
            (TaskbarEdge.Top, workArea.Top - monitor.Top, Math.Abs(y - monitor.Top)),
            (TaskbarEdge.Left, workArea.Left - monitor.Left, Math.Abs(x - monitor.Left)),
        ];
        var best = edges[0];
        foreach (var edge in edges[1..])
        {
            // A wider strip wins; with equal strips (normally all zero) the nearer edge.
            if (edge.Strip > best.Strip || (edge.Strip == best.Strip && edge.Distance < best.Distance)) best = edge;
        }
        return best.Edge;
    }

    /// <summary>
    /// The rectangle for a popup of <paramref name="popup"/> pixels: centred on the icon along the taskbar,
    /// <see cref="Margin"/> away from the taskbar (or from the icon, when that is further in), and never
    /// outside <paramref name="workArea"/>. A popup larger than the work area keeps its top-left corner inside.
    /// </summary>
    /// <param name="popup">The size of the visible panel, in pixels.</param>
    /// <param name="anchor">The tray icon, in screen pixels.</param>
    /// <param name="monitor">The monitor that shows the icon.</param>
    /// <param name="workArea">That monitor without the taskbar.</param>
    /// <param name="scale">That monitor's pixels per WPF unit.</param>
    public static PixelRect Place(PixelSize popup, PixelRect anchor, PixelRect monitor, PixelRect workArea, double scale)
    {
        var margin = ScreenUnits.ToPixels(Margin, scale);
        var centreX = anchor.Left + anchor.Width / 2;
        var centreY = anchor.Top + anchor.Height / 2;
        int x, y;
        switch (EdgeOf(monitor, workArea, anchor))
        {
            case TaskbarEdge.Top:
                x = Clamp(centreX - popup.Width / 2, workArea.Left + margin, workArea.Right - margin - popup.Width);
                y = Math.Max(workArea.Top, anchor.Bottom) + margin;
                break;
            case TaskbarEdge.Left:
                x = Math.Max(workArea.Left, anchor.Right) + margin;
                y = Clamp(centreY - popup.Height / 2, workArea.Top + margin, workArea.Bottom - margin - popup.Height);
                break;
            case TaskbarEdge.Right:
                x = Math.Min(workArea.Right, anchor.Left) - margin - popup.Width;
                y = Clamp(centreY - popup.Height / 2, workArea.Top + margin, workArea.Bottom - margin - popup.Height);
                break;
            default:
                x = Clamp(centreX - popup.Width / 2, workArea.Left + margin, workArea.Right - margin - popup.Width);
                y = Math.Min(workArea.Bottom, anchor.Top) - margin - popup.Height;
                break;
        }
        return new PixelRect(x, y, popup.Width, popup.Height).MovedInside(workArea);
    }

    /// <summary>
    /// Which icon file suits the taskbar: the value of <c>SystemUsesLightTheme</c> under
    /// <c>HKCU\...\Themes\Personalize</c> decides. 1 (light taskbar): the dark glyph; 0: the white glyph;
    /// absent: the default file, which is the white glyph.
    /// </summary>
    public static string IconFileFor(int? systemUsesLightTheme) => systemUsesLightTheme switch
    {
        null => "Tray.ico",
        0 => "TrayDark.ico",
        _ => "TrayLight.ico",
    };

    // When the range is empty (the popup is wider than the room) the lower bound wins.
    private static int Clamp(int value, int low, int high) => Math.Max(low, Math.Min(value, high));
}
