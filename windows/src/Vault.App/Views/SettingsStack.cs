using System.Windows;
using System.Windows.Controls;

namespace Vault.App.Views;

/// <summary>
/// SwiftUI's <c>VStack(spacing:)</c> / <c>HStack(spacing:)</c> for the settings package (SettingsView,
/// ProxySettingsView, CargoSettingsPane, VaultRecoverySheet, Sheets): the spacing goes only between
/// children that are shown, as in SwiftUI, where an <c>if</c> that is false leaves no gap. A StackPanel
/// with margins would leave the margin of a collapsed child's neighbour, or need a margin per state.
/// Children are measured and placed as in a StackPanel (alignment of each child is honoured).
/// </summary>
internal sealed class SettingsStack : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(SettingsStack),
        new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(SettingsStack),
        new FrameworkPropertyMetadata(Orientation.Vertical, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>The gap between two shown children (SwiftUI's default stack spacing is 8).</summary>
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var vertical = Orientation == Orientation.Vertical;
        var childAvailable = vertical ? new Size(availableSize.Width, double.PositiveInfinity) : new Size(double.PositiveInfinity, availableSize.Height);
        double along = 0, across = 0;
        var shown = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child is null) continue;
            child.Measure(childAvailable);
            if (child.Visibility == Visibility.Collapsed) continue;
            if (shown++ > 0) along += Spacing;
            var size = child.DesiredSize;
            along += vertical ? size.Height : size.Width;
            across = Math.Max(across, vertical ? size.Width : size.Height);
        }
        return vertical ? new Size(across, along) : new Size(along, across);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var vertical = Orientation == Orientation.Vertical;
        double offset = 0;
        var shown = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child is null || child.Visibility == Visibility.Collapsed) continue;
            if (shown++ > 0) offset += Spacing;
            var size = child.DesiredSize;
            if (vertical)
            {
                child.Arrange(new Rect(0, offset, finalSize.Width, size.Height));
                offset += size.Height;
            }
            else
            {
                child.Arrange(new Rect(offset, 0, size.Width, finalSize.Height));
                offset += size.Width;
            }
        }
        return finalSize;
    }
}
