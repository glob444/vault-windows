using System.Windows;

namespace Vault.App.Views;

// Port of `struct LockedView: View` in Sources/VaultApp/Views.swift.

/// <summary>What every window shows while the vault is locked.</summary>
public partial class LockedView : VaultView
{
    public LockedView()
    {
        InitializeComponent();
    }

    private void UnlockClicked(object sender, RoutedEventArgs e) => Model.Unlock();

    private void RecoverClicked(object sender, RoutedEventArgs e) => Model.BeginRecovery();
}
