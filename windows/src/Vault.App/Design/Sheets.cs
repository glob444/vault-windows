using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Vault.App.Design;

/// <summary>
/// One presented sheet: SwiftUI's <c>.sheet</c>. <see cref="Result"/> completes with the value passed to
/// <see cref="Close"/> (null when the sheet was dismissed without one).
/// </summary>
public sealed class Sheet
{
    private readonly TaskCompletionSource<object?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Sheet(Window? owner, FrameworkElement content, bool closeOnEscape)
    {
        Owner = owner;
        Content = content;
        CloseOnEscape = closeOnEscape;
    }

    public Window? Owner { get; }
    public FrameworkElement Content { get; }

    /// <summary>Escape closes the sheet even without an IsCancel button (the image viewer). Off by default, as on macOS.</summary>
    public bool CloseOnEscape { get; }

    /// <summary>True while the sheet is on screen.</summary>
    public bool IsOpen => Window is not null;

    /// <summary>True from <see cref="Close"/> on (also for a sheet that was still waiting in the queue).</summary>
    public bool IsClosed => completion.Task.IsCompleted;

    public Task<object?> Result => completion.Task;

    /// <summary>Raised after the sheet closed, before the next queued sheet opens.</summary>
    public event EventHandler? Closed;

    internal Window? Window { get; set; }
    internal UIElement? DimmedRoot { get; set; }
    internal Adorner? Dim { get; set; }

    /// <summary>Closes the sheet (or removes it from the queue) with <paramref name="result"/>.</summary>
    public void Close(object? result = null) => SheetHost.Finish(this, result);

    internal void Complete(object? result)
    {
        _ = completion.TrySetResult(result);
        Closed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Presents sheets the way macOS does: attached to the top of the owner window, the owner dimmed and taking no
/// input while the sheet is up, one sheet per window at a time (later ones wait in a FIFO queue). Enter and
/// Escape go to the sheet's IsDefault and IsCancel buttons; Alt+F4 does not close a sheet. Not modal for the
/// thread: <see cref="Present"/> returns at once and the sheet's <see cref="Sheet.Result"/> is awaited.
/// </summary>
public static class SheetHost
{
    /// <summary>Gap between the owner's client top and the sheet.</summary>
    internal const double TopGap = 8;

    /// <summary>Transparent room around the sheet for its shadow.</summary>
    internal const double ShadowRoom = 16;

    private static readonly object NoOwner = new();
    private static readonly ConditionalWeakTable<object, List<Sheet>> Queues = new();

    private static readonly DependencyPropertyKey SheetPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "Sheet", typeof(Sheet), typeof(SheetHost), new FrameworkPropertyMetadata(null));

    /// <summary>The sheet a content element is presented in (set on the content root).</summary>
    public static readonly DependencyProperty SheetProperty = SheetPropertyKey.DependencyProperty;

    public static Sheet? GetSheet(DependencyObject element) => (Sheet?)element.GetValue(SheetProperty);

    /// <summary>Presents <paramref name="content"/> on <paramref name="owner"/> (or centered on screen without one).</summary>
    public static Sheet Present(Window? owner, FrameworkElement content, bool closeOnEscape = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        var sheet = new Sheet(owner, content, closeOnEscape);
        content.SetValue(SheetPropertyKey, sheet);
        var queue = QueueFor(owner);
        queue.Add(sheet);
        if (queue.Count == 1) Open(sheet);
        return sheet;
    }

    /// <summary>Presents on the window that contains <paramref name="origin"/>.</summary>
    public static Sheet Present(DependencyObject origin, FrameworkElement content, bool closeOnEscape = false) =>
        Present(origin is null ? null : Window.GetWindow(origin), content, closeOnEscape);

    /// <summary>Presents and waits for the result.</summary>
    public static Task<object?> ShowAsync(Window? owner, FrameworkElement content, bool closeOnEscape = false) =>
        Present(owner, content, closeOnEscape).Result;

    /// <summary>Closes the sheet that contains <paramref name="element"/> (from a Done or Cancel handler). Returns false outside a sheet.</summary>
    public static bool Close(DependencyObject element, object? result = null)
    {
        for (var current = element; current is not null; current = Parent(current))
        {
            if (GetSheet(current) is { } sheet)
            {
                sheet.Close(result);
                return true;
            }
        }
        return false;
    }

    /// <summary>The sheet on screen for <paramref name="owner"/>, if any.</summary>
    public static Sheet? Current(Window? owner) => QueueFor(owner) is { Count: > 0 } queue && queue[0].IsOpen ? queue[0] : null;

    /// <summary>Sheets shown or waiting for <paramref name="owner"/>.</summary>
    public static int Count(Window? owner) => QueueFor(owner).Count;

    private static DependencyObject? Parent(DependencyObject element) =>
        LogicalTreeHelper.GetParent(element) ?? (element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : null);

    private static List<Sheet> QueueFor(Window? owner) => Queues.GetValue(owner ?? NoOwner, _ => []);

    private static void Open(Sheet sheet)
    {
        var owner = sheet.Owner;
        var window = new SheetWindow(sheet);
        sheet.Window = window;
        if (owner is not null && owner.IsVisible)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            if (owner.Content is UIElement root && AdornerLayer.GetAdornerLayer(root) is { } layer)
            {
                var dim = new DimAdorner(root);
                layer.Add(dim);
                sheet.Dim = dim;
                sheet.DimmedRoot = root;
            }
            owner.LocationChanged += window.FollowOwner;
            owner.SizeChanged += window.FollowOwner;
            owner.Closed += window.OwnerClosed;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        window.Show();
        if (owner is not null) Native.EnableWindow(new WindowInteropHelper(owner).Handle, false);
    }

    internal static void Finish(Sheet sheet, object? result)
    {
        if (sheet.IsClosed) return;
        var queue = QueueFor(sheet.Owner);
        var wasFirst = queue.Count > 0 && ReferenceEquals(queue[0], sheet);
        _ = queue.Remove(sheet);
        if (sheet.Window is SheetWindow window)
        {
            var owner = sheet.Owner;
            // Re-enable the owner first so Windows hands activation back to it, not to another app.
            if (owner is not null)
            {
                Native.EnableWindow(new WindowInteropHelper(owner).Handle, true);
                owner.LocationChanged -= window.FollowOwner;
                owner.SizeChanged -= window.FollowOwner;
                owner.Closed -= window.OwnerClosed;
            }
            if (sheet.Dim is { } dim && sheet.DimmedRoot is { } root) AdornerLayer.GetAdornerLayer(root)?.Remove(dim);
            sheet.Dim = null;
            sheet.DimmedRoot = null;
            sheet.Window = null;
            window.CloseForReal();
            window.Content = null;
            if (owner is { IsVisible: true }) _ = owner.Activate();
        }
        sheet.Content.ClearValue(SheetPropertyKey);
        sheet.Complete(result);
        if (wasFirst && queue.Count > 0) Open(queue[0]);
    }

    /// <summary>Where the sheet window goes: centered on the owner's client area, <see cref="TopGap"/> below its top (DIPs, shadow room included).</summary>
    internal static Point Placement(Rect ownerClient, Size sheetWindow) =>
        new(ownerClient.Left + (ownerClient.Width - sheetWindow.Width) / 2, ownerClient.Top + TopGap - ShadowRoom);

    /// <summary>The owner's client rectangle in screen DIPs.</summary>
    internal static Rect ClientRect(Window owner)
    {
        if (owner.Content is not Visual root || PresentationSource.FromVisual(owner) is not { CompositionTarget: { } target })
            return new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
        var element = (FrameworkElement)root;
        var topLeft = target.TransformFromDevice.Transform(root.PointToScreen(new Point(0, 0)));
        return new Rect(topLeft, new Size(element.ActualWidth, element.ActualHeight));
    }

    /// <summary>The borderless, transparent window that carries a sheet.</summary>
    private sealed class SheetWindow : Window
    {
        private readonly Sheet sheet;
        private bool closing;

        public SheetWindow(Sheet sheet)
        {
            this.sheet = sheet;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            UiFonts.ApplyWindowDefaults(this);
            SetResourceReference(ForegroundProperty, "LabelPrimaryBrush");
            AutomationProperties.SetName(this, AutomationProperties.GetName(sheet.Content));

            var surface = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Child = sheet.Content,
            };
            surface.SetResourceReference(Border.BackgroundProperty, "WindowBackgroundBrush");
            surface.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
            var shadow = new Border { CornerRadius = new CornerRadius(10) };
            shadow.SetResourceReference(Border.BackgroundProperty, "WindowBackgroundBrush");
            shadow.SetResourceReference(EffectProperty, "PopupShadow");
            var grid = new Grid { Margin = new Thickness(ShadowRoom) };
            _ = grid.Children.Add(shadow);
            _ = grid.Children.Add(surface);
            Content = grid;
            // Rounded content: clip the surface to its corners.
            surface.SizeChanged += (_, e) => surface.Clip = new RectangleGeometry(new Rect(e.NewSize), 10, 10);

            KeyDown += OnKeyDown;
            Loaded += (_, _) =>
            {
                FollowOwner(this, EventArgs.Empty);
                _ = MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                if (Motion.AnimationsEnabled)
                {
                    grid.Opacity = 0;
                    var slide = new TranslateTransform(0, -10);
                    grid.RenderTransform = slide;
                    grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Motion.SnappyFast) { EasingFunction = Motion.SnappyEase });
                    slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Motion.SnappyFast) { EasingFunction = Motion.SnappyEase });
                }
            };
            SizeChanged += (_, _) => FollowOwner(this, EventArgs.Empty);
        }

        public void FollowOwner(object? sender, EventArgs e)
        {
            if (sheet.Owner is not { IsVisible: true } owner) return;
            var place = Placement(ClientRect(owner), new Size(ActualWidth, ActualHeight));
            Left = place.X;
            Top = place.Y;
        }

        public void OwnerClosed(object? sender, EventArgs e) => sheet.Close();

        public void CloseForReal()
        {
            closing = true;
            Close();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // Alt+F4 on a sheet does nothing, as Cmd+W does nothing on a macOS sheet.
            if (!closing) e.Cancel = true;
            base.OnClosing(e);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !e.Handled && sheet.CloseOnEscape)
            {
                e.Handled = true;
                sheet.Close();
            }
        }
    }

    /// <summary>The owner's dimming: a SheetDim overlay that also swallows clicks.</summary>
    private sealed class DimAdorner : Adorner
    {
        private readonly Border overlay = new();

        public DimAdorner(UIElement adorned) : base(adorned)
        {
            overlay.SetResourceReference(Border.BackgroundProperty, "SheetDimBrush");
            AddVisualChild(overlay);
            IsHitTestVisible = true;
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) => index == 0 ? overlay : throw new ArgumentOutOfRangeException(nameof(index));

        protected override Size MeasureOverride(Size constraint)
        {
            overlay.Measure(AdornedElement.RenderSize);
            return AdornedElement.RenderSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            overlay.Arrange(new Rect(AdornedElement.RenderSize));
            return finalSize;
        }
    }
}
