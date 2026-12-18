using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountEditor: View` in Sources/VaultApp/AccountEditor.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountEditor.xaml (x:Class="Vault.App.Views.AccountEditor"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The Account information tab: every field of the account, saved as it is typed. <c>Account</c> is the starting value (Swift's <c>@State var account</c>); <c>Tabs</c> is the details tab bar, drawn under this editor's header.</summary>
public partial class AccountEditor : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountEditor, Account>(nameof(Account));
    public static readonly DependencyProperty TabsProperty = Parameter<AccountEditor, object>(nameof(Tabs));

    public AccountEditor()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public object? Tabs
    {
        get => (object?)GetValue(TabsProperty);
        set => SetValue(TabsProperty, value);
    }
}
