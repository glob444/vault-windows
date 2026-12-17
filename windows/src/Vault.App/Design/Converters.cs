using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>
/// Value converters for bindings, used as <c>Converter={x:Static ui:Converters.Visible}</c>. Swift views
/// write these as inline expressions (<c>if flag { ... }</c>, <c>.opacity(x ? 1 : 0)</c>); a converter is the
/// WPF spelling when the view model does not expose the derived value itself.
/// </summary>
public static class Converters
{
    /// <summary>true → Visible, anything else → Collapsed (<c>if flag { view }</c>).</summary>
    public static IValueConverter Visible { get; } = new DelegateConverter(v => v is true ? Visibility.Visible : Visibility.Collapsed);

    /// <summary>true → Collapsed, anything else → Visible (<c>if !flag { view }</c>).</summary>
    public static IValueConverter Collapsed { get; } = new DelegateConverter(v => v is true ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>null or "" → Collapsed, anything else → Visible (<c>if let value { ... }</c>).</summary>
    public static IValueConverter VisibleIfPresent { get; } =
        new DelegateConverter(v => v is null || v is string { Length: 0 } ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>null or "" → Visible, anything else → Collapsed (placeholders and empty states).</summary>
    public static IValueConverter VisibleIfEmpty { get; } =
        new DelegateConverter(v => v is null || v is string { Length: 0 } ? Visibility.Visible : Visibility.Collapsed);

    /// <summary>Negates a bool, both ways (<c>.disabled(!flag)</c>).</summary>
    public static IValueConverter Not { get; } = new DelegateConverter(v => v is not true, v => v is not true);

    /// <summary>Count above zero → Visible.</summary>
    public static IValueConverter VisibleIfPositive { get; } =
        new DelegateConverter(v => v is int count && count > 0 ? Visibility.Visible : Visibility.Collapsed);

    /// <summary>A hex string (Swift <c>Color(hex:)</c>) to a frozen brush.</summary>
    public static IValueConverter HexBrush { get; } = new DelegateConverter(v =>
    {
        var brush = new SolidColorBrush(ColorHex.Parse(v as string));
        brush.Freeze();
        return brush;
    });

    /// <summary>A hex string to a Color and back (Swift <c>Color(hex:)</c> and <c>hexString</c>).</summary>
    public static IValueConverter HexColor { get; } = new DelegateConverter(
        v => ColorHex.Parse(v as string),
        v => v is Color color ? ColorHex.Format(color) : DependencyProperty.UnsetValue);

    /// <summary>
    /// Adds the parameter (a number, invariant culture) to every corner of a CornerRadius. Focus rings use
    /// it to stay concentric with the control they surround.
    /// </summary>
    public static IValueConverter InflateCornerRadius { get; } = new ParameterConverter((v, p) =>
    {
        var radius = v is CornerRadius r ? r : new CornerRadius(0);
        var amount = p switch
        {
            double d => d,
            string s => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture),
            _ => 0,
        };
        static double Grow(double value, double by) => value <= 0 ? 0 : value + by;
        return new CornerRadius(Grow(radius.TopLeft, amount), Grow(radius.TopRight, amount), Grow(radius.BottomRight, amount), Grow(radius.BottomLeft, amount));
    });

    /// <summary>Half the height of the element as a CornerRadius (SwiftUI <c>Capsule()</c>).</summary>
    public static IValueConverter Capsule { get; } = new DelegateConverter(v => v is double height ? new CornerRadius(Math.Max(0, height / 2)) : new CornerRadius(0));

    private sealed class DelegateConverter(Func<object?, object?> convert, Func<object?, object?>? convertBack = null) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            convertBack is null ? DependencyProperty.UnsetValue : convertBack(value);
    }

    private sealed class ParameterConverter(Func<object?, object?, object?> convert) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value, parameter);

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
    }
}
