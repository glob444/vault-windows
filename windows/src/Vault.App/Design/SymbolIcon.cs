using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>
/// SwiftUI <c>Image(systemName:)</c>. <see cref="Symbol"/> is the SF Symbol name, exactly as in the Swift
/// source (<c>&lt;ui:SymbolIcon Symbol="lock.shield"/&gt;</c>). Like an SF Symbol it takes its size and weight
/// from the surrounding font (<c>.font(.system(size: 12, weight: .semibold))</c> becomes
/// <c>FontSize="12" FontWeight="SemiBold"</c> on it or any container) and its color from the text color
/// (<c>.foregroundStyle(...)</c> becomes <c>Foreground</c>). <see cref="Size"/> overrides the font size.
/// The icon occupies a square of 1.2 × the font size, which is how much room an SF Symbol takes beside
/// text of that size. Decorative unless it has an <c>AutomationProperties.Name</c>
/// (<c>.accessibilityHidden</c> is the default for symbols next to a text label).
/// </summary>
public sealed class SymbolIcon : FrameworkElement
{
    /// <summary>How much larger than the font size the icon box is.</summary>
    public const double BoxScale = 1.2;

    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(
        nameof(Symbol), typeof(string), typeof(SymbolIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender),
        value => value is null || value is "" || SymbolTable.Contains((string)value));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(SymbolIcon),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(
        typeof(SymbolIcon),
        new FrameworkPropertyMetadata(UiFonts.BodySize, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty = TextElement.FontWeightProperty.AddOwner(
        typeof(SymbolIcon),
        new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(SymbolIcon),
        new FrameworkPropertyMetadata(SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    static SymbolIcon()
    {
        // Icons never take focus or block clicks meant for the button around them.
        FocusableProperty.OverrideMetadata(typeof(SymbolIcon), new FrameworkPropertyMetadata(false));
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(SymbolIcon), new FrameworkPropertyMetadata(true));
    }

    /// <summary>The SF Symbol name. Names missing from <see cref="SymbolTable"/> are rejected.</summary>
    public string? Symbol
    {
        get => (string?)GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    /// <summary>The point size of <c>.font(.system(size:))</c>; NaN (default) uses the inherited font size.</summary>
    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>The side of the icon box in DIPs: 1.2 × the size, rounded to a whole DIP so glyph strokes stay on the pixel grid.</summary>
    public double BoxSize
    {
        get
        {
            var size = double.IsNaN(Size) ? FontSize : Size;
            return Math.Max(1, Math.Round(size * BoxScale));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (string.IsNullOrEmpty(Symbol)) return new Size(0, 0);
        var box = BoxSize;
        return new Size(box, box);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var symbol = Symbol;
        if (string.IsNullOrEmpty(symbol) || Foreground is not Brush brush) return;
        var box = BoxSize;
        var geometry = SymbolTable.GetGeometry(symbol, box, FontWeight);
        var x = Math.Round((RenderSize.Width - box) / 2);
        var y = Math.Round((RenderSize.Height - box) / 2);
        drawingContext.PushTransform(new TranslateTransform(x, y));
        drawingContext.DrawGeometry(brush, null, geometry);
        drawingContext.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SymbolIconAutomationPeer(this);

    private sealed class SymbolIconAutomationPeer(SymbolIcon owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

        protected override string GetClassNameCore() => nameof(SymbolIcon);

        // A symbol is announced only when someone named it; otherwise it decorates the text next to it.
        protected override bool IsControlElementCore() => !string.IsNullOrEmpty(AutomationProperties.GetName(Owner));

        protected override bool IsContentElementCore() => IsControlElementCore();
    }
}
