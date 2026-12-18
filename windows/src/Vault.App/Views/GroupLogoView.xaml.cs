using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct GroupLogoView: View` in Sources/VaultApp/SidebarDrag.swift. The class name, base class, constructor and
// parameters are final. To port: add GroupLogoView.xaml (x:Class="Vault.App.Views.GroupLogoView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>A group's logo (its SVG) or its color dot.</summary>
public partial class GroupLogoView : AppView
{
    public static readonly DependencyProperty GroupProperty = Parameter<GroupLogoView, Group>(nameof(Group));
    public static readonly DependencyProperty SizeProperty = Parameter<GroupLogoView, double>(nameof(Size), 16.0);

    public GroupLogoView()
    {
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
}
