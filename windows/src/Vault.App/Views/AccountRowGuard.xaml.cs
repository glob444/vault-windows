using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountRowGuard: View` in Sources/VaultApp/SteamGuardClock.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountRowGuard.xaml (x:Class="Vault.App.Views.AccountRowGuard"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The Guard code and countdown ring of an account row. Observes the Guard clock (<c>Model.GuardClock</c>), so only it refreshes every second.</summary>
public partial class AccountRowGuard : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountRowGuard, Account>(nameof(Account));
    public static readonly DependencyProperty CopiedProperty = Parameter<AccountRowGuard, bool>(nameof(Copied), false);
    public static readonly DependencyProperty HideCodeProperty = Parameter<AccountRowGuard, bool>(nameof(HideCode), false);

    public AccountRowGuard()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public bool Copied
    {
        get => (bool)GetValue(CopiedProperty);
        set => SetValue(CopiedProperty, value);
    }

    public bool HideCode
    {
        get => (bool)GetValue(HideCodeProperty);
        set => SetValue(HideCodeProperty, value);
    }
}
