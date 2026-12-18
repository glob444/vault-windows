using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct ProxySettingsPane: View` in Sources/VaultApp/ProxySettingsView.swift. The class name, base class, constructor and
// parameters are final. To port: add ProxySettingsPane.xaml (x:Class="Vault.App.Views.ProxySettingsPane"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The network settings: for the whole vault, or with <c>AccountID</c> for one account.</summary>
public partial class ProxySettingsPane : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<ProxySettingsPane, Guid?>(nameof(AccountID));

    public ProxySettingsPane()
    {
    }

    public Guid? AccountID
    {
        get => (Guid?)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }
}
