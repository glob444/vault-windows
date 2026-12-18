using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct CustomerDetailsPane: View` in Sources/VaultApp/CustomerLedgerViews.swift. Swift's
// `CustomerEditor(id:).id(customer.id)` makes a fresh editor (with fresh focus and dialog state) for every customer;
// here the pane puts a new CustomerEditor into its host whenever the selected customer's id changes.

/// <summary>The details column of the selected customer.</summary>
public partial class CustomerDetailsPane : VaultView
{
    public CustomerDetailsPane()
    {
        OnChange(() => SelectedID, (_, id) => ShowEditor(id), initial: true);
        InitializeComponent();
    }

    /// <summary>The id of <c>model.selectedCustomer</c>: set only when that customer exists.</summary>
    private Guid? SelectedID => Model.SelectedCustomer?.Id;

    public bool HasSelection => SelectedID is not null;

    public string EmptyTitle => Model.CustomerCount == 0 ? "Add your first customer with +" : "Pick a customer";

    /// <summary>The editor on screen, for tests.</summary>
    internal CustomerEditor? Editor => EditorHost.Content as CustomerEditor;

    private void ShowEditor(Guid? id)
    {
        if (Editor is { } shown && shown.CustomerID == id) return;
        EditorHost.Content = id is { } value ? new CustomerEditor(value) : null;
    }
}
