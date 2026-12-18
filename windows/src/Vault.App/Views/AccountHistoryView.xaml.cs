using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountHistoryView: View` in Sources/VaultApp/HistoryView.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountHistoryView.xaml (x:Class="Vault.App.Views.AccountHistoryView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The History tab of an account.</summary>
public partial class AccountHistoryView : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountHistoryView, Account>(nameof(Account));

    public AccountHistoryView()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }
}
