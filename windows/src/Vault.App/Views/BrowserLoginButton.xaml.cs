using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct BrowserLoginButton: View` in Sources/VaultApp/BrowserMenu.swift. The class name, base class, constructor and
// parameters are final. To port: add BrowserLoginButton.xaml (x:Class="Vault.App.Views.BrowserLoginButton"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The one browser action most people need: open Steam's login page in this account's browser, where Vault fills the login.</summary>
public partial class BrowserLoginButton : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<BrowserLoginButton, Account>(nameof(Account));
    public static readonly DependencyProperty ProminentProperty = Parameter<BrowserLoginButton, bool>(nameof(Prominent), false);

    public BrowserLoginButton()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public bool Prominent
    {
        get => (bool)GetValue(ProminentProperty);
        set => SetValue(ProminentProperty, value);
    }
}
