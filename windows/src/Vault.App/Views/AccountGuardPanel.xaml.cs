using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountGuardPanel: View` in Sources/VaultApp/SteamGuardClock.swift.

/// <summary>The large Guard code panel of the account details. Observes the Guard clock.</summary>
public partial class AccountGuardPanel : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountGuardPanel, Account>(nameof(Account));

    public AccountGuardPanel()
    {
        InitializeComponent();
        // Swift: @ObservedObject var clock.
        Observe(() => Model.GuardClock);
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    /// <summary>Swift: <c>clock.code(for: account) ?? "—"</c>.</summary>
    public string Code => (Account is { } account ? Model.GuardClock.Code(account) : null) ?? "—";

    public int SecondsRemaining => Model.GuardClock.SecondsRemaining;
}
