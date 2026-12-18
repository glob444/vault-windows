using System.Globalization;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct CustomerList: View` in Sources/VaultApp/CustomerLedgerViews.swift. The search field is the
// kit's SearchField (card fill, radius 7, height 26, .ui(12), magnifying glass and a clear button), with
// the Swift placeholder.

/// <summary>The customer list with its search field (the list column while the Customers filter is on).</summary>
public partial class CustomerList : VaultView
{
    public CustomerList()
    {
        InitializeComponent();
        Rows = SyncedList(() => Model.FilteredCustomers, customer => customer.Id);
    }

    public KeyedList<Guid, Customer> Rows { get; }

    public bool HasLedger => Model.CustomerLedger is not null;

    public string CountText => Model.FilteredCustomers.Count.ToString(CultureInfo.InvariantCulture);

    public string HeaderAccessibleName => "Customer ledger, " + CountText;

    public bool ShowsError => Model.CustomerLedgerError is not null;

    public bool ShowsEmpty => !ShowsError && Model.FilteredCustomers.IsEmpty;

    public bool ShowsList => !ShowsError && !Model.FilteredCustomers.IsEmpty;

    public bool NoCustomers => Model.CustomerCount == 0;

    public string EmptySymbol => NoCustomers ? "person.crop.rectangle.stack" : "magnifyingglass";

    public string EmptyTitle => NoCustomers ? "No customers yet" : "Nothing matches";

    private void NewCustomerClicked(object sender, RoutedEventArgs e) => Model.AddCustomer();
}
