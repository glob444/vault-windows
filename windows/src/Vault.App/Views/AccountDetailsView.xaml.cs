using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountDetailsView: View` in Sources/VaultApp/UtilitiesView.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountDetailsView.xaml (x:Class="Vault.App.Views.AccountDetailsView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The details of one account: header, tab bar and the selected tab (information, utilities, history).</summary>
public partial class AccountDetailsView : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountDetailsView, Account>(nameof(Account));

    public AccountDetailsView()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }
}
