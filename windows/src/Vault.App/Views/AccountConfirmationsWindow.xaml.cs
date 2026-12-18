using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountConfirmationsWindow: View` in Sources/VaultApp/ConfirmationsView.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountConfirmationsWindow.xaml (x:Class="Vault.App.Views.AccountConfirmationsWindow"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The content of the Confirmations window of one account (<c>openWindow(WindowID.Confirmations, accountID)</c>).</summary>
public partial class AccountConfirmationsWindow : VaultView
{
    public AccountConfirmationsWindow(Guid accountID)
    {
        AccountID = accountID;
    }

    public Guid AccountID { get; }
}
