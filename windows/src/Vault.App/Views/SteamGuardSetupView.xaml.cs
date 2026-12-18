using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct SteamGuardSetupView: View` in Sources/VaultApp/SteamGuardSetupView.swift. The class name, base class, constructor and
// parameters are final. To port: add SteamGuardSetupView.xaml (x:Class="Vault.App.Views.SteamGuardSetupView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The sheet that walks through adding a Steam Guard authenticator. Observes the service.</summary>
public partial class SteamGuardSetupView : VaultView
{
    public SteamGuardSetupView(SteamGuardSetupService service, Guid accountID)
    {
        Service = service;
        AccountID = accountID;
    }

    public SteamGuardSetupService Service { get; }

    public Guid AccountID { get; }
}
