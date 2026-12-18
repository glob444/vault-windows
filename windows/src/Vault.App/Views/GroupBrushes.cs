using System.Diagnostics.CodeAnalysis;
using System.Windows.Media;
using Vault.App.Design;

namespace Vault.App.Views;

/// <summary>
/// Swift's <c>Color(hex: group.colorHex)</c> as a brush. A view property that XAML binds to must return the same
/// object on every read while nothing changed (a new brush each time would redraw the tile on every refresh), so
/// the brushes are kept by hex string. UI thread only.
/// </summary>
internal static class GroupBrushes
{
    private static readonly Dictionary<string, SolidColorBrush> Brushes = new(StringComparer.Ordinal);

    /// <summary>The frozen brush of a group color (<see cref="ColorHex.Parse"/> rules). Null without a color (no group).</summary>
    [return: NotNullIfNotNull(nameof(hex))]
    public static Brush? For(string? hex)
    {
        if (hex is null) return null;
        if (Brushes.TryGetValue(hex, out var cached)) return cached;
        // Group colors are few; a color picker dragged for a long time must still not grow this without end.
        if (Brushes.Count > 256) Brushes.Clear();
        var brush = new SolidColorBrush(ColorHex.Parse(hex));
        brush.Freeze();
        Brushes[hex] = brush;
        return brush;
    }
}
