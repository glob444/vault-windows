using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vault.App.Design;

/// <summary>
/// Zoom levels and sizes for the picture viewer (ZoomableImageViewer.swift), kept apart from WPF so tests can
/// check them. A zoom of 1 is the picture at its natural size (<see cref="NaturalSize"/>).
/// </summary>
public static class ImageZoom
{
    public const double Minimum = 0.02;
    public const double Maximum = 8;

    /// <summary>What the + and − buttons step through.</summary>
    public static IReadOnlyList<double> Steps { get; } = [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 1, 1.25, 1.5, 2, 3, 4, 6, 8];

    public static double Clamp(double zoom) => Math.Min(Math.Max(zoom, Minimum), Maximum);

    /// <summary>The zoom that shows the whole picture in the viewport. Never above 100 %, so a small picture is not blown up into a blur.</summary>
    public static double Fit(Size image, Size viewport)
    {
        if (!(image.Width > 0 && image.Height > 0 && viewport.Width > 0 && viewport.Height > 0)) return 1;
        return Clamp(Math.Min(1, Math.Min(viewport.Width / image.Width, viewport.Height / image.Height)));
    }

    /// <summary>Skips a level within 10 % of the current zoom, so every press visibly changes the picture.</summary>
    public static double ZoomIn(double zoom)
    {
        foreach (var step in Steps)
            if (step > zoom * 1.1) return step;
        return Maximum;
    }

    public static double ZoomOut(double zoom)
    {
        for (var i = Steps.Count - 1; i >= 0; i--)
            if (Steps[i] < zoom / 1.1) return Steps[i];
        return Minimum;
    }

    public static bool IsAtFit(double zoom, double fit) => Math.Abs(zoom - fit) < 0.005;

    /// <summary>Double-click goes from the whole picture to 100 %, and back. A picture already shown at 100 % when fitted goes to 200 % instead.</summary>
    public static double DoubleClickTarget(double current, double fit)
    {
        if (!IsAtFit(current, fit)) return fit;
        return fit < 0.995 ? 1 : Clamp(fit * 2);
    }

    /// <summary>"100%": Swift's <c>Int((zoom * 100).rounded())</c>, halves away from zero.</summary>
    public static string Percent(double zoom) =>
        ((long)Math.Round(zoom * 100, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture) + "%";

    /// <summary>The viewer's size: room for the picture at 100 % plus the bar above it, inside the space available, and never so small the controls crowd.</summary>
    public static Size ViewerSize(Size image, Size available)
    {
        const double chrome = 76;
        var minimum = new Size(520, 360);
        var width = Math.Min(Math.Max(minimum.Width, image.Width), Math.Max(minimum.Width, available.Width));
        var height = Math.Min(Math.Max(minimum.Height, image.Height + chrome), Math.Max(minimum.Height, available.Height));
        return new Size(Math.Round(width, MidpointRounding.AwayFromZero), Math.Round(height, MidpointRounding.AwayFromZero));
    }

    /// <summary>A picture that reports no size still gets a frame to draw in.</summary>
    public static Size DrawableSize(Size size) => size.Width > 0 && size.Height > 0 ? size : new Size(1, 1);

    /// <summary>
    /// The size a picture has at 100 %, in DIPs. A bitmap shows one image pixel per screen pixel (as Preview shows
    /// a Retina screenshot at 100 %), so its pixel size divided by the display scale; a drawing its own size.
    /// </summary>
    public static Size NaturalSize(ImageSource? image, double displayScale)
    {
        if (image is null) return new Size(0, 0);
        var scale = displayScale > 0 ? displayScale : 1;
        return image is BitmapSource bitmap
            ? new Size(bitmap.PixelWidth / scale, bitmap.PixelHeight / scale)
            : new Size(image.Width, image.Height);
    }
}

/// <summary>Lets the sheet's buttons drive the viewer, and shows its zoom (ImageZoomController).</summary>
public sealed class ImageZoomController : ObservableObject
{
    private double magnification = 1;
    private bool atFit = true;
    private ZoomingImageScrollView? view;

    public double Magnification { get => magnification; private set => SetProperty(ref magnification, value); }
    public bool AtFit { get => atFit; private set => SetProperty(ref atFit, value); }

    /// <summary>The viewer; setting it subscribes to its zoom reports.</summary>
    public ZoomingImageScrollView? View
    {
        get => view;
        set
        {
            if (ReferenceEquals(view, value)) return;
            if (view is not null) view.ZoomChanged -= OnZoomChanged;
            view = value;
            if (view is not null)
            {
                view.ZoomChanged += OnZoomChanged;
                Show(view.Magnification, ImageZoom.IsAtFit(view.Magnification, view.FitMagnification));
            }
        }
    }

    public void ZoomIn()
    {
        if (View is { } v) v.Zoom(ImageZoom.ZoomIn(v.Magnification));
    }

    public void ZoomOut()
    {
        if (View is { } v) v.Zoom(ImageZoom.ZoomOut(v.Magnification));
    }

    public void Fit() => View?.Fit();

    public void ActualSize() => View?.Zoom(1);

    public void Show(double value, bool fitted)
    {
        Magnification = value;
        AtFit = fitted;
    }

    private void OnZoomChanged(object? sender, EventArgs e)
    {
        if (sender is ZoomingImageScrollView v) Show(v.Magnification, ImageZoom.IsAtFit(v.Magnification, v.FitMagnification));
    }
}

/// <summary>
/// ZoomingImageScrollView: a picture in a scroll viewer that zooms. Ctrl or Alt with the wheel zooms around the
/// pointer (one notch = e^0.1, as a mouse wheel line on the Mac); the wheel alone scrolls (Shift sideways);
/// touch pinch zooms; dragging keeps the grabbed spot under the pointer; double-click toggles fit and 100 %.
/// A picture smaller than the viewport stays centered. Until the user zooms, the picture refits when the
/// viewport changes size. The overlay scroll bars take no room, so "fit" never changes as they come and go.
/// Swift's CenteringClipView (centering) and DraggableImageView (drag and double-click) are part of this
/// class: WPF scrolls the picture element directly. Zoom reports are synchronous (Swift defers them to the
/// next run-loop turn only so SwiftUI never sees a change during a view update; WPF bindings have no such rule).
/// </summary>
public sealed class ZoomingImageScrollView : ScrollViewer
{
    private readonly Image picture = new() { Stretch = Stretch.Fill, Focusable = false };
    private readonly Grid host = new() { Background = Brushes.Transparent };
    private Size natural = new(1, 1);
    private bool followsFit = true;
    private Size fittedViewport;
    private Point? dragAnchor;
    private bool dragging;
    private bool explicitNatural;
    private double naturalScale = 1;

    public ZoomingImageScrollView()
    {
        // A subclass does not pick up the implicit ScrollViewer style (the overlay scroll bars) by itself.
        SetResourceReference(StyleProperty, typeof(ScrollViewer));
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        picture.HorizontalAlignment = HorizontalAlignment.Center;
        picture.VerticalAlignment = VerticalAlignment.Center;
        _ = host.Children.Add(picture);
        Content = host;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        CanContentScroll = false;
        Focusable = true;
        IsManipulationEnabled = true;
        PanningMode = PanningMode.None;
        AutomationProperties.SetName(this, "Picture");
        SizeChanged += (_, _) => FollowViewport();
        Loaded += (_, _) =>
        {
            // The display scale is known only once the viewer is in a window.
            if (!explicitNatural && Source is BitmapSource && VisualTreeHelper.GetDpi(this).DpiScaleX != naturalScale) SetImage(Source);
        };
        ScrollChanged += (_, _) => Report();
    }

    /// <summary>Raised whenever the magnification or position changes (synchronously).</summary>
    public event EventHandler? ZoomChanged;

    /// <summary>The modifier keys the wheel handler sees (tests replace it).</summary>
    internal Func<ModifierKeys> Modifiers { get; set; } = () => Keyboard.Modifiers;

    public ImageSource? Source { get; private set; }

    /// <summary>The current zoom: 1 is the picture at its natural size.</summary>
    public double Magnification { get; private set; } = 1;

    /// <summary>The picture's size at 100 %, in DIPs.</summary>
    public Size NaturalSize => natural;

    /// <summary>The room the picture has: the whole control (scroll bars overlay it).</summary>
    public Size Viewport => new(Math.Max(0, ActualWidth - Padding.Left - Padding.Right), Math.Max(0, ActualHeight - Padding.Top - Padding.Bottom));

    public double FitMagnification => ImageZoom.Fit(natural, Viewport);

    /// <summary>The picture element (the drag and double-click target).</summary>
    internal Image Picture => picture;

    /// <summary>Shows <paramref name="image"/> fitted. <paramref name="naturalSize"/> overrides <see cref="ImageZoom.NaturalSize"/>.</summary>
    public void SetImage(ImageSource? image, Size? naturalSize = null)
    {
        Source = image;
        picture.Source = image;
        explicitNatural = naturalSize is not null;
        naturalScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        natural = ImageZoom.DrawableSize(naturalSize ?? ImageZoom.NaturalSize(image, naturalScale));
        followsFit = true;
        fittedViewport = default;
        ApplySize();
        FollowViewport();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!explicitNatural && Source is BitmapSource) SetImage(Source);
    }

    /// <summary>Back to the whole picture, following the viewport again.</summary>
    public void Fit()
    {
        followsFit = true;
        fittedViewport = Viewport;
        ApplyFit();
    }

    /// <summary>Zooms around <paramref name="around"/> (a point in the picture, unscaled), or around the middle of what is shown.</summary>
    public void Zoom(double magnification, Point? around = null)
    {
        followsFit = false;
        var anchor = around ?? ToPicture(new Point(Viewport.Width / 2, Viewport.Height / 2));
        SetMagnification(ImageZoom.Clamp(magnification), anchor, FromPicture(anchor));
    }

    /// <summary>A point in the viewport to the picture's unscaled coordinates.</summary>
    public Point ToPicture(Point viewportPoint)
    {
        var origin = PictureOrigin(Magnification);
        return new Point((viewportPoint.X + HorizontalOffset - origin.X) / Magnification,
                         (viewportPoint.Y + VerticalOffset - origin.Y) / Magnification);
    }

    /// <summary>A point in the picture's unscaled coordinates to the viewport.</summary>
    public Point FromPicture(Point picturePoint)
    {
        var origin = PictureOrigin(Magnification);
        return new Point(picturePoint.X * Magnification + origin.X - HorizontalOffset,
                         picturePoint.Y * Magnification + origin.Y - VerticalOffset);
    }

    // ---------------- Pointer core (the routed handlers call these; tests call them directly) ----------------

    /// <summary>A left button press at a viewport point. Returns true when it was handled.</summary>
    internal bool PointerDown(Point viewportPoint, int clickCount)
    {
        if (!IsOnPicture(viewportPoint)) return false;
        if (clickCount == 2)
        {
            dragAnchor = null;
            ToggleZoom(ToPicture(viewportPoint));
            return true;
        }
        dragAnchor = ToPicture(viewportPoint);
        return true;
    }

    /// <summary>Keeps the spot that was grabbed under the pointer.</summary>
    internal bool PointerMove(Point viewportPoint)
    {
        if (dragAnchor is not { } anchor) return false;
        dragging = true;
        var origin = PictureOrigin(Magnification);
        ScrollTo(anchor.X * Magnification + origin.X - viewportPoint.X, anchor.Y * Magnification + origin.Y - viewportPoint.Y);
        return true;
    }

    internal bool PointerUp()
    {
        var was = dragAnchor is not null;
        dragAnchor = null;
        dragging = false;
        return was;
    }

    /// <summary>Ctrl or Alt with the wheel zooms around the pointer; returns false for a plain scroll (the scroll viewer's own).</summary>
    internal bool Wheel(Point viewportPoint, int delta, ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
        {
            if ((modifiers & ModifierKeys.Shift) == 0 || delta == 0) return false;
            ScrollTo(HorizontalOffset - delta, VerticalOffset);
            return true;
        }
        var amount = delta / 1200.0;
        if (amount == 0) return true;
        Zoom(Magnification * Math.Exp(amount), ToPicture(viewportPoint));
        return true;
    }

    /// <summary>A pinch: scales around the gesture's center (viewport coordinates) and moves by its translation.</summary>
    internal void Pinch(Point viewportCenter, double scale, Vector translation)
    {
        followsFit = false;
        var anchor = ToPicture(viewportCenter);
        SetMagnification(ImageZoom.Clamp(Magnification * scale), anchor, viewportCenter + translation);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.OriginalSource is DependencyObject source && IsScrollBarPart(source)) return;
        if (!PointerDown(e.GetPosition(this), e.ClickCount)) return;
        _ = Focus();
        if (dragAnchor is not null)
        {
            _ = CaptureMouse();
            Cursor = Cursors.SizeAll;
        }
        e.Handled = true;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (dragAnchor is null || e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = PointerMove(e.GetPosition(this));
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (!PointerUp()) return;
        ReleaseMouseCapture();
        ClearValue(CursorProperty);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (dragAnchor is null && !dragging) return;
        _ = PointerUp();
        ClearValue(CursorProperty);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Wheel(e.GetPosition(this), e.Delta, Modifiers()))
        {
            e.Handled = true;
            return;
        }
        base.OnMouseWheel(e);
    }

    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        base.OnManipulationStarting(e);
        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Scale | ManipulationModes.Translate;
        e.Handled = true;
    }

    protected override void OnManipulationDelta(ManipulationDeltaEventArgs e)
    {
        base.OnManipulationDelta(e);
        var scale = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) / 2;
        Pinch(e.ManipulationOrigin, scale > 0 ? scale : 1, e.DeltaManipulation.Translation);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        // Arrow keys move around a zoomed picture (the scroll viewer's own), Home/End jump to the edges.
        switch (e.Key)
        {
            case Key.Home:
                ScrollTo(0, 0);
                e.Handled = true;
                break;
            case Key.End:
                ScrollTo(ScrollableWidth, ScrollableHeight);
                e.Handled = true;
                break;
        }
    }

    private void ToggleZoom(Point picturePoint)
    {
        var fit = FitMagnification;
        var target = ImageZoom.DoubleClickTarget(Magnification, fit);
        if (ImageZoom.IsAtFit(target, fit)) Fit();
        else Zoom(target, picturePoint);
    }

    private void FollowViewport()
    {
        var viewport = Viewport;
        if (viewport.Width <= 1 || viewport.Height <= 1 || !followsFit || viewport == fittedViewport) return;
        fittedViewport = viewport;
        ApplyFit();
    }

    private void ApplyFit()
    {
        var fit = FitMagnification;
        var middle = new Point(natural.Width / 2, natural.Height / 2);
        SetMagnification(fit, middle, new Point(Viewport.Width / 2, Viewport.Height / 2));
    }

    /// <summary>Sets the zoom and scrolls so <paramref name="pictureAnchor"/> lands at <paramref name="viewportAnchor"/>.</summary>
    private void SetMagnification(double magnification, Point pictureAnchor, Point viewportAnchor)
    {
        Magnification = magnification;
        ApplySize();
        UpdateLayout();
        var origin = PictureOrigin(magnification);
        ScrollTo(pictureAnchor.X * magnification + origin.X - viewportAnchor.X, pictureAnchor.Y * magnification + origin.Y - viewportAnchor.Y);
        Report();
    }

    private void ApplySize()
    {
        picture.Width = natural.Width * Magnification;
        picture.Height = natural.Height * Magnification;
    }

    /// <summary>Where the picture's top-left corner sits in the scrolled content: centered when smaller than the viewport.</summary>
    private Point PictureOrigin(double magnification)
    {
        var viewport = Viewport;
        return new Point(Math.Max(0, (viewport.Width - natural.Width * magnification) / 2),
                         Math.Max(0, (viewport.Height - natural.Height * magnification) / 2));
    }

    private void ScrollTo(double x, double y)
    {
        var maxX = Math.Max(0, natural.Width * Magnification - Viewport.Width);
        var maxY = Math.Max(0, natural.Height * Magnification - Viewport.Height);
        ScrollToHorizontalOffset(Math.Clamp(x, 0, maxX));
        ScrollToVerticalOffset(Math.Clamp(y, 0, maxY));
        UpdateLayout();
    }

    private bool IsOnPicture(Point viewportPoint)
    {
        var p = ToPicture(viewportPoint);
        return p.X >= 0 && p.Y >= 0 && p.X <= natural.Width && p.Y <= natural.Height;
    }

    private bool IsScrollBarPart(DependencyObject source)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, this); current = VisualTreeHelper.GetParent(current))
            if (current is ScrollBar) return true;
        return false;
    }

    private void Report() => ZoomChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// ImageViewerSheet: the picture in a sheet with its title, − / % / + / Fit / 100% / Done above it and the hint
/// below. Ctrl+= Ctrl+− Ctrl+0 Ctrl+9, Enter is Done, Escape closes.
/// </summary>
public sealed class ImageViewerSheet : DockPanel
{
    public const string Hint = "Pinch or Ctrl+scroll to zoom · double-click for 100% · drag to move around";

    public ImageViewerSheet(ImageSource image, string title, Size? available = null, double displayScale = 1)
    {
        ArgumentNullException.ThrowIfNull(image);
        Controller = new ImageZoomController();
        Viewer = new ZoomingImageScrollView();
        Viewer.SetImage(image, ImageZoom.NaturalSize(image, displayScale));
        Controller.View = Viewer;
        var heading = string.IsNullOrEmpty(title) ? "Picture" : title;
        AutomationProperties.SetName(this, heading);

        var size = ImageZoom.ViewerSize(ImageZoom.DrawableSize(Viewer.NaturalSize), available ?? AvailableSize(null));
        Width = size.Width;
        Height = size.Height;
        LastChildFill = true;

        var bar = new DockPanel { Margin = new Thickness(14, 9, 14, 9), LastChildFill = true };
        Ui.SetControlSize(bar, UiControlSize.Small);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);

        ZoomOutButton = IconButton("minus.magnifyingglass", "Zoom out (Ctrl+−)", "Zoom out", Controller.ZoomOut);
        PercentText = new TextBlock
        {
            Width = 44,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = UiFonts.Ui,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(8, 0, 0, 0),
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(PercentText, FontNumeralAlignment.Tabular);
        PercentText.SetResourceReference(TextBlock.ForegroundProperty, "LabelSecondaryBrush");
        ZoomInButton = IconButton("plus.magnifyingglass", "Zoom in (Ctrl+=)", "Zoom in", Controller.ZoomIn);
        FitButton = TextButton("Fit", "Show the whole picture (Ctrl+9)", Controller.Fit);
        ActualSizeButton = TextButton("100%", "Actual size (Ctrl+0)", Controller.ActualSize);
        DoneButton = TextButton("Done", null, Close);
        DoneButton.IsDefault = true;
        foreach (var element in new FrameworkElement[] { ZoomOutButton, PercentText, ZoomInButton, FitButton, ActualSizeButton, DoneButton })
        {
            if (buttons.Children.Count > 0 && element != PercentText) element.Margin = new Thickness(8, 0, 0, 0);
            _ = buttons.Children.Add(element);
        }
        _ = bar.Children.Add(buttons);
        var titleText = new TrimmedText { Text = heading, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _ = bar.Children.Add(titleText);
        DockPanel.SetDock(bar, Dock.Top);
        _ = Children.Add(bar);

        var topLine = new Separator();
        DockPanel.SetDock(topLine, Dock.Top);
        _ = Children.Add(topLine);

        var hint = new TextBlock
        {
            Text = Hint,
            FontFamily = UiFonts.Ui,
            FontSize = 10.5,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 6, 0, 6),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "LabelTertiaryBrush");
        DockPanel.SetDock(hint, Dock.Bottom);
        _ = Children.Add(hint);
        var bottomLine = new Separator();
        DockPanel.SetDock(bottomLine, Dock.Bottom);
        _ = Children.Add(bottomLine);

        _ = Children.Add(Viewer);

        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.ZoomIn), Key.OemPlus, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.ZoomIn), Key.Add, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.ZoomOut), Key.OemMinus, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.ZoomOut), Key.Subtract, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.ActualSize, () => !IsActualSize), Key.D0, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.ActualSize, () => !IsActualSize), Key.NumPad0, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.Fit, () => !Controller.AtFit), Key.D9, ModifierKeys.Control));
        _ = InputBindings.Add(new KeyBinding(new RelayCommand(Controller.Fit, () => !Controller.AtFit), Key.NumPad9, ModifierKeys.Control));

        Controller.PropertyChanged += (_, _) => Refresh();
        Refresh();
        Loaded += (_, _) => _ = Viewer.Focus();
    }

    public ImageZoomController Controller { get; }
    public ZoomingImageScrollView Viewer { get; }
    public Button ZoomOutButton { get; }
    public Button ZoomInButton { get; }
    public Button FitButton { get; }
    public Button ActualSizeButton { get; }
    public Button DoneButton { get; }
    public TextBlock PercentText { get; }

    private bool IsActualSize => Math.Abs(Controller.Magnification - 1) < 0.005;

    /// <summary>Opens the viewer as a sheet over <paramref name="owner"/>; Escape closes it.</summary>
    public static Sheet Present(Window? owner, ImageSource image, string title) =>
        SheetHost.Present(owner, new ImageViewerSheet(image, title, AvailableSize(owner), owner is null ? 1 : VisualTreeHelper.GetDpi(owner).DpiScaleX), closeOnEscape: true);

    /// <summary>Never bigger than the window it opens over: 90 % of the work area, less the window's margins.</summary>
    public static Size AvailableSize(Window? owner)
    {
        var screen = SystemParameters.WorkArea.Size;
        var window = owner is { IsVisible: true } ? new Size(owner.ActualWidth, owner.ActualHeight) : screen;
        return new Size(Math.Min(screen.Width * 0.9, window.Width - 40), Math.Min(screen.Height * 0.9, window.Height - 60));
    }

    private void Refresh()
    {
        PercentText.Text = ImageZoom.Percent(Controller.Magnification);
        FitButton.IsEnabled = !Controller.AtFit;
        ActualSizeButton.IsEnabled = !IsActualSize;
    }

    private void Close()
    {
        if (!SheetHost.Close(this)) Window.GetWindow(this)?.Close();
    }

    private static Button IconButton(string symbol, string help, string name, Action action)
    {
        var button = new Button { ToolTip = help, Padding = new Thickness(4, 0, 4, 0) };
        button.SetResourceReference(StyleProperty, "BorderlessButton");
        button.Content = new SymbolIcon { Symbol = symbol, FontSize = 13 };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button TextButton(string text, string? help, Action action)
    {
        var button = new Button { Content = text, ToolTip = help };
        button.SetResourceReference(StyleProperty, "PushButton");
        button.Click += (_, _) => action();
        return button;
    }
}

/// <summary>
/// ZoomablePicture: a screenshot thumbnail, fitted, at most <see cref="MaxPictureHeight"/> high with radius-6
/// corners. Click (or Enter / Space) opens it in the zoomable viewer.
/// </summary>
public sealed class ZoomablePicture : ButtonBase
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(ImageSource), typeof(ZoomablePicture), new FrameworkPropertyMetadata(null, (d, _) => ((ZoomablePicture)d).Rebuild()));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(ZoomablePicture), new FrameworkPropertyMetadata("", (d, e) => AutomationProperties.SetName(d, (string?)e.NewValue ?? "")));

    public static readonly DependencyProperty MaxPictureHeightProperty = DependencyProperty.Register(
        nameof(MaxPictureHeight), typeof(double), typeof(ZoomablePicture), new FrameworkPropertyMetadata(180.0, (d, _) => ((ZoomablePicture)d).Rebuild()));

    private readonly Border frame = new() { CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Image image = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };

    static ZoomablePicture() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ZoomablePicture), new FrameworkPropertyMetadata(typeof(ZoomablePicture)));

    public ZoomablePicture()
    {
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        frame.Child = image;
        frame.SizeChanged += (_, e) => frame.Clip = new RectangleGeometry(new Rect(e.NewSize), 6, 6);
        Content = frame;
        ToolTip = "Click to open it and zoom in";
        Cursor = Cursors.Hand;
        FocusVisualStyle = null;
        HorizontalAlignment = HorizontalAlignment.Left;
        Template = PictureTemplate();
        Rebuild();
    }

    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public double MaxPictureHeight { get => (double)GetValue(MaxPictureHeightProperty); set => SetValue(MaxPictureHeightProperty, value); }

    /// <summary>The sheet opened by the last click (for tests and for closing it with the screen).</summary>
    public Sheet? OpenSheet { get; private set; }

    protected override void OnClick()
    {
        base.OnClick();
        if (Source is not { } source) return;
        OpenSheet = ImageViewerSheet.Present(Window.GetWindow(this), source, Title);
    }

    private void Rebuild()
    {
        image.Source = Source;
        image.MaxHeight = MaxPictureHeight;
        // Without a picture the view keeps one point of height, as Swift's Color.clear.frame(height: 1).
        Height = Source is null ? 1 : double.NaN;
        IsTabStop = Source is not null;
    }

    private static ControlTemplate PictureTemplate()
    {
        var template = new ControlTemplate(typeof(ZoomablePicture));
        var grid = new FrameworkElementFactory(typeof(Grid));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        grid.AppendChild(content);
        var ring = new FrameworkElementFactory(typeof(Border), "Ring");
        ring.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        ring.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        ring.SetValue(MarginProperty, new Thickness(-2));
        ring.SetValue(VisibilityProperty, Visibility.Collapsed);
        ring.SetValue(IsHitTestVisibleProperty, false);
        ring.SetResourceReference(Border.BorderBrushProperty, "FocusRingBrush");
        grid.AppendChild(ring);
        template.VisualTree = grid;
        var focused = new Trigger { Property = FocusRing.IsVisibleProperty, Value = true };
        focused.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible, "Ring"));
        template.Triggers.Add(focused);
        return template;
    }
}
