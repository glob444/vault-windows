using System.Windows;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>
/// The one table that turns an SF Symbol name (the string in Swift's <c>Image(systemName:)</c>,
/// <c>Label(_, systemImage:)</c> and <c>NSImage(systemSymbolName:)</c>) into a Windows icon.
/// Most symbols are a Segoe Fluent Icons glyph (Segoe MDL2 Assets on Windows 10, which has the same
/// code points for everything used here). Symbols Windows has no glyph for are composed from several
/// glyphs (a badge cut into its base, as SF Symbols draws badges) or drawn as vector paths on the
/// 16-unit grid the Fluent icons use. <c>SymbolTableTests</c> fails when Sources/VaultApp uses a name
/// that is missing here.
/// </summary>
public static class SymbolTable
{
    public const string FluentFamily = "Segoe Fluent Icons";
    public const string Mdl2Family = "Segoe MDL2 Assets";

    /// <summary>The design grid of the vector paths, as in the Fluent icons (16 × 16).</summary>
    private const double Grid = 16;

    private static readonly Dictionary<string, Layer[]> Definitions = BuildDefinitions();
    private static readonly Dictionary<(string Name, double Em, int Weight), Geometry> Cache = [];
    private static readonly Lock CacheLock = new();
    private static readonly Lazy<GlyphTypeface?> FluentFont = new(() => LoadFont(FluentFamily));
    private static readonly Lazy<GlyphTypeface?> Mdl2Font = new(() => LoadFont(Mdl2Family));

    /// <summary>Every symbol name the table knows, sorted.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. Definitions.Keys.Order(StringComparer.Ordinal)];

    /// <summary>True when <paramref name="name"/> is in the table.</summary>
    public static bool Contains(string? name) => name is not null && Definitions.ContainsKey(name);

    /// <summary>
    /// The filled outline of <paramref name="name"/> in an <paramref name="em"/> × <paramref name="em"/> box
    /// (top-left at 0,0), made heavier for semibold and bold text as SF Symbols follow the font weight.
    /// Frozen and cached.
    /// </summary>
    public static Geometry GetGeometry(string name, double em, FontWeight weight)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!Definitions.TryGetValue(name, out var layers))
            throw new ArgumentException($"'{name}' is not in the symbol table.", nameof(name));
        if (!(em > 0)) throw new ArgumentOutOfRangeException(nameof(em), em, "The size must be positive.");
        var weightClass = WeightClass(weight);
        var key = (name, Math.Round(em, 2), weightClass);
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
        }
        var geometry = Compose(layers, key.Item2);
        var extra = weightClass switch { 1 => 0.025, 2 => 0.045, 3 => 0.065, _ => 0.0 } * key.Item2;
        if (extra > 0)
            geometry = Geometry.Combine(geometry, geometry.GetWidenedPathGeometry(RoundPen(extra)), GeometryCombineMode.Union, null);
        geometry.Freeze();
        lock (CacheLock)
        {
            Cache[key] = geometry;
        }
        return geometry;
    }

    /// <summary>Every icon-font code point the table uses (for the test that checks the Windows 10 fallback font).</summary>
    internal static IReadOnlyCollection<int> GlyphCodes()
    {
        var codes = new SortedSet<int>();
        foreach (var layers in Definitions.Values) Collect(layers, codes);
        return codes;

        static void Collect(IEnumerable<Layer> layers, SortedSet<int> codes)
        {
            foreach (var layer in layers)
            {
                switch (layer.Shape)
                {
                    case GlyphShape glyph: _ = codes.Add(glyph.Code); break;
                    case GroupShape group: Collect(group.Layers, codes); break;
                }
            }
        }
    }

    /// <summary>The icon font in use: Segoe Fluent Icons, else Segoe MDL2 Assets.</summary>
    internal static GlyphTypeface? PrimaryFont => FluentFont.Value ?? Mdl2Font.Value;

    /// <summary>Segoe MDL2 Assets, when installed (tests check that every code point exists there too).</summary>
    internal static GlyphTypeface? FallbackFont => Mdl2Font.Value;

    private static int WeightClass(FontWeight weight)
    {
        var value = weight.ToOpenTypeWeight();
        return value switch { >= 700 => 3, >= 600 => 2, >= 500 => 1, _ => 0 };
    }

    private static Pen RoundPen(double thickness)
    {
        var pen = new Pen(Brushes.Black, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    private static GlyphTypeface? LoadFont(string family)
    {
        var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!typeface.TryGetGlyphTypeface(out var glyphs)) return null;
        // Make sure Windows did not substitute another font for a missing family.
        return glyphs.FamilyNames.Values.Any(n => string.Equals(n, family, StringComparison.OrdinalIgnoreCase)) ? glyphs : null;
    }

    private static Geometry Compose(IReadOnlyList<Layer> layers, double em)
    {
        Geometry result = Geometry.Empty;
        foreach (var layer in layers)
        {
            var transform = new TransformGroup();
            transform.Children.Add(new ScaleTransform(layer.Scale, layer.Scale));
            transform.Children.Add(new TranslateTransform(layer.X * em, layer.Y * em));
            var placed = Placed(ShapeGeometry(layer.Shape, em), transform);
            switch (layer.Op)
            {
                case LayerOp.Add:
                    result = Geometry.Combine(result, placed, GeometryCombineMode.Union, null);
                    break;
                case LayerOp.Cut:
                    result = Geometry.Combine(result, placed, GeometryCombineMode.Exclude, null);
                    break;
                case LayerOp.Badge:
                    // SF Symbols separates a badge from its base by a thin gap.
                    var halo = Geometry.Combine(placed, placed.GetWidenedPathGeometry(RoundPen(em * 0.12)), GeometryCombineMode.Union, null);
                    result = Geometry.Combine(result, halo, GeometryCombineMode.Exclude, null);
                    result = Geometry.Combine(result, placed, GeometryCombineMode.Union, null);
                    break;
            }
        }
        return result;
    }

    private static Geometry ShapeGeometry(Shape shape, double em)
    {
        switch (shape)
        {
            case GlyphShape glyph:
            {
                var font = FontWith(glyph.Code)
                    ?? throw new InvalidOperationException(
                        $"Neither {FluentFamily} nor {Mdl2Family} has the glyph U+{glyph.Code:X4}.");
                var index = font.CharacterToGlyphMap[glyph.Code];
                // Glyph outlines hang from the baseline; move the em box to start at the top.
                return Placed(font.GetGlyphOutline(index, em, em), new TranslateTransform(0, font.Baseline * em));
            }
            case PathShape path:
            {
                var geometry = Geometry.Parse(path.Data);
                if (path.Stroke > 0) geometry = geometry.GetWidenedPathGeometry(RoundPen(path.Stroke));
                else geometry = Geometry.Combine(geometry, geometry, GeometryCombineMode.Union, null);
                return Placed(geometry, new ScaleTransform(em / Grid, em / Grid));
            }
            case GroupShape group:
                return Compose(group.Layers, em);
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown symbol shape.");
        }
    }

    /// <summary>The geometry moved by <paramref name="transform"/>, keeping any transform it already has.</summary>
    private static Geometry Placed(Geometry geometry, Transform transform) =>
        new GeometryGroup { Children = { geometry }, Transform = transform };

    private static GlyphTypeface? FontWith(int code)
    {
        foreach (var font in new[] { FluentFont.Value, Mdl2Font.Value })
        {
            if (font is not null && font.CharacterToGlyphMap.ContainsKey(code)) return font;
        }
        return null;
    }

    // MARK: - Table

    private enum LayerOp { Add, Cut, Badge }

    private abstract record Shape;
    private sealed record GlyphShape(int Code) : Shape;
    private sealed record PathShape(string Data, double Stroke) : Shape;
    private sealed record GroupShape(Layer[] Layers) : Shape;

    /// <summary>A shape scaled by <see cref="Scale"/> and moved by (<see cref="X"/>, <see cref="Y"/>) em.</summary>
    private sealed record Layer(Shape Shape, LayerOp Op, double Scale = 1, double X = 0, double Y = 0);

    private static Layer Glyph(int code, double scale = 1, double x = 0, double y = 0, LayerOp op = LayerOp.Add) =>
        new(new GlyphShape(code), op, scale, x, y);

    private static Layer Fill(string data, LayerOp op = LayerOp.Add) => new(new PathShape(data, 0), op);

    private static Layer Stroke(string data, double width = 1, LayerOp op = LayerOp.Add) => new(new PathShape(data, width), op);

    private static Layer Group(LayerOp op, double scale, double x, double y, params Layer[] layers) =>
        new(new GroupShape(layers), op, scale, x, y);

    // Shared vector parts (16-unit grid).
    private const string Circle = "M8,1 A7,7 0 1 1 8,15 A7,7 0 1 1 8,1 Z";
    private const string ExclamationStem = "M7.25,4.5 A0.75,0.75 0 0 1 8.75,4.5 V9 A0.75,0.75 0 0 1 7.25,9 Z";
    private const string ExclamationDot = "M7,11.5 A1,1 0 1 1 9,11.5 A1,1 0 1 1 7,11.5 Z";
    private const string QuestionHook = "M5.6,6.1 A2.4,2.4 0 1 1 9.4,8 C8.5,8.6 8,9 8,10";
    private const string QuestionDot = "M7.1,12.4 A0.9,0.9 0 1 1 8.9,12.4 A0.9,0.9 0 1 1 7.1,12.4 Z";
    private const string Rounded16 = "M4,1.5 H12 A2,2 0 0 1 14,3.5 V12.5 A2,2 0 0 1 12,14.5 H4 A2,2 0 0 1 2,12.5 V3.5 A2,2 0 0 1 4,1.5 Z";

    private static Layer[] PersonCropCircle() =>
    [
        Glyph(0xEA3A),
        Glyph(0xE77B, 0.56, 0.22, 0.2),
    ];

    private static Dictionary<string, Layer[]> BuildDefinitions()
    {
        var table = new Dictionary<string, Layer[]>(StringComparer.Ordinal)
        {
            // Single glyphs (Segoe Fluent Icons code points; the same in Segoe MDL2 Assets).
            ["plus"] = [Glyph(0xE710)],
            ["minus.circle"] = [Glyph(0xECC9)],
            ["plus.circle"] = [Glyph(0xECC8)],
            ["star"] = [Glyph(0xE734)],
            ["star.fill"] = [Glyph(0xE735)],
            ["lock"] = [Glyph(0xE72E)],
            ["lock.open"] = [Glyph(0xE785)],
            ["checkmark"] = [Glyph(0xE73E)],
            ["xmark"] = [Glyph(0xE711)],
            ["checkmark.circle"] = [Glyph(0xE930)],
            ["checkmark.circle.fill"] = [Glyph(0xEC61)],
            ["xmark.circle.fill"] = [Glyph(0xEB90)],
            ["exclamationmark.circle"] = [Glyph(0xE783)],
            ["info.circle"] = [Glyph(0xE946)],
            ["questionmark.circle"] = [Glyph(0xE9CE)],
            ["exclamationmark.triangle"] = [Glyph(0xE7BA)],
            ["magnifyingglass"] = [Glyph(0xE721)],
            ["plus.magnifyingglass"] = [Glyph(0xE8A3)],
            ["minus.magnifyingglass"] = [Glyph(0xE71F)],
            ["gearshape"] = [Glyph(0xE713)],
            ["folder"] = [Glyph(0xE8B7)],
            ["doc.on.doc"] = [Glyph(0xE8C8)],
            ["trash"] = [Glyph(0xE74D)],
            ["archivebox"] = [Glyph(0xE7B8)],
            ["doc"] = [Glyph(0xE7C3)],
            ["doc.richtext"] = [Glyph(0xEA90)],
            ["photo"] = [Glyph(0xEB9F)],
            ["photo.on.rectangle"] = [Glyph(0xE8B9)],
            ["arrow.right"] = [Glyph(0xE72A)],
            ["arrow.up.right"] = [Glyph(0xE8AD)],
            ["chevron.left"] = [Glyph(0xE76B)],
            ["chevron.right"] = [Glyph(0xE76C)],
            ["chevron.down"] = [Glyph(0xE70D)],
            ["chevron.up"] = [Glyph(0xE70E)],
            ["arrow.clockwise"] = [Glyph(0xE72C)],
            ["calendar"] = [Glyph(0xE787)],
            ["key"] = [Glyph(0xE8D7)],
            ["key.fill"] = [Glyph(0xE8D7)],
            ["globe"] = [Glyph(0xE774)],
            ["person.2"] = [Glyph(0xE716)],
            ["person.text.rectangle"] = [Glyph(0xE7EE)],
            ["person.crop.square"] = [Glyph(0xE8D4)],
            ["square.grid.2x2"] = [Glyph(0xF0E2)],
            ["square.and.arrow.down"] = [Glyph(0xE896)],
            ["pencil"] = [Glyph(0xE70F)],
            ["arrow.uturn.backward"] = [Glyph(0xE7A7)],
            ["eye"] = [Glyph(0xE7B3)],
            ["link"] = [Glyph(0xE71B)],
            ["paperclip"] = [Glyph(0xE723)],
            ["line.3.horizontal"] = [Glyph(0xE700)],
            ["network"] = [Glyph(0xEC26)],
            ["desktopcomputer"] = [Glyph(0xE7F4)],
            ["cloud"] = [Glyph(0xE753)],
            ["slider.horizontal.3"] = [Glyph(0xE9E9)],
            ["externaldrive"] = [Glyph(0xEDA2)],
            ["sidebar.left"] = [Glyph(0xE90C)],
            ["arrow.up.arrow.down"] = [Glyph(0xE8CB)],
            ["arrow.left.arrow.right"] = [Glyph(0xE8AB)],
            ["tag"] = [Glyph(0xE8EC)],
            ["clock"] = [Glyph(0xE823)],
            ["person.badge.plus"] = [Glyph(0xE8FA)],
            ["shippingbox"] = [Glyph(0xF158)],

            // Composed from glyphs.
            ["lock.shield"] = [Glyph(0xEA18), Glyph(0xE72E, 0.5, 0.25, 0.24)],
            ["checkmark.shield"] = [Glyph(0xEA18), Glyph(0xE73E, 0.5, 0.25, 0.24)],
            ["ellipsis.circle"] = [Glyph(0xEA3A), Glyph(0xE712, 0.62, 0.19, 0.19)],
            ["person.crop.circle"] = PersonCropCircle(),
            ["person.crop.circle.badge.checkmark"] = [.. PersonCropCircle(), Glyph(0xEC61, 0.52, 0.5, 0.5, LayerOp.Badge)],
            ["person.crop.circle.badge.questionmark"] =
            [
                .. PersonCropCircle(),
                Group(LayerOp.Badge, 0.52, 0.5, 0.5,
                    Fill(Circle), Stroke(QuestionHook, 1.5, LayerOp.Cut), Fill(QuestionDot, LayerOp.Cut)),
            ],
            ["network.badge.shield.half.filled"] = [Glyph(0xEC26), Glyph(0xE83D, 0.55, 0.47, 0.45, LayerOp.Badge)],
            ["exclamationmark.bubble"] = [Glyph(0xE90A), Glyph(0xE8C9, 0.46, 0.27, 0.17)],
            ["person.crop.rectangle.stack"] =
            [
                Glyph(0xE8D4, 0.84, 0, 0.16),
                Stroke("M3.5,1.5 H13 A1.5,1.5 0 0 1 14.5,3 V12"),
            ],

            // Vector drawings for symbols Windows has no glyph for.
            ["exclamationmark.circle.fill"] =
            [
                Fill(Circle), Fill(ExclamationStem, LayerOp.Cut), Fill(ExclamationDot, LayerOp.Cut),
            ],
            ["lock.fill"] =
            [
                Fill("M4.5,7 H11.5 A1.5,1.5 0 0 1 13,8.5 V13 A1.5,1.5 0 0 1 11.5,14.5 H4.5 A1.5,1.5 0 0 1 3,13 V8.5 A1.5,1.5 0 0 1 4.5,7 Z"),
                Stroke("M5.5,7 V5 A2.5,2.5 0 0 1 10.5,5 V7", 1.3),
            ],
            ["archivebox.fill"] =
            [
                Fill("M2.5,2 H13.5 A1,1 0 0 1 14.5,3 V4.5 A1,1 0 0 1 13.5,5.5 H2.5 A1,1 0 0 1 1.5,4.5 V3 A1,1 0 0 1 2.5,2 Z"),
                Fill("M2.5,6.5 H13.5 V12.5 A1.5,1.5 0 0 1 12,14 H4 A1.5,1.5 0 0 1 2.5,12.5 Z"),
                Fill("M6.5,8.25 H9.5 A0.6,0.6 0 0 1 9.5,9.45 H6.5 A0.6,0.6 0 0 1 6.5,8.25 Z", LayerOp.Cut),
            ],
            ["backpack.fill"] =
            [
                Fill("M6,3.5 H10 A3.5,3.5 0 0 1 13.5,7 V13 A1.5,1.5 0 0 1 12,14.5 H4 A1.5,1.5 0 0 1 2.5,13 V7 A3.5,3.5 0 0 1 6,3.5 Z"),
                Stroke("M6,3.6 V2.8 A1,1 0 0 1 7,1.8 H9 A1,1 0 0 1 10,2.8 V3.6", 1.2),
                Stroke("M5,9.5 H11 V12.5 H5 Z", 1, LayerOp.Cut),
            ],
            ["tray"] =
            [
                Stroke("M1.5,9.5 L3.5,3.5 H12.5 L14.5,9.5 V12.5 A1.5,1.5 0 0 1 13,14 H3 A1.5,1.5 0 0 1 1.5,12.5 Z"),
                Stroke("M1.5,9.5 H5 A3,3 0 0 0 11,9.5 H14.5"),
            ],
            ["hourglass"] =
            [
                Stroke("M3.5,1.5 H12.5 M3.5,14.5 H12.5"),
                Stroke("M4.5,1.5 V3.5 C4.5,6 8,6.5 8,8 C8,9.5 4.5,10 4.5,12.5 V14.5"),
                Stroke("M11.5,1.5 V3.5 C11.5,6 8,6.5 8,8 C8,9.5 11.5,10 11.5,12.5 V14.5"),
            ],
            ["server.rack"] =
            [
                Stroke("M2.5,1 H13.5 A1,1 0 0 1 14.5,2 V3.4 A1,1 0 0 1 13.5,4.4 H2.5 A1,1 0 0 1 1.5,3.4 V2 A1,1 0 0 1 2.5,1 Z"),
                Stroke("M2.5,6.3 H13.5 A1,1 0 0 1 14.5,7.3 V8.7 A1,1 0 0 1 13.5,9.7 H2.5 A1,1 0 0 1 1.5,8.7 V7.3 A1,1 0 0 1 2.5,6.3 Z"),
                Stroke("M2.5,11.6 H13.5 A1,1 0 0 1 14.5,12.6 V14 A1,1 0 0 1 13.5,15 H2.5 A1,1 0 0 1 1.5,14 V12.6 A1,1 0 0 1 2.5,11.6 Z"),
                Fill("M3.5,2.7 A0.7,0.7 0 1 1 4.9,2.7 A0.7,0.7 0 1 1 3.5,2.7 Z M3.5,8 A0.7,0.7 0 1 1 4.9,8 A0.7,0.7 0 1 1 3.5,8 Z M3.5,13.3 A0.7,0.7 0 1 1 4.9,13.3 A0.7,0.7 0 1 1 3.5,13.3 Z"),
                Stroke("M8.5,2.7 H12 M8.5,8 H12 M8.5,13.3 H12", 0.9),
            ],
            ["rectangle.expand.vertical"] =
            [
                Stroke(Rounded16),
                Stroke("M8,7 V4 M6,6 L8,4 L10,6 M8,9 V12 M6,10 L8,12 L10,10"),
            ],
            ["rectangle.compress.vertical"] =
            [
                Stroke(Rounded16),
                Stroke("M8,3.5 V7 M6,5 L8,7 L10,5 M8,12.5 V9 M6,11 L8,9 L10,11"),
            ],
            ["arrow.triangle.branch"] =
            [
                Stroke("M8,15 V9 L3,4 M8,9 L13,4 M3,7.5 V4 H6.5 M13,7.5 V4 H9.5", 1.1),
            ],
            ["square.stack.fill"] =
            [
                Fill("M3.5,5 H10.5 A2,2 0 0 1 12.5,7 V13 A2,2 0 0 1 10.5,15 H3.5 A2,2 0 0 1 1.5,13 V7 A2,2 0 0 1 3.5,5 Z"),
                Stroke("M4.5,2.5 H12 A2.5,2.5 0 0 1 14.5,5 V12", 1.1),
            ],
        };
        return table;
    }
}
