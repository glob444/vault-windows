using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Vault.App.Design;

/// <summary>
/// Scrolling as the Mac does it. The kit's ScrollViewer draws thin overlay scroll bars that appear while
/// the view scrolls or the pointer is over them, then fade (unless Windows is set to always show scroll
/// bars). <c>.scrollIndicators(.never)</c> is <c>VerticalScrollBarVisibility="Hidden"</c>.
/// Also here: <see cref="IsPinnedHeaderProperty"/> (section headers of a <c>LazyVStack(pinnedViews:
/// [.sectionHeaders])</c>) and <see cref="WheelScrollsHorizontallyProperty"/> (the horizontal chips row).
/// </summary>
public static class ScrollAssist
{
    /// <summary>How long scroll bars stay after the last scroll.</summary>
    public static readonly TimeSpan LingerTime = TimeSpan.FromSeconds(1);

    private static bool registered;

    /// <summary>True briefly while the ScrollViewer scrolls; the template shows its bars meanwhile. Set by the kit.</summary>
    public static readonly DependencyProperty IsScrollingProperty = DependencyProperty.RegisterAttached(
        "IsScrolling", typeof(bool), typeof(ScrollAssist), new PropertyMetadata(false));

    public static bool GetIsScrolling(DependencyObject element) => (bool)element.GetValue(IsScrollingProperty);
    public static void SetIsScrolling(DependencyObject element, bool value) => element.SetValue(IsScrollingProperty, value);

    private static readonly DependencyProperty LingerTimerProperty = DependencyProperty.RegisterAttached(
        "LingerTimer", typeof(DispatcherTimer), typeof(ScrollAssist), new PropertyMetadata(null));

    /// <summary>
    /// Marks a section header inside a ScrollViewer's content: while its section scrolls past, the header
    /// stays at the top of the viewport, until the next pinned header pushes it away (CSS "sticky"). Give
    /// the header an opaque background, as the Swift pinned headers have.
    /// </summary>
    public static readonly DependencyProperty IsPinnedHeaderProperty = DependencyProperty.RegisterAttached(
        "IsPinnedHeader", typeof(bool), typeof(ScrollAssist), new PropertyMetadata(false, OnIsPinnedHeaderChanged));

    public static bool GetIsPinnedHeader(DependencyObject element) => (bool)element.GetValue(IsPinnedHeaderProperty);
    public static void SetIsPinnedHeader(DependencyObject element, bool value) => element.SetValue(IsPinnedHeaderProperty, value);

    /// <summary>On a horizontal ScrollViewer: the mouse wheel scrolls sideways (a trackpad already does).</summary>
    public static readonly DependencyProperty WheelScrollsHorizontallyProperty = DependencyProperty.RegisterAttached(
        "WheelScrollsHorizontally", typeof(bool), typeof(ScrollAssist), new PropertyMetadata(false, OnWheelScrollsHorizontallyChanged));

    public static bool GetWheelScrollsHorizontally(DependencyObject element) => (bool)element.GetValue(WheelScrollsHorizontallyProperty);
    public static void SetWheelScrollsHorizontally(DependencyObject element, bool value) => element.SetValue(WheelScrollsHorizontallyProperty, value);

    /// <summary>The Windows setting "Always show scrollbars", observable for the template.</summary>
    public static ScrollBarSettings Settings { get; } = new();

    /// <summary>Installs the class handlers. Called by <see cref="AppTheme.Initialize"/>.</summary>
    public static void Register()
    {
        if (registered) return;
        registered = true;
        EventManager.RegisterClassHandler(typeof(ScrollViewer), ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged), true);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.Accessibility or UserPreferenceCategory.General)
            {
                if (Application.Current is { } app) _ = app.Dispatcher.BeginInvoke(new Action(Settings.Refresh));
            }
        };
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        // Only scrolling the viewer itself counts (a TextBox inside raises the same event).
        if (!ReferenceEquals(e.OriginalSource, viewer)) return;
        if (e.VerticalChange != 0 || e.HorizontalChange != 0)
        {
            SetIsScrolling(viewer, true);
            if (viewer.GetValue(LingerTimerProperty) is not DispatcherTimer timer)
            {
                timer = new DispatcherTimer(DispatcherPriority.Background, viewer.Dispatcher) { Interval = LingerTime };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    viewer.ClearValue(IsScrollingProperty);
                };
                viewer.SetValue(LingerTimerProperty, timer);
            }
            timer.Stop();
            timer.Start();
        }
        UpdatePinnedHeaders(viewer);
    }

    // MARK: - Pinned headers

    private static void OnIsPinnedHeaderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement header) return;
        if ((bool)e.NewValue)
        {
            header.RenderTransform = new TranslateTransform();
            Panel.SetZIndex(header, 1);
            header.Loaded += OnHeaderLoaded;
        }
        else
        {
            header.Loaded -= OnHeaderLoaded;
            header.ClearValue(UIElement.RenderTransformProperty);
            header.ClearValue(Panel.ZIndexProperty);
        }
    }

    private static void OnHeaderLoaded(object sender, RoutedEventArgs e)
    {
        if (FindViewer((DependencyObject)sender) is { } viewer) UpdatePinnedHeaders(viewer);
    }

    private static ScrollViewer? FindViewer(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollViewer viewer) return viewer;
        }
        return null;
    }

    /// <summary>Moves every pinned header of <paramref name="viewer"/> to where "sticky" puts it.</summary>
    public static void UpdatePinnedHeaders(ScrollViewer viewer)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        if (viewer.Content is not Visual content) return;
        var headers = new List<FrameworkElement>();
        Collect(content, headers);
        if (headers.Count == 0) return;
        // Natural positions (without the current shift), top to bottom.
        var placed = headers
            .Select(h => (Header: h, Top: NaturalTop(h, viewer)))
            .OrderBy(p => p.Top)
            .ToList();
        for (var i = 0; i < placed.Count; i++)
        {
            var (header, top) = placed[i];
            var nextTop = i + 1 < placed.Count ? placed[i + 1].Top : double.PositiveInfinity;
            var shift = StickyShift(top, header.ActualHeight, nextTop);
            if (header.RenderTransform is TranslateTransform translate && !translate.IsFrozen) translate.Y = shift;
        }
    }

    /// <summary>
    /// How far a header whose natural top is <paramref name="top"/> (relative to the viewport) moves down:
    /// up to the viewport's top edge, but never into the next header.
    /// </summary>
    public static double StickyShift(double top, double height, double nextTop)
    {
        if (top >= 0) return 0;
        return Math.Max(0, Math.Min(-top, nextTop - height - top));
    }

    private static double NaturalTop(FrameworkElement header, ScrollViewer viewer)
    {
        var shift = header.RenderTransform is TranslateTransform translate ? translate.Y : 0;
        return header.TransformToAncestor(viewer).Transform(new Point(0, 0)).Y - shift;
    }

    private static void Collect(DependencyObject parent, List<FrameworkElement> headers)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element && GetIsPinnedHeader(element) && element.IsVisible) headers.Add(element);
            else if (child is not ScrollViewer) Collect(child, headers);
        }
    }

    // MARK: - Horizontal wheel

    private static void OnWheelScrollsHorizontallyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer) return;
        if ((bool)e.NewValue) viewer.PreviewMouseWheel += OnHorizontalWheel;
        else viewer.PreviewMouseWheel -= OnHorizontalWheel;
    }

    private static void OnHorizontalWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        if (viewer.ScrollableWidth <= 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        viewer.ScrollToHorizontalOffset(HorizontalTarget(viewer.HorizontalOffset, viewer.ScrollableWidth, e.Delta));
        e.Handled = true;
    }

    /// <summary>The offset after a wheel turn of <paramref name="delta"/> (120 a notch, 48 DIPs a notch, as a line scroll).</summary>
    public static double HorizontalTarget(double offset, double scrollable, int delta) =>
        Math.Clamp(offset - delta / 120.0 * 48, 0, scrollable);
}

/// <summary>The scroll bar setting of Windows (Settings, Accessibility, Visual effects, Always show scrollbars).</summary>
public sealed class ScrollBarSettings : INotifyPropertyChanged
{
    /// <summary>Reads the setting. Replaced by tests.</summary>
    internal static Func<bool> Reader { get; set; } = ReadAlwaysShow;

    private bool alwaysShow = Reader();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>True when Windows asks for scroll bars that never hide.</summary>
    public bool AlwaysShow
    {
        get => alwaysShow;
        private set
        {
            if (alwaysShow == value) return;
            alwaysShow = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlwaysShow)));
        }
    }

    /// <summary>Re-reads the setting.</summary>
    public void Refresh() => AlwaysShow = Reader();

    private static bool ReadAlwaysShow()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Accessibility");
        // DynamicScrollbars = 0 means "always show"; missing means the default (hide).
        return key?.GetValue("DynamicScrollbars") is int value && value == 0;
    }
}
