using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct Avatar: View` in Sources/VaultApp/Views.swift. The class name, base class, constructor and
// parameters are final. To port: add Avatar.xaml (x:Class="Vault.App.Views.Avatar"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The round initials tile of an account.</summary>
public partial class Avatar : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<Avatar, Account>(nameof(Account));
    public static readonly DependencyProperty SizeProperty = Parameter<Avatar, double>(nameof(Size), Metrics.Avatar);

    public Avatar()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }
}
