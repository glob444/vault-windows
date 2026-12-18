using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct SteamGuardSetupButton: View` in Sources/VaultApp/SteamGuardSetupView.swift.

/// <summary>Starts adding a Steam Guard authenticator to an account.</summary>
public partial class SteamGuardSetupButton : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<SteamGuardSetupButton, Account>(nameof(Account));

    public SteamGuardSetupButton()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public string Title => Account?.SteamGuardSetup is null ? "Add SDA / Steam Guard" : "Resume SDA setup";

    /// <summary>Swift: <c>.disabled(!model.unlocked || !canStart || model.guardSetupPresentation != nil)</c>.</summary>
    public bool IsActionEnabled => Model.Unlocked && CanStart && Model.GuardSetupPresentation is null;

    private bool CanStart
    {
        get
        {
            if (Account is not { } account) return false;
            var (login, password) = account.SignupCredentials;
            return BrowserPagePolicy.ValidAccountName(login) && password.Length != 0 && !account.Archived && account.GuardSecrets is null;
        }
    }

    private void SetupClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.GuardSetup.Start(account.Id);
    }
}
