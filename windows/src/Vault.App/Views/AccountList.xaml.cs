using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct AccountList: View` in Sources/VaultApp/Views.swift. The class name, base class, constructor and
// parameters are final. To port: add AccountList.xaml (x:Class="Vault.App.Views.AccountList"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The account list with its search field, sections and rows; also the content of the tray popover.</summary>
public partial class AccountList : VaultView
{
    public static readonly DependencyProperty ShowAddProperty = Parameter<AccountList, bool>(nameof(ShowAdd), false, twoWay: true);
    public static readonly DependencyProperty PinsSectionHeadersProperty = Parameter<AccountList, bool>(nameof(PinsSectionHeaders), true);
    public static readonly DependencyProperty AllowsReorderProperty = Parameter<AccountList, bool>(nameof(AllowsReorder), true);
    public static readonly DependencyProperty InPopoverProperty = Parameter<AccountList, bool>(nameof(InPopover), false);

    public AccountList()
    {
    }

    public bool ShowAdd
    {
        get => (bool)GetValue(ShowAddProperty);
        set => SetValue(ShowAddProperty, value);
    }

    public bool PinsSectionHeaders
    {
        get => (bool)GetValue(PinsSectionHeadersProperty);
        set => SetValue(PinsSectionHeadersProperty, value);
    }

    public bool AllowsReorder
    {
        get => (bool)GetValue(AllowsReorderProperty);
        set => SetValue(AllowsReorderProperty, value);
    }

    public bool InPopover
    {
        get => (bool)GetValue(InPopoverProperty);
        set => SetValue(InPopoverProperty, value);
    }
}
