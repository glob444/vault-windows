using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>Where a drop would land relative to the row under the pointer (SidebarDrag.Indicator).</summary>
public enum DropPlacement
{
    Before,
    After,
    Into,
}

/// <summary>SidebarDrag.Indicator: a line before or after the row with this key, or the row highlighted.</summary>
public readonly record struct DropIndicator(DropPlacement Placement, string Key);

/// <summary>What the screen's resolver sees: the dragged item, the row's target and key, and which half the pointer is in.</summary>
public readonly record struct DropQuery(object Item, object? Target, string Key, bool After);

/// <summary>A drop the resolver accepts: the indicator to show and what to do on drop.</summary>
public sealed record DropResolution(DropIndicator Indicator, Action Perform);

/// <summary>
/// The kit side of SidebarDrag.swift: one controller per list (set <see cref="ControllerProperty"/> on the list;
/// it is inherited). Rows get <see cref="DragItemProperty"/> to be draggable and <see cref="DropKeyProperty"/> to be
/// drop targets. The screen supplies <see cref="Resolve"/> (SidebarDropDelegate.resolve: account on account, group
/// on section…). The clipboard data is an empty marker of a private format, so other apps can read nothing; the
/// dragged item stays in <see cref="Item"/>. Lines are accent capsules 2 high, inset 10, 1 outside the row; an
/// "into" drop sets <see cref="IsDropIntoProperty"/> on the row for its template to highlight.
/// </summary>
public sealed class DragReorder : ObservableObject
{
    /// <summary>The private marker format (local.vault.sidebar-item).</summary>
    public const string DataFormat = "local.vault.sidebar-item";

    private object? item;
    private DropIndicator? indicator;
    private FrameworkElement? indicatorElement;

    /// <summary>The account or group being dragged.</summary>
    public object? Item { get => item; private set => SetProperty(ref item, value); }

    /// <summary>Where the drop would land.</summary>
    public DropIndicator? Indicator { get => indicator; private set => SetProperty(ref indicator, value); }

    /// <summary>model.canReorder: when false nothing drags and nothing accepts drops.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>The screen's rules; null rejects every drop.</summary>
    public Func<DropQuery, DropResolution?>? Resolve { get; set; }

    /// <summary>The empty marker payload of the private format.</summary>
    public static DataObject MarkerData() => new(DataFormat, Array.Empty<byte>());

    public static bool HasMarker(IDataObject data) => data is not null && data.GetDataPresent(DataFormat);

    /// <summary><c>info.location.y > height / 2</c>.</summary>
    public static bool IsAfter(double y, double height) => y > height / 2;

    /// <summary>SidebarDrag.provider(for:): remembers the item and clears the indicator.</summary>
    public void Begin(object dragged)
    {
        Item = dragged ?? throw new ArgumentNullException(nameof(dragged));
        SetIndicator(null, null);
    }

    /// <summary>SidebarDrag.finish().</summary>
    public void Finish()
    {
        Item = null;
        SetIndicator(null, null);
    }

    /// <summary>validateDrop + resolve: the resolution for a pointer at <paramref name="y"/> over a row, or null.</summary>
    public DropResolution? ResolveAt(object? target, string key, double y, double height)
    {
        if (!IsEnabled || Item is not { } dragged || Resolve is not { } resolve) return null;
        return resolve(new DropQuery(dragged, target, key, IsAfter(y, height)));
    }

    /// <summary>dropUpdated: shows the indicator; returns whether the drop is allowed.</summary>
    public bool Update(object? target, string key, double y, double height, FrameworkElement? element = null)
    {
        var resolved = ResolveAt(target, key, y, height);
        if (Indicator != resolved?.Indicator) SetIndicator(resolved?.Indicator, element);
        return resolved is not null;
    }

    /// <summary>dropExited: clears the indicator only when it belongs to this row (the next row may have set its own).</summary>
    public void Exit(string key)
    {
        if (Indicator is { } current && current.Key == key) SetIndicator(null, null);
    }

    /// <summary>performDrop: finishes the drag and runs the resolution. Returns false when nothing was dropped.</summary>
    public bool Perform(object? target, string key, double y, double height)
    {
        var resolved = ResolveAt(target, key, y, height);
        Finish();
        if (resolved is null) return false;
        resolved.Perform();
        return true;
    }

    /// <summary>GroupDraftDropDelegate.dropEntered: moves <paramref name="dragging"/> to the place of <paramref name="over"/> in a live list.</summary>
    public static bool LiveMove<T>(IList<T> list, T? dragging, T? over)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (dragging is null || over is null || EqualityComparer<T>.Default.Equals(dragging, over)) return false;
        var from = list.IndexOf(dragging);
        var to = list.IndexOf(over);
        if (from < 0 || to < 0) return false;
        // groups.move(fromOffsets: [from], toOffset: to > from ? to + 1 : to) leaves the item at index `to`.
        if (list is ObservableCollection<T> observable)
        {
            observable.Move(from, to);
            return true;
        }
        var value = list[from];
        list.RemoveAt(from);
        list.Insert(to, value);
        return true;
    }

    private void SetIndicator(DropIndicator? value, FrameworkElement? element)
    {
        if (indicatorElement is not null) Show(indicatorElement, null);
        Indicator = value;
        indicatorElement = value is null ? null : element;
        if (indicatorElement is not null) Show(indicatorElement, value);
    }

    private static void Show(FrameworkElement element, DropIndicator? value)
    {
        element.SetValue(IsDropIntoPropertyKey, value?.Placement == DropPlacement.Into);
        var lines = DropLines.For(element, create: value is { Placement: not DropPlacement.Into });
        lines?.Show(value?.Placement);
    }

    // ---------------- Attached wiring ----------------

    public static readonly DependencyProperty ControllerProperty = DependencyProperty.RegisterAttached(
        "Controller", typeof(DragReorder), typeof(DragReorder), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static DragReorder? GetController(DependencyObject element) => (DragReorder?)element.GetValue(ControllerProperty);
    public static void SetController(DependencyObject element, DragReorder? value) => element.SetValue(ControllerProperty, value);

    /// <summary>The item this row drags (an account or group id). Unset: the row only accepts drops.</summary>
    public static readonly DependencyProperty DragItemProperty = DependencyProperty.RegisterAttached(
        "DragItem", typeof(object), typeof(DragReorder), new FrameworkPropertyMetadata(null, OnDragItemChanged));

    public static object? GetDragItem(DependencyObject element) => element.GetValue(DragItemProperty);
    public static void SetDragItem(DependencyObject element, object? value) => element.SetValue(DragItemProperty, value);

    /// <summary>The row's indicator key; setting it makes the row a drop target.</summary>
    public static readonly DependencyProperty DropKeyProperty = DependencyProperty.RegisterAttached(
        "DropKey", typeof(string), typeof(DragReorder), new FrameworkPropertyMetadata(null, OnDropKeyChanged));

    public static string? GetDropKey(DependencyObject element) => (string?)element.GetValue(DropKeyProperty);
    public static void SetDropKey(DependencyObject element, string? value) => element.SetValue(DropKeyProperty, value);

    /// <summary>The target passed to the resolver (the row's DataContext when unset).</summary>
    public static readonly DependencyProperty DropTargetProperty = DependencyProperty.RegisterAttached(
        "DropTarget", typeof(object), typeof(DragReorder), new FrameworkPropertyMetadata(null));

    public static object? GetDropTarget(DependencyObject element) => element.GetValue(DropTargetProperty);
    public static void SetDropTarget(DependencyObject element, object? value) => element.SetValue(DropTargetProperty, value);

    private static readonly DependencyPropertyKey IsDropIntoPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsDropInto", typeof(bool), typeof(DragReorder), new FrameworkPropertyMetadata(false));

    /// <summary>True while a drop would go into this row (Swift fills the header with accent 20 %).</summary>
    public static readonly DependencyProperty IsDropIntoProperty = IsDropIntoPropertyKey.DependencyProperty;

    public static bool GetIsDropInto(DependencyObject element) => (bool)element.GetValue(IsDropIntoProperty);

    private static readonly DependencyProperty PressPointProperty = DependencyProperty.RegisterAttached(
        "PressPoint", typeof(Point?), typeof(DragReorder), new FrameworkPropertyMetadata(null));

    private static void OnDragItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.PreviewMouseLeftButtonDown -= OnPress;
        element.PreviewMouseMove -= OnMove;
        element.PreviewMouseLeftButtonUp -= OnRelease;
        if (e.NewValue is null) return;
        element.PreviewMouseLeftButtonDown += OnPress;
        element.PreviewMouseMove += OnMove;
        element.PreviewMouseLeftButtonUp += OnRelease;
    }

    private static void OnPress(object sender, MouseButtonEventArgs e) =>
        ((UIElement)sender).SetValue(PressPointProperty, e.GetPosition((UIElement)sender));

    private static void OnRelease(object sender, MouseButtonEventArgs e) => ((UIElement)sender).ClearValue(PressPointProperty);

    private static void OnMove(object sender, MouseEventArgs e)
    {
        var element = (UIElement)sender;
        if (e.LeftButton != MouseButtonState.Pressed || element.GetValue(PressPointProperty) is not Point start) return;
        var now = e.GetPosition(element);
        if (!ExceedsDragThreshold(start, now)) return;
        element.ClearValue(PressPointProperty);
        if (GetController(element) is not { IsEnabled: true } controller || GetDragItem(element) is not { } dragged) return;
        controller.Begin(dragged);
        try
        {
            _ = DragDrop.DoDragDrop(element, MarkerData(), DragDropEffects.Move);
        }
        finally
        {
            controller.Finish();
        }
    }

    /// <summary>Windows' drag threshold (SM_CXDRAG / SM_CYDRAG).</summary>
    internal static bool ExceedsDragThreshold(Point start, Point now) =>
        Math.Abs(now.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance
        || Math.Abs(now.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private static void OnDropKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.DragEnter -= OnDragOver;
        element.DragOver -= OnDragOver;
        element.DragLeave -= OnDragLeave;
        element.Drop -= OnDrop;
        if (e.NewValue is null)
        {
            element.ClearValue(UIElement.AllowDropProperty);
            return;
        }
        element.AllowDrop = true;
        element.DragEnter += OnDragOver;
        element.DragOver += OnDragOver;
        element.DragLeave += OnDragLeave;
        element.Drop += OnDrop;
    }

    private static object? TargetOf(FrameworkElement element) =>
        element.ReadLocalValue(DropTargetProperty) == DependencyProperty.UnsetValue ? element.DataContext : GetDropTarget(element);

    private static void OnDragOver(object sender, DragEventArgs e)
    {
        var element = (FrameworkElement)sender;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!HasMarker(e.Data) || GetController(element) is not { } controller || GetDropKey(element) is not { } key) return;
        if (controller.Update(TargetOf(element), key, e.GetPosition(element).Y, element.ActualHeight, element))
            e.Effects = DragDropEffects.Move;
    }

    private static void OnDragLeave(object sender, DragEventArgs e)
    {
        var element = (FrameworkElement)sender;
        // Moving between the row's own children also raises DragLeave: only a real exit counts.
        var point = e.GetPosition(element);
        if (point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight) return;
        if (GetController(element) is { } controller && GetDropKey(element) is { } key) controller.Exit(key);
    }

    private static void OnDrop(object sender, DragEventArgs e)
    {
        var element = (FrameworkElement)sender;
        e.Handled = true;
        if (!HasMarker(e.Data) || GetController(element) is not { } controller || GetDropKey(element) is not { } key) return;
        var dropped = controller.Perform(TargetOf(element), key, e.GetPosition(element).Y, element.ActualHeight);
        e.Effects = dropped ? DragDropEffects.Move : DragDropEffects.None;
    }

    /// <summary>DropLine: the accent capsules above and below a row.</summary>
    private sealed class DropLines : Adorner
    {
        private static readonly DependencyProperty AdornerProperty = DependencyProperty.RegisterAttached(
            "DropLinesAdorner", typeof(DropLines), typeof(DropLines), new FrameworkPropertyMetadata(null));

        private DropPlacement? placement;

        private DropLines(UIElement adorned) : base(adorned) => IsHitTestVisible = false;

        public static DropLines? For(FrameworkElement element, bool create)
        {
            if (element.GetValue(AdornerProperty) is DropLines existing) return existing;
            if (!create || AdornerLayer.GetAdornerLayer(element) is not { } layer) return null;
            var lines = new DropLines(element);
            layer.Add(lines);
            element.SetValue(AdornerProperty, lines);
            return lines;
        }

        public void Show(DropPlacement? value)
        {
            placement = value;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (placement is not (DropPlacement.Before or DropPlacement.After)) return;
            if (((FrameworkElement)AdornedElement).TryFindResource("AccentBrush") is not Brush accent) return;
            var size = AdornedElement.RenderSize;
            var width = Math.Max(0, size.Width - 20);
            // Capsule 2 high centered on the edge: DropLine().offset(y: ∓1).
            var y = placement == DropPlacement.Before ? -1 : size.Height - 1;
            drawingContext.DrawRoundedRectangle(accent, null, new Rect(10, y, width, 2), 1, 1);
        }
    }
}
