using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Vault.App.Design;

/// <summary>
/// SwiftUI animations. <c>withAnimation(.snappy(duration: 0.22))</c> is <see cref="Snappy"/>; the groups
/// editor's <c>.snappy(duration: 0.18)</c> is <see cref="SnappyFast"/>. Every helper here honours the
/// Windows setting "Animation effects" (off: values jump, as with Reduce Motion on the Mac).
/// </summary>
public static class Motion
{
    public static readonly Duration Snappy = new(TimeSpan.FromSeconds(0.22));
    public static readonly Duration SnappyFast = new(TimeSpan.FromSeconds(0.18));

    /// <summary>The curve of a snappy spring: fast start, no overshoot.</summary>
    public static IEasingFunction SnappyEase { get; } = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });

    /// <summary>False when Windows asks apps not to animate. Replaced by tests.</summary>
    internal static Func<bool> AnimationsEnabledProvider { get; set; } = () => SystemParameters.ClientAreaAnimation;

    /// <summary>True when animations should run.</summary>
    public static bool AnimationsEnabled => AnimationsEnabledProvider();

    /// <summary>
    /// Animates a double property to <paramref name="to"/> with the snappy curve, or sets it at once when
    /// animations are off. The animation holds its end value and is replaced by the next call.
    /// </summary>
    public static void To(UIElement element, DependencyProperty property, double to, Duration? duration = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!AnimationsEnabled)
        {
            element.BeginAnimation(property, null);
            element.SetValue(property, to);
            return;
        }
        var animation = new DoubleAnimation(to, duration ?? Snappy) { EasingFunction = SnappyEase };
        animation.Freeze();
        element.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// The angle an element is turned by (around its center), animated with the snappy fast curve when it
    /// changes on a loaded element (the disclosure chevron). Set it from a template trigger.
    /// </summary>
    public static readonly DependencyProperty RotationProperty = DependencyProperty.RegisterAttached(
        "Rotation", typeof(double), typeof(Motion), new FrameworkPropertyMetadata(0.0, OnRotationChanged));

    public static double GetRotation(DependencyObject element) => (double)element.GetValue(RotationProperty);
    public static void SetRotation(DependencyObject element, double value) => element.SetValue(RotationProperty, value);

    private static void OnRotationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        if (element.RenderTransform is not RotateTransform turn || turn.IsFrozen)
        {
            turn = new RotateTransform();
            element.RenderTransform = turn;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var to = (double)e.NewValue;
        if (!AnimationsEnabled || element is FrameworkElement { IsLoaded: false })
        {
            turn.BeginAnimation(RotateTransform.AngleProperty, null);
            turn.Angle = to;
            return;
        }
        var animation = new DoubleAnimation(to, SnappyFast) { EasingFunction = SnappyEase };
        animation.Freeze();
        turn.BeginAnimation(RotateTransform.AngleProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
