using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct BrowserMenu: View` in Sources/VaultApp/BrowserMenu.swift. The class name, base class, constructor and
// parameters are final. To port: add BrowserMenu.xaml (x:Class="Vault.App.Views.BrowserMenu"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Every other browser page and browser tool, kept out of the way.</summary>
public partial class BrowserMenu : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<BrowserMenu, Account>(nameof(Account));

    public BrowserMenu()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    /// <summary>Shows the model's error message, if any, as an alert (Swift's <c>static func showErrorIfNeeded(_:)</c>).</summary>
    public static void ShowErrorIfNeeded(VaultModel model) => throw new NotImplementedException();
}
