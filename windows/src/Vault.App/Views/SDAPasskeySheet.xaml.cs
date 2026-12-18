using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct SDAPasskeySheet: View` in Sources/VaultApp/Sheets.swift. The class name, base class, constructor and
// parameters are final. To port: add SDAPasskeySheet.xaml (x:Class="Vault.App.Views.SDAPasskeySheet"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Asks for the passkey of an encrypted SDA store, then imports it.</summary>
public partial class SDAPasskeySheet : VaultView
{
    public SDAPasskeySheet(SDAStore store)
    {
        Store = store;
    }

    public SDAStore Store { get; }
}
