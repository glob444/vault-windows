using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct FooterBar: View` in Sources/VaultApp/Views.swift. The class name, base class, constructor and
// parameters are final. To port: add FooterBar.xaml (x:Class="Vault.App.Views.FooterBar"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The bar under the account list: status text, lock, settings and the expand button.</summary>
public partial class FooterBar : VaultView
{
    public static readonly DependencyProperty ShowOpenProperty = Parameter<FooterBar, bool>(nameof(ShowOpen), false);

    public FooterBar()
    {
    }

    public bool ShowOpen
    {
        get => (bool)GetValue(ShowOpenProperty);
        set => SetValue(ShowOpenProperty, value);
    }
}
