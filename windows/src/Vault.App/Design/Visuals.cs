using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Vault.App.Design;

/// <summary>
/// The track and knob of <c>.toggleStyle(.switch)</c>, drawn in code so the knob can slide. The Switch
/// CheckBox style puts one in its template; screens use that style, not this element.
/// Sizes follow <see cref="Ui.ControlSizeProperty"/>: 38 × 22 regular, 30 × 17 small, 24 × 14 mini.
/// </summary>
public sealed class SwitchVisual : FrameworkElement
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(SwitchVisual), new PropertyMetadata(false, OnIsOnChanged));

    public static readonly DependencyProperty OnBrushProperty = DependencyProperty.Register(
        nameof(OnBrush), typeof(Brush), typeof(SwitchVisual), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OffBrushProperty = DependencyProperty.Register(
        nameof(OffBrush), typeof(Brush), typeof(SwitchVisual), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty KnobBrushProperty = DependencyProperty.Register(
        nameof(KnobBrush), typeof(Brush), typeof(SwitchVisual), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeBrushProperty = DependencyProperty.Register(
        nameof(StrokeBrush), typeof(Brush), typeof(SwitchVisual), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0 = off, 1 = on; animated between the two.</summary>
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(SwitchVisual), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsOn { get => (bool)GetValue(IsOnProperty); set => SetValue(IsOnProperty, value); }
    public Brush? OnBrush { get => (Brush?)GetValue(OnBrushProperty); set => SetValue(OnBrushProperty, value); }
    public Brush? OffBrush { get => (Brush?)GetValue(OffBrushProperty); set => SetValue(OffBrushProperty, value); }
    public Brush? KnobBrush { get => (Brush?)GetValue(KnobBrushProperty); set => SetValue(KnobBrushProperty, value); }
    public Brush? StrokeBrush { get => (Brush?)GetValue(StrokeBrushProperty); set => SetValue(StrokeBrushProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }

    private bool loaded;

    public SwitchVisual()
    {
        // Not at Loaded itself: a screen that reads its state when it appears sets IsOn just after the switch
        // has loaded, and the switch must then show that state, not slide into it as the window opens.
        Loaded += (_, _) => _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () => { loaded = IsLoaded; });
        Unloaded += (_, _) => loaded = false;
    }

    /// <summary>The track size for a control size.</summary>
    public static Size TrackSize(UiControlSize size) => size switch
    {
        UiControlSize.Small => new Size(30, 17),
        UiControlSize.Mini => new Size(24, 14),
        _ => new Size(38, 22),
    };

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var visual = (SwitchVisual)d;
        var to = (bool)e.NewValue ? 1.0 : 0.0;
        // The first value is shown as is; only a change the user can see slides.
        if (visual.loaded) Motion.To(visual, ProgressProperty, to, Motion.Snappy);
        else
        {
            visual.BeginAnimation(ProgressProperty, null);
            visual.Progress = to;
        }
    }

    protected override Size MeasureOverride(Size availableSize) => TrackSize(Ui.GetControlSize(this));

    protected override void OnRender(DrawingContext drawingContext)
    {
        var size = TrackSize(Ui.GetControlSize(this));
        var track = new Rect(0, Math.Round((RenderSize.Height - size.Height) / 2), size.Width, size.Height);
        var radius = size.Height / 2;
        var progress = Math.Clamp(Progress, 0, 1);
        drawingContext.DrawRoundedRectangle(OffBrush, null, track, radius, radius);
        if (progress > 0)
        {
            drawingContext.PushOpacity(progress);
            drawingContext.DrawRoundedRectangle(OnBrush, null, track, radius, radius);
            drawingContext.Pop();
        }
        if (StrokeBrush is not null)
        {
            var pen = new Pen(StrokeBrush, 1);
            var inset = new Rect(track.X + 0.5, track.Y + 0.5, track.Width - 1, track.Height - 1);
            drawingContext.DrawRoundedRectangle(null, pen, inset, radius - 0.5, radius - 0.5);
        }
        var inner = 2.0;
        var knob = size.Height - inner * 2;
        var x = track.X + inner + progress * (size.Width - size.Height);
        var center = new Point(x + knob / 2, track.Y + size.Height / 2);
        // A soft shadow under the knob, as the Mac draws it.
        drawingContext.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x26, 0, 0, 0)), null, new Point(center.X, center.Y + 0.5), knob / 2 + 0.5, knob / 2 + 0.5);
        drawingContext.DrawEllipse(KnobBrush, null, center, knob / 2, knob / 2);
    }
}

/// <summary>
/// <c>ProgressView()</c>: the indeterminate spinner. Eight spokes that step around, as the Mac's.
/// Size follows <see cref="Ui.ControlSizeProperty"/>: 32 regular and large, 16 small, 12 mini. The
/// color is the text color (secondary by default).
/// </summary>
public sealed class Spinner : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Spinner), new FrameworkPropertyMetadata(SystemColors.GrayTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The spoke that is brightest, 0 to 7.</summary>
    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        nameof(Phase), typeof(int), typeof(Spinner), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    private const int Spokes = 8;

    public Brush? Foreground { get => (Brush?)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public int Phase { get => (int)GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }

    public Spinner()
    {
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => BeginAnimation(PhaseProperty, null);
        IsVisibleChanged += (_, _) => { if (IsVisible) Start(); else BeginAnimation(PhaseProperty, null); };
    }

    /// <summary>The spinner's side for a control size.</summary>
    public static double Diameter(UiControlSize size) => size switch
    {
        UiControlSize.Small => 16,
        UiControlSize.Mini => 12,
        _ => 32,
    };

    private void Start()
    {
        if (!IsLoaded || !IsVisible || !Motion.AnimationsEnabled) return;
        var steps = new Int32AnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(0.8), RepeatBehavior = RepeatBehavior.Forever };
        for (var i = 0; i < Spokes; i++)
            _ = steps.KeyFrames.Add(new DiscreteInt32KeyFrame(i, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.1 * i))));
        steps.Freeze();
        BeginAnimation(PhaseProperty, steps);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var side = Diameter(Ui.GetControlSize(this));
        return new Size(side, side);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Foreground is not Brush brush) return;
        var side = Diameter(Ui.GetControlSize(this));
        var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        var thickness = Math.Max(1.5, side * 0.09);
        var outer = side / 2 - thickness / 2;
        var inner = side * 0.22;
        for (var i = 0; i < Spokes; i++)
        {
            // The brightest spoke is the phase; the others fade behind it.
            var age = (Phase - i + Spokes) % Spokes;
            var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var angle = Math.PI * 2 * i / Spokes - Math.PI / 2;
            var (sin, cos) = Math.SinCos(angle);
            drawingContext.PushOpacity(1 - age * 0.1);
            drawingContext.DrawLine(pen, new Point(center.X + cos * inner, center.Y + sin * inner), new Point(center.X + cos * outer, center.Y + sin * outer));
            drawingContext.Pop();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SpinnerAutomationPeer(this);

    private sealed class SpinnerAutomationPeer(Spinner owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

        protected override string GetClassNameCore() => nameof(Spinner);

        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrEmpty(name) ? "In progress" : name;
        }
    }
}

/// <summary>
/// <c>CountdownRing</c> (Views.swift): the Steam Guard code's ring. A faint full circle and an arc for
/// the seconds left of the period, orange under 5 seconds, accent otherwise, 3 wide; the arc moves
/// linearly over one second as the seconds tick.
/// </summary>
public sealed class CountdownRing : FrameworkElement
{
    public static readonly DependencyProperty SecondsProperty = DependencyProperty.Register(
        nameof(Seconds), typeof(int), typeof(CountdownRing), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, OnSecondsChanged));

    /// <summary>The code's period (<c>SteamGuard.period</c>, 30 seconds).</summary>
    public static readonly DependencyProperty PeriodProperty = DependencyProperty.Register(
        nameof(Period), typeof(int), typeof(CountdownRing), new FrameworkPropertyMetadata(30, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary><c>size</c>, default <c>Metrics.ring</c> (22).</summary>
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(CountdownRing), new FrameworkPropertyMetadata(22.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The drawn fraction, animated toward Seconds / Period.</summary>
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(
        nameof(Fraction), typeof(double), typeof(CountdownRing), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(CountdownRing), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ArcBrushProperty = DependencyProperty.Register(
        nameof(ArcBrush), typeof(Brush), typeof(CountdownRing), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WarningBrushProperty = DependencyProperty.Register(
        nameof(WarningBrush), typeof(Brush), typeof(CountdownRing), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public CountdownRing()
    {
        SetResourceReference(TrackBrushProperty, "LabelSecondaryBrush");
        SetResourceReference(ArcBrushProperty, "AccentBrush");
        SetResourceReference(WarningBrushProperty, "OrangeBrush");
    }

    /// <summary>The faint full circle (<c>Color.secondary</c>, drawn at 25 %).</summary>
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    /// <summary>The arc (<c>Color.accentColor</c>).</summary>
    public Brush? ArcBrush { get => (Brush?)GetValue(ArcBrushProperty); set => SetValue(ArcBrushProperty, value); }
    /// <summary>The arc under 5 seconds (<c>Color.orange</c>).</summary>
    public Brush? WarningBrush { get => (Brush?)GetValue(WarningBrushProperty); set => SetValue(WarningBrushProperty, value); }

    public int Seconds { get => (int)GetValue(SecondsProperty); set => SetValue(SecondsProperty, value); }
    public int Period { get => (int)GetValue(PeriodProperty); set => SetValue(PeriodProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }

    private static void OnSecondsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ring = (CountdownRing)d;
        var target = ring.Period > 0 ? (double)(int)e.NewValue / ring.Period : 0;
        if (!ring.IsLoaded || !Motion.AnimationsEnabled)
        {
            ring.BeginAnimation(FractionProperty, null);
            ring.Fraction = target;
            return;
        }
        // .animation(.linear(duration: 1), value: seconds)
        var animation = new DoubleAnimation(target, new Duration(TimeSpan.FromSeconds(1)));
        animation.Freeze();
        ring.BeginAnimation(FractionProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize) => new(Size, Size);

    protected override void OnRender(DrawingContext drawingContext)
    {
        const double line = 3;
        var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        var radius = Size / 2 - line / 2;
        if (TrackBrush is Brush track)
        {
            drawingContext.PushOpacity(0.25);
            drawingContext.DrawEllipse(null, new Pen(track, line), center, radius, radius);
            drawingContext.Pop();
        }
        var fraction = Math.Clamp(Fraction, 0, 1);
        if (fraction <= 0) return;
        var arcBrush = Seconds < 5 ? WarningBrush : ArcBrush;
        var pen = new Pen(arcBrush, line) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (fraction >= 0.9999)
        {
            drawingContext.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        // Clockwise from 12 o'clock (Circle().trim(...).rotationEffect(-90°)).
        var end = Math.PI * 2 * fraction - Math.PI / 2;
        var (sin, cos) = Math.SinCos(end);
        var figure = new PathFigure { StartPoint = new Point(center.X, center.Y - radius), IsClosed = false, IsFilled = false };
        figure.Segments.Add(new ArcSegment(new Point(center.X + cos * radius, center.Y + sin * radius), new System.Windows.Size(radius, radius), 0, fraction > 0.5, SweepDirection.Clockwise, true));
        drawingContext.DrawGeometry(null, pen, new PathGeometry([figure]));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new CountdownRingAutomationPeer(this);

    private sealed class CountdownRingAutomationPeer(CountdownRing owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

        protected override string GetClassNameCore() => nameof(CountdownRing);

        protected override bool IsControlElementCore() => !string.IsNullOrEmpty(GetName());
    }
}

/// <summary>How <see cref="TrimmedText"/> shortens text that does not fit (SwiftUI <c>.truncationMode</c>).</summary>
public enum TruncationMode { Tail, Middle, Head }

/// <summary>
/// One line of text with what TextBlock lacks: <c>.truncationMode(.middle)</c> / <c>.head</c>,
/// <c>.minimumScaleFactor(x)</c> (the font shrinks down to that factor before text is cut) and
/// <c>.tracking(x)</c> (extra space after every character, e.g. the spaced-out Steam Guard code).
/// Font and color come from the surroundings, as for a TextBlock.
/// </summary>
public sealed class TrimmedText : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(TrimmedText),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TruncationProperty = DependencyProperty.Register(
        nameof(Truncation), typeof(TruncationMode), typeof(TrimmedText),
        new FrameworkPropertyMetadata(TruncationMode.Tail, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumScaleFactorProperty = DependencyProperty.Register(
        nameof(MinimumScaleFactor), typeof(double), typeof(TrimmedText),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackingProperty = DependencyProperty.Register(
        nameof(Tracking), typeof(double), typeof(TrimmedText),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner(typeof(TrimmedText),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(typeof(TrimmedText),
        new FrameworkPropertyMetadata(UiFonts.BodySize, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty = TextElement.FontWeightProperty.AddOwner(typeof(TrimmedText),
        new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(TrimmedText),
        new FrameworkPropertyMetadata(SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public TruncationMode Truncation { get => (TruncationMode)GetValue(TruncationProperty); set => SetValue(TruncationProperty, value); }
    public double MinimumScaleFactor { get => (double)GetValue(MinimumScaleFactorProperty); set => SetValue(MinimumScaleFactorProperty, value); }
    public double Tracking { get => (double)GetValue(TrackingProperty); set => SetValue(TrackingProperty, value); }
    public FontFamily FontFamily { get => (FontFamily)GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public FontWeight FontWeight { get => (FontWeight)GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public Brush? Foreground { get => (Brush?)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>The text as drawn after fitting (for tests and automation).</summary>
    public string DisplayedText { get; private set; } = "";

    private double fittedSize;
    private double naturalWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Text ?? "";
        var full = MeasureWidth(text, FontSize);
        naturalWidth = full;
        var height = Line(FontSize).Height;
        if (double.IsInfinity(availableSize.Width) || full <= availableSize.Width)
        {
            fittedSize = FontSize;
            DisplayedText = text;
            return new Size(Math.Min(availableSize.Width, WholePixels(full)), height);
        }
        Fit(text, availableSize.Width);
        return new Size(Math.Min(availableSize.Width, WholePixels(MeasureWidth(DisplayedText, fittedSize))), height);
    }

    /// <summary>
    /// <paramref name="width"/> rounded up to a whole device pixel. With layout rounding (which the kit turns on
    /// for every window) WPF rounds the desired width to the NEAREST device pixel, so a text asked for at its own
    /// width would be arranged up to half a pixel narrower than it is and be cut although it fits.
    /// </summary>
    private double WholePixels(double width)
    {
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return Math.Ceiling(width * scale - 1e-6) / scale;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var text = Text ?? "";
        // Half a device pixel of tolerance: the width WPF arranges with is rounded to device pixels (see WholePixels).
        if (naturalWidth > finalSize.Width + 0.5 / VisualTreeHelper.GetDpi(this).DpiScaleX + 0.01) Fit(text, finalSize.Width);
        else
        {
            fittedSize = FontSize;
            DisplayedText = text;
        }
        return finalSize;
    }

    /// <summary>Shrinks (down to the minimum scale factor), then cuts the text to fit <paramref name="width"/>.</summary>
    private void Fit(string text, double width)
    {
        var minimum = FontSize * Math.Clamp(MinimumScaleFactor, 0.1, 1);
        var size = FontSize;
        // Shrink in half-point steps, as far as allowed.
        while (size > minimum && MeasureWidth(text, size) > width) size = Math.Max(minimum, size - 0.5);
        fittedSize = size;
        if (MeasureWidth(text, size) <= width)
        {
            DisplayedText = text;
            return;
        }
        DisplayedText = Truncate(text, width, candidate => MeasureWidth(candidate, size), Truncation);
    }

    /// <summary>
    /// The longest form of <paramref name="text"/> that fits, with "…" at the end, in the middle or at the
    /// start. Cuts between text elements (never inside an emoji or a combining sequence).
    /// </summary>
    public static string Truncate(string text, double width, Func<string, double> measure, TruncationMode mode)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(measure);
        const string ellipsis = "…";
        if (measure(text) <= width) return text;
        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
        string Build(int keep) => mode switch
        {
            TruncationMode.Head => ellipsis + string.Concat(elements.Skip(elements.Count - keep)),
            TruncationMode.Middle => string.Concat(elements.Take(keep - keep / 2)) + ellipsis + string.Concat(elements.Skip(elements.Count - keep / 2)),
            _ => string.Concat(elements.Take(keep)) + ellipsis,
        };
        // Binary search for the most elements that fit.
        int low = 0, high = elements.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (measure(Build(mid)) <= width) low = mid;
            else high = mid - 1;
        }
        return Build(low);
    }

    private FormattedText Line(double size, string text = "M")
    {
        var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeight, FontStretches.Normal);
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection, typeface, size, Foreground ?? Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    private double MeasureWidth(string text, double size)
    {
        if (text.Length == 0) return 0;
        if (Tracking == 0) return Line(size, text).WidthIncludingTrailingWhitespace;
        var total = 0.0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) total += Line(size, enumerator.GetTextElement()).WidthIncludingTrailingWhitespace + Tracking;
        return total;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var text = DisplayedText;
        if (text.Length == 0) return;
        var baseline = Line(FontSize).Baseline;
        var line = Line(fittedSize);
        var y = Math.Round(baseline - line.Baseline);
        if (Tracking == 0)
        {
            drawingContext.DrawText(Line(fittedSize, text), new Point(0, y));
            return;
        }
        var x = 0.0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var glyph = Line(fittedSize, enumerator.GetTextElement());
            drawingContext.DrawText(glyph, new Point(x, y));
            x += glyph.WidthIncludingTrailingWhitespace + Tracking;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TrimmedTextAutomationPeer(this);

    private sealed class TrimmedTextAutomationPeer(TrimmedText owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string GetClassNameCore() => nameof(TrimmedText);

        // Screen readers get the whole text, not the shortened one.
        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrEmpty(name) ? ((TrimmedText)Owner).Text ?? "" : name;
        }
    }
}
