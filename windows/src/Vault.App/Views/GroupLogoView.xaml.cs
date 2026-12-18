using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct GroupLogoView: View` in Sources/VaultApp/SidebarDrag.swift.

/// <summary>A group's logo (its SVG) or its color dot.</summary>
public partial class GroupLogoView : AppView
{
    public static readonly DependencyProperty GroupProperty = Parameter<GroupLogoView, Group>(nameof(Group));
    public static readonly DependencyProperty SizeProperty = Parameter<GroupLogoView, double>(nameof(Size), 16.0);

    public GroupLogoView()
    {
        InitializeComponent();
    }

    public Group? Group
    {
        get => (Group?)GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    /// <summary>Swift: <c>if let svg = group?.logoSVG, let image = GroupLogoCache.image(for: svg)</c>.</summary>
    public ImageSource? Logo => Group?.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;

    public bool HasLogo => Logo is not null;

    protected override void OnRefresh()
    {
        // group.map { Color(hex: $0.colorHex) } ?? Color(nsColor: .systemGray). The gray is a resource reference, so
        // it follows the theme.
        if (Group is { } group) DotFill.Fill = GroupBrushes.For(group.ColorHex);
        else DotFill.SetResourceReference(Shape.FillProperty, "GrayBrush");
    }
}
