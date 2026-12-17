using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vault.App.Design;

/// <summary>
/// The rounded tiles of DesignKit.swift and Views.swift, without the model: the screens pass the letter,
/// initials, color and logo they read from the vault.
/// <list type="bullet">
/// <item><c>GroupTile(group:size:dimmed:)</c> → <see cref="GroupTile"/> (Letter = <see cref="GroupTile.LetterFor"/>(group?.Name), Fill = group color, Logo = the group's SVG drawing).</item>
/// <item><c>Avatar(account:size:)</c> → <see cref="AvatarTile"/> (Initials = account initials, Fill = group color, IsArchived).</item>
/// <item><c>AccountLogoTile(account:size:)</c> → <see cref="AccountLogoTile"/>: the logo tile, dimmed when archived, if the group has a logo; the avatar otherwise.</item>
/// </list>
/// All three are hidden from accessibility, as in Swift (the row or button around them carries the name).
/// </summary>
public abstract class TileBase : FrameworkElement
{
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(TileBase),
        new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(TileBase), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LogoProperty = DependencyProperty.Register(
        nameof(Logo), typeof(ImageSource), typeof(TileBase), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LogoFillProperty = DependencyProperty.Register(
        nameof(LogoFill), typeof(Brush), typeof(TileBase), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected TileBase()
    {
        SetResourceReference(LogoFillProperty, "LogoTileFillBrush");
        SnapsToDevicePixels = true;
    }

    /// <summary>Width and height in DIPs.</summary>
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    /// <summary>The tile color (the group color); the gray of an ungrouped tile when not set.</summary>
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    /// <summary>The group's logo. When set the tile shows it on <see cref="LogoFill"/> instead of the letter.</summary>
    public ImageSource? Logo { get => (ImageSource?)GetValue(LogoProperty); set => SetValue(LogoProperty, value); }

    /// <summary>Behind a logo: primary 7 %.</summary>
    public Brush? LogoFill { get => (Brush?)GetValue(LogoFillProperty); set => SetValue(LogoFillProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override AutomationPeer OnCreateAutomationPeer() => new HiddenPeer(this);

    /// <summary>The logo tile of GroupTile: logo inset by 12 %, fitted, on a radius-26 % rounded rectangle.</summary>
    internal static void DrawLogo(DrawingContext dc, Visual visual, double size, ImageSource logo, Brush? fill, bool dimmed)
    {
        var bounds = new Rect(0, 0, size, size);
        var radius = size * 0.26;
        if (dimmed) dc.PushOpacity(0.55);
        dc.DrawRoundedRectangle(dimmed ? Desaturated(fill) : fill, null, bounds, radius, radius);
        var inset = size * 0.12;
        var box = new Rect(inset, inset, Math.Max(0, size - 2 * inset), Math.Max(0, size - 2 * inset));
        var fitted = Fit(logo.Width, logo.Height, box);
        if (!fitted.IsEmpty)
        {
            var scale = VisualTreeHelper.GetDpi(visual);
            var image = dimmed
                ? Grayscale(logo, (int)Math.Ceiling(fitted.Width * scale.DpiScaleX), (int)Math.Ceiling(fitted.Height * scale.DpiScaleY))
                : logo;
            dc.DrawImage(image, fitted);
        }
        if (dimmed) dc.Pop();
    }

    /// <summary>A colored rounded square with centered white bold text.</summary>
    internal static void DrawLetters(DrawingContext dc, Visual visual, double size, string text, double fontScale, double radiusScale, Brush? fill, bool dimmed)
    {
        var bounds = new Rect(0, 0, size, size);
        var radius = size * radiusScale;
        if (dimmed) dc.PushOpacity(0.55);
        dc.DrawRoundedRectangle(dimmed ? Desaturated(fill) : fill, null, bounds, radius, radius);
        if (text.Length > 0 && size > 0)
        {
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(UiFonts.Ui, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                size * fontScale, Brushes.White, VisualTreeHelper.GetDpi(visual).PixelsPerDip);
            formatted.TextAlignment = TextAlignment.Left;
            var origin = new Point((size - formatted.WidthIncludingTrailingWhitespace) / 2, (size - formatted.Height) / 2);
            dc.DrawText(formatted, origin);
        }
        if (dimmed) dc.Pop();
    }

    /// <summary>The largest rectangle with the image's aspect ratio that fits in <paramref name="box"/>, centered (.aspectRatio(.fit)).</summary>
    internal static Rect Fit(double width, double height, Rect box)
    {
        if (!(width > 0) || !(height > 0) || box.Width <= 0 || box.Height <= 0) return Rect.Empty;
        var scale = Math.Min(box.Width / width, box.Height / height);
        var w = width * scale;
        var h = height * scale;
        return new Rect(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
    }

    /// <summary>SwiftUI <c>.saturation(0)</c> on a solid color: its Rec. 709 luminance, alpha kept.</summary>
    internal static Color Desaturate(Color color)
    {
        var gray = (byte)Math.Round(0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B, MidpointRounding.AwayFromZero);
        return Color.FromArgb(color.A, gray, gray, gray);
    }

    private static Brush? Desaturated(Brush? brush)
    {
        if (brush is not SolidColorBrush solid) return brush;
        var gray = new SolidColorBrush(Desaturate(solid.Color)) { Opacity = solid.Opacity };
        gray.Freeze();
        return gray;
    }

    private static readonly ConditionalWeakTable<ImageSource, Dictionary<(int, int), BitmapSource>> GrayCache = new();

    /// <summary>The image rendered at the given pixel size with every pixel turned to its luminance (alpha kept). Cached.</summary>
    internal static BitmapSource Grayscale(ImageSource source, int pixelWidth, int pixelHeight)
    {
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        var sizes = GrayCache.GetOrCreateValue(source);
        if (sizes.TryGetValue((pixelWidth, pixelHeight), out var cached)) return cached;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            dc.DrawImage(source, new Rect(0, 0, pixelWidth, pixelHeight));
        }
        var target = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var stride = pixelWidth * 4;
        var pixels = new byte[stride * pixelHeight];
        target.CopyPixels(pixels, stride, 0);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            // Premultiplied BGRA: the weighted sum of premultiplied channels is the premultiplied gray.
            var gray = (byte)Math.Min(pixels[i + 3], Math.Round(0.0722 * pixels[i] + 0.7152 * pixels[i + 1] + 0.2126 * pixels[i + 2], MidpointRounding.AwayFromZero));
            pixels[i] = gray;
            pixels[i + 1] = gray;
            pixels[i + 2] = gray;
        }
        var result = BitmapSource.Create(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        result.Freeze();
        sizes[(pixelWidth, pixelHeight)] = result;
        return result;
    }

    private sealed class HiddenPeer(TileBase owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => Owner.GetType().Name;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
    }
}

/// <summary>GroupTile: the group's logo on a rounded tile, or its first letter on its color; "–" on gray for Ungrouped.</summary>
public sealed class GroupTile : TileBase
{
    public static readonly DependencyProperty LetterProperty = DependencyProperty.Register(
        nameof(Letter), typeof(string), typeof(GroupTile), new FrameworkPropertyMetadata("–", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsDimmedProperty = DependencyProperty.Register(
        nameof(IsDimmed), typeof(bool), typeof(GroupTile), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UngroupedFillProperty = DependencyProperty.Register(
        nameof(UngroupedFill), typeof(Brush), typeof(GroupTile), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public GroupTile() => SetResourceReference(UngroupedFillProperty, "GrayBrush");

    /// <summary>The letter shown without a logo: <see cref="LetterFor"/> of the group's name.</summary>
    public string? Letter { get => (string?)GetValue(LetterProperty); set => SetValue(LetterProperty, value); }

    /// <summary>Grayscale at 55 % opacity (locked sidebar, archived account).</summary>
    public bool IsDimmed { get => (bool)GetValue(IsDimmedProperty); set => SetValue(IsDimmedProperty, value); }

    /// <summary>NSColor.systemGray: the fill when <see cref="TileBase.Fill"/> is not set (Ungrouped).</summary>
    public Brush? UngroupedFill { get => (Brush?)GetValue(UngroupedFillProperty); set => SetValue(UngroupedFillProperty, value); }

    /// <summary><c>group.map { String($0.name.prefix(1)).uppercased() } ?? "–"</c>.</summary>
    public static string LetterFor(string? groupName) => groupName is null ? "–" : UiFonts.FirstLetterUppercased(groupName);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Logo is { } logo) DrawLogo(drawingContext, this, Size, logo, LogoFill, IsDimmed);
        else DrawLetters(drawingContext, this, Size, Letter ?? "–", 0.5, 0.26, Fill ?? UngroupedFill, IsDimmed);
    }
}

/// <summary>Avatar: the account's initials, white bold at 36 % of the size, on the group color (radius 23 %).</summary>
public class AvatarTile : TileBase
{
    public static readonly DependencyProperty InitialsProperty = DependencyProperty.Register(
        nameof(Initials), typeof(string), typeof(AvatarTile), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsArchivedProperty = DependencyProperty.Register(
        nameof(IsArchived), typeof(bool), typeof(AvatarTile), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UngroupedFillProperty = DependencyProperty.Register(
        nameof(UngroupedFill), typeof(Brush), typeof(AvatarTile), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ArchivedFillProperty = DependencyProperty.Register(
        nameof(ArchivedFill), typeof(Brush), typeof(AvatarTile), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    static AvatarTile() => SizeProperty.OverrideMetadata(typeof(AvatarTile),
        new FrameworkPropertyMetadata(36.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public AvatarTile()
    {
        SetResourceReference(UngroupedFillProperty, "GrayTileBrush");
        SetResourceReference(ArchivedFillProperty, "GrayTileArchivedBrush");
    }

    public string? Initials { get => (string?)GetValue(InitialsProperty); set => SetValue(InitialsProperty, value); }

    /// <summary>Archived accounts are gray (systemGray 40 %) whatever their group.</summary>
    public bool IsArchived { get => (bool)GetValue(IsArchivedProperty); set => SetValue(IsArchivedProperty, value); }

    /// <summary>systemGray 70 %: the fill without a group.</summary>
    public Brush? UngroupedFill { get => (Brush?)GetValue(UngroupedFillProperty); set => SetValue(UngroupedFillProperty, value); }

    public Brush? ArchivedFill { get => (Brush?)GetValue(ArchivedFillProperty); set => SetValue(ArchivedFillProperty, value); }

    protected override void OnRender(DrawingContext drawingContext) => DrawAvatar(drawingContext);

    private protected void DrawAvatar(DrawingContext drawingContext) =>
        DrawLetters(drawingContext, this, Size, Initials ?? "", 0.36, 0.23, IsArchived ? ArchivedFill : Fill ?? UngroupedFill, false);
}

/// <summary>AccountLogoTile: the group's logo tile (dimmed when archived) when the group has a logo, the avatar otherwise.</summary>
public sealed class AccountLogoTile : AvatarTile
{
    static AccountLogoTile() => SizeProperty.OverrideMetadata(typeof(AccountLogoTile),
        new FrameworkPropertyMetadata(28.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Logo is { } logo) DrawLogo(drawingContext, this, Size, logo, LogoFill, IsArchived);
        else DrawAvatar(drawingContext);
    }
}
