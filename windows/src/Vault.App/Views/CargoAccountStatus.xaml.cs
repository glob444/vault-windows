using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct CargoAccountStatus: View` in Sources/VaultApp/CargoSettingsPane.swift. The class name, base class, constructor and
// parameters are final. To port: add CargoAccountStatus.xaml (x:Class="Vault.App.Views.CargoAccountStatus"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>One account's Cargo grant status. Observes the service.</summary>
public partial class CargoAccountStatus : VaultView
{
    public static readonly DependencyProperty ServiceProperty = Parameter<CargoAccountStatus, CargoGrantService>(nameof(Service));
    public static readonly DependencyProperty AccountProperty = Parameter<CargoAccountStatus, Account>(nameof(Account));

    public CargoAccountStatus()
    {
    }

    public CargoGrantService? Service
    {
        get => (CargoGrantService?)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }
}
