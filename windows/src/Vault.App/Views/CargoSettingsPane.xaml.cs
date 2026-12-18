using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct CargoSettingsPane: View` in Sources/VaultApp/CargoSettingsPane.swift. The class name, base class, constructor and
// parameters are final. To port: add CargoSettingsPane.xaml (x:Class="Vault.App.Views.CargoSettingsPane"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The Cargo page of Settings. Observes the service.</summary>
public partial class CargoSettingsPane : VaultView
{
    public static readonly DependencyProperty ServiceProperty = Parameter<CargoSettingsPane, CargoGrantService>(nameof(Service));

    public CargoSettingsPane()
    {
    }

    public CargoGrantService? Service
    {
        get => (CargoGrantService?)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }
}
