using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct VaultSettingsView: View` in Sources/VaultApp/SettingsView.swift. The class name, base class, constructor and
// parameters are final. To port: add VaultSettingsView.xaml (x:Class="Vault.App.Views.VaultSettingsView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The content of the Settings window.</summary>
public partial class VaultSettingsView : VaultView
{
    public VaultSettingsView()
    {
    }

    /// <summary>Swift's <c>enum Page: String</c>; raw values are the names with a lower-case first letter.</summary>
    public enum Page { Security, General, Browser, Network, Cargo }
}
