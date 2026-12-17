using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;

namespace Vault.App.Design;

/// <summary>
/// An NSPopover-like panel anchored to an element: rounded, raised, closed by a click outside it or by
/// Escape, and focus returns to the anchor afterwards. The Mac draws an arrow toward the anchor; Windows
/// flyouts do not, and neither does this one.
/// </summary>
public sealed class Popover
{
    private readonly Popup popup;
    private readonly FrameworkElement anchor;

    private Popover(FrameworkElement anchor, UIElement content, PlacementMode placement, Thickness padding)
    {
        this.anchor = anchor;
        var surface = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = padding,
            Child = content,
        };
        surface.SetResourceReference(Border.BackgroundProperty, "PopoverBackgroundBrush");
        surface.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        // The shadow sits on a background-only sibling, so the content keeps ClearType.
        var shadow = new Border { CornerRadius = new CornerRadius(10) };
        shadow.SetResourceReference(Border.BackgroundProperty, "PopoverBackgroundBrush");
        shadow.SetResourceReference(UIElement.EffectProperty, "PopupShadow");
        var root = new Grid { Margin = new Thickness(ShadowRoom, ShadowRoom / 2, ShadowRoom, ShadowRoom * 1.5) };
        _ = root.Children.Add(shadow);
        _ = root.Children.Add(surface);
        UiFonts.ApplyWindowDefaults(root);
        root.SetResourceReference(TextElement.ForegroundProperty, "LabelPrimaryBrush");
        popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = placement,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = Motion.AnimationsEnabled ? PopupAnimation.Fade : PopupAnimation.None,
            Child = root,
            // The shadow room is part of the popup; offset it so the surface lines up with the anchor.
            HorizontalOffset = -ShadowRoom,
            VerticalOffset = placement == PlacementMode.Top ? ShadowRoom * 1.5 : -ShadowRoom / 2 + 4,
        };
        root.PreviewKeyDown += OnKeyDown;
        popup.Closed += (_, _) =>
        {
            Closed?.Invoke(this, EventArgs.Empty);
            if (anchor.IsVisible && anchor.Focusable) _ = anchor.Focus();
        };
    }

    /// <summary>Room around the surface for its shadow.</summary>
    private const double ShadowRoom = 12;

    /// <summary>Raised once, after the popover closed for any reason.</summary>
    public event EventHandler? Closed;

    /// <summary>True while it is shown.</summary>
    public bool IsOpen => popup.IsOpen;

    /// <summary>The panel content.</summary>
    public UIElement Content => ((Border)((Grid)popup.Child).Children[1]).Child;

    /// <summary>Opens <paramref name="content"/> below (or beside) <paramref name="anchor"/> and moves keyboard focus into it.</summary>
    public static Popover Show(FrameworkElement anchor, UIElement content, PlacementMode placement = PlacementMode.Bottom, Thickness? padding = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(content);
        var popover = new Popover(anchor, content, placement, padding ?? new Thickness(12));
        popover.popup.IsOpen = true;
        _ = content.Dispatcher.BeginInvoke(() => content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)), System.Windows.Threading.DispatcherPriority.Input);
        return popover;
    }

    /// <summary>Closes it (nothing happens when it is already closed).</summary>
    public void Close() => popup.IsOpen = false;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    /// <summary>The anchor the popover hangs from.</summary>
    public FrameworkElement Anchor => anchor;
}
