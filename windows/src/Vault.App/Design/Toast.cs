using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Vault.App.Design;

/// <summary>
/// A short notice floating at the bottom of a window that fades by itself. The Mac app shows its status
/// messages in a status line (StatusText style) and errors inline (ErrorText style); a toast is for transient
/// confirmations a screen has no line for. Announced to screen readers as a live region. One per window:
/// a new toast replaces the current one.
/// </summary>
public static class Toast
{
    /// <summary>How long a toast stays when no duration is given.</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(2.5);

    private static readonly DependencyProperty CurrentProperty = DependencyProperty.RegisterAttached(
        "CurrentToast", typeof(ToastAdorner), typeof(Toast), new FrameworkPropertyMetadata(null));

    /// <summary>Shows <paramref name="message"/> on <paramref name="window"/>. Returns false when the window has no adorner layer.</summary>
    public static bool Show(Window window, string message, TimeSpan? duration = null, string? symbol = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(message);
        if (window.Content is not UIElement root || AdornerLayer.GetAdornerLayer(root) is not { } layer) return false;
        Hide(window);
        var toast = new ToastAdorner(root, message, symbol);
        layer.Add(toast);
        window.SetValue(CurrentProperty, toast);
        toast.Announce();
        var timer = new DispatcherTimer { Interval = duration ?? DefaultDuration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(window.GetValue(CurrentProperty), toast)) Hide(window);
        };
        timer.Start();
        return true;
    }

    /// <summary>The message on screen for <paramref name="window"/>, or null.</summary>
    public static string? Current(Window window) => (window?.GetValue(CurrentProperty) as ToastAdorner)?.Message;

    /// <summary>Removes the window's toast at once.</summary>
    public static void Hide(Window window)
    {
        if (window?.GetValue(CurrentProperty) is not ToastAdorner toast) return;
        window.ClearValue(CurrentProperty);
        if (AdornerLayer.GetAdornerLayer(toast.AdornedElement) is { } layer) layer.Remove(toast);
    }

    private sealed class ToastAdorner : Adorner
    {
        private readonly Border pill;

        public ToastAdorner(UIElement adorned, string message, string? symbol) : base(adorned)
        {
            Message = message;
            IsHitTestVisible = false;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (symbol is not null)
                _ = row.Children.Add(new SymbolIcon { Symbol = symbol, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            var text = new TextBlock { Text = message, FontFamily = UiFonts.Ui, FontSize = 12, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            _ = row.Children.Add(text);
            pill = new Border { Child = row, Padding = new Thickness(14, 7, 14, 7), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), MaxWidth = 420 };
            pill.SetResourceReference(Border.BackgroundProperty, "PopoverBackgroundBrush");
            pill.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
            pill.SetResourceReference(EffectProperty, "PopupShadow");
            pill.SetResourceReference(TextElement.ForegroundProperty, "LabelPrimaryBrush");
            AutomationProperties.SetName(pill, message);
            AutomationProperties.SetLiveSetting(pill, AutomationLiveSetting.Polite);
            AddVisualChild(pill);
            if (Motion.AnimationsEnabled)
            {
                pill.Opacity = 0;
                pill.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Motion.SnappyFast) { EasingFunction = Motion.SnappyEase });
            }
        }

        public string Message { get; }

        public void Announce()
        {
            if (UIElementAutomationPeer.CreatePeerForElement(pill) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) => index == 0 ? pill : throw new ArgumentOutOfRangeException(nameof(index));

        protected override Size MeasureOverride(Size constraint)
        {
            pill.Measure(AdornedElement.RenderSize);
            return AdornedElement.RenderSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = AdornedElement.RenderSize;
            var desired = pill.DesiredSize;
            pill.Arrange(new Rect((size.Width - desired.Width) / 2, size.Height - desired.Height - 20, desired.Width, desired.Height));
            return finalSize;
        }
    }
}
