using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct CargoAccountActions: View` in Sources/VaultApp/CargoSettingsPane.swift. The class name, base class, constructor and
// parameters are final. To port: add CargoAccountActions.xaml (x:Class="Vault.App.Views.CargoAccountActions"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Grant and revoke buttons for some accounts. Observes the service.</summary>
public partial class CargoAccountActions : VaultView
{
    public static readonly DependencyProperty ServiceProperty = Parameter<CargoAccountActions, CargoGrantService>(nameof(Service));
    public static readonly DependencyProperty IdsProperty = Parameter<CargoAccountActions, ValueList<Guid>>(nameof(Ids));

    public CargoAccountActions()
    {
    }

    public CargoGrantService? Service
    {
        get => (CargoGrantService?)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }

    public ValueList<Guid>? Ids
    {
        get => (ValueList<Guid>?)GetValue(IdsProperty);
        set => SetValue(IdsProperty, value);
    }
}
