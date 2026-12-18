using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct SteamGuardSetupButton: View` in Sources/VaultApp/SteamGuardSetupView.swift. The class name, base class, constructor and
// parameters are final. To port: add SteamGuardSetupButton.xaml (x:Class="Vault.App.Views.SteamGuardSetupButton"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Starts adding a Steam Guard authenticator to an account.</summary>
public partial class SteamGuardSetupButton : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<SteamGuardSetupButton, Account>(nameof(Account));

    public SteamGuardSetupButton()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }
}
