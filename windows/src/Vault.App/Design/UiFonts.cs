using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>Weights the Swift code uses with <c>Font.ui</c>; each maps to one bundled Inter file.</summary>
public enum UiWeight { Regular, Medium, Semibold, Bold }

/// <summary>
/// The app's fonts. Swift's <c>Font.ui(size, weight)</c> is Inter from Resources/Fonts at that size in
/// points; on Windows the same number is used in device-independent pixels (1 pt on a Mac at 1x is one
/// pixel, as one DIP is at 100%), so every layout keeps its proportions. Menlo becomes Cascadia Mono
/// (Consolas where it is missing).
/// </summary>
public static class UiFonts
{
    /// <summary>The folder of the bundled fonts, as a pack URI.</summary>
    public static readonly Uri FontsUri = new("pack://application:,,,/Vault;component/Fonts/", UriKind.Absolute);

    /// <summary>
    /// Inter, then Segoe UI for characters Inter lacks, Segoe UI Emoji for flags and emoji
    /// (the proxy exit country), Segoe UI Symbol for the rest.
    /// </summary>
    public static FontFamily Ui { get; } = new(FontsUri, "./#Inter, Segoe UI, Segoe UI Emoji, Segoe UI Symbol");

    /// <summary>Menlo on the Mac. Cascadia Mono ships with Windows 11; Consolas with every Windows.</summary>
    public static FontFamily Mono { get; } = new("Cascadia Mono, Consolas, Courier New");

    /// <summary>The default body size of every window (SwiftUI <c>.font(.ui(13))</c> on the window content).</summary>
    public const double BodySize = 13;

    /// <summary>The FontWeight for a Swift weight.</summary>
    public static FontWeight ToFontWeight(this UiWeight weight) => weight switch
    {
        UiWeight.Medium => FontWeights.Medium,
        UiWeight.Semibold => FontWeights.SemiBold,
        UiWeight.Bold => FontWeights.Bold,
        _ => FontWeights.Normal,
    };

    /// <summary>
    /// Sets the window defaults that keep text crisp at 100, 125, 150 and 200 % scaling: layout rounding
    /// (no half-pixel edges), Display text formatting for the small UI sizes (glyphs snapped to pixels,
    /// ClearType where Windows uses it) and Inter at 13.
    /// </summary>
    public static void ApplyWindowDefaults(FrameworkElement root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(root, TextRenderingMode.Auto);
        TextElement.SetFontFamily(root, Ui);
        TextElement.SetFontSize(root, BodySize);
    }

    // MARK: - Ui.Font

    /// <summary>
    /// Attached, inherited by everything inside: <c>ui:UiFonts.Font="12 Semibold"</c> is Swift's
    /// <c>.font(.ui(12, .semibold))</c> on any element or container. Syntax: an optional <c>mono</c>, the
    /// size, an optional weight (Regular, Medium, Semibold, Bold) and an optional <c>Tabular</c>
    /// (<c>.monospacedDigit()</c>), separated by spaces.
    /// </summary>
    public static readonly DependencyProperty FontProperty = DependencyProperty.RegisterAttached(
        "Font", typeof(string), typeof(UiFonts), new PropertyMetadata(null, OnFontChanged));

    public static string? GetFont(DependencyObject element) => (string?)element.GetValue(FontProperty);
    public static void SetFont(DependencyObject element, string? value) => element.SetValue(FontProperty, value);

    /// <summary>A parsed <see cref="FontProperty"/> value.</summary>
    public readonly record struct FontSpec(double Size, UiWeight Weight, bool Monospaced, bool TabularDigits);

    /// <summary>Parses the <see cref="FontProperty"/> syntax. Throws on anything else, so a typo fails at load.</summary>
    public static FontSpec ParseSpec(string spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        double? size = null;
        var weight = UiWeight.Regular;
        bool mono = false, tabular = false;
        foreach (var token in spec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(token, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && size is null)
                size = number;
            else if (token.Equals("mono", StringComparison.OrdinalIgnoreCase)) mono = true;
            else if (token.Equals("tabular", StringComparison.OrdinalIgnoreCase)) tabular = true;
            else if (!char.IsDigit(token[0]) && Enum.TryParse<UiWeight>(token, ignoreCase: true, out var parsed)) weight = parsed;
            else throw new FormatException($"Unknown font token '{token}' in '{spec}'.");
        }
        if (size is not double value || value <= 0) throw new FormatException($"Font '{spec}' has no size.");
        return new FontSpec(value, weight, mono, tabular);
    }

    private static void OnFontChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not string text)
        {
            d.ClearValue(TextElement.FontFamilyProperty);
            d.ClearValue(TextElement.FontSizeProperty);
            d.ClearValue(TextElement.FontWeightProperty);
            d.ClearValue(System.Windows.Documents.Typography.NumeralAlignmentProperty);
            return;
        }
        var spec = ParseSpec(text);
        d.SetValue(TextElement.FontFamilyProperty, spec.Monospaced ? Mono : Ui);
        d.SetValue(TextElement.FontSizeProperty, spec.Size);
        d.SetValue(TextElement.FontWeightProperty, spec.Weight.ToFontWeight());
        if (spec.TabularDigits) d.SetValue(System.Windows.Documents.Typography.NumeralAlignmentProperty, FontNumeralAlignment.Tabular);
        else d.ClearValue(System.Windows.Documents.Typography.NumeralAlignmentProperty);
        // Large text looks better with ideal glyph shapes; the UI sizes stay pixel-snapped.
        if (spec.Size >= 18) TextOptions.SetTextFormattingMode(d, TextFormattingMode.Ideal);
        else d.ClearValue(TextOptions.TextFormattingModeProperty);
    }

    /// <summary>Swift <c>String(name.prefix(1)).uppercased()</c>: the first character (grapheme), upper-cased without a locale.</summary>
    public static string FirstLetterUppercased(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var first = StringInfo.GetNextTextElement(text);
        return first.ToUpperInvariant();
    }
}
