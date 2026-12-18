using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountGuardPanel: View` in Sources/VaultApp/SteamGuardClock.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountGuardPanel.xaml (x:Class="Vault.App.Views.AccountGuardPanel"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The large Guard code panel of the account details. Observes the Guard clock.</summary>
public partial class AccountGuardPanel : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountGuardPanel, Account>(nameof(Account));

    public AccountGuardPanel()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }
}
