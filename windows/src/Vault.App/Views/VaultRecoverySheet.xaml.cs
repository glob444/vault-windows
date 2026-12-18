using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct VaultRecoverySheet: View` in Sources/VaultApp/VaultRecoverySheet.swift. The class name, base class, constructor and
// parameters are final. To port: add VaultRecoverySheet.xaml (x:Class="Vault.App.Views.VaultRecoverySheet"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Restores the vault from an encrypted archive, or resets it.</summary>
public partial class VaultRecoverySheet : VaultView
{
    public VaultRecoverySheet(bool initialReset = false, ArchiveRestore? archive = null)
    {
        InitialReset = initialReset;
        Archive = archive;
    }

    public bool InitialReset { get; }

    public ArchiveRestore? Archive { get; }
}
