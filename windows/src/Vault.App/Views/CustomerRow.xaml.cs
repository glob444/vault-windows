using System.Globalization;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `private struct CustomerRow: View` in Sources/VaultApp/CustomerLedgerViews.swift. The whole row is a
// kit RowButton (the RowHighlight fills, hover and selection), which also makes it a button for the keyboard and
// screen readers, as Swift's .accessibilityAddTraits(.isButton) does.

/// <summary>One customer in the ledger list.</summary>
internal sealed partial class CustomerRow : VaultView
{
    public static readonly DependencyProperty CustomerProperty = Parameter<CustomerRow, Customer>(nameof(Customer));

    public CustomerRow()
    {
        InitializeComponent();
    }

    public Customer? Customer
    {
        get => (Customer?)GetValue(CustomerProperty);
        set => SetValue(CustomerProperty, value);
    }

    public bool IsSelected => Customer is { } customer && Model.SelectedCustomerID == customer.Id;

    public bool IsUnnamed => ModelText.TrimmingWhitespaces(Customer?.Name ?? "").Length == 0;

    public string Subtitle
    {
        get
        {
            if (Customer is not { } customer) return "";
            var tags = customer.TagList;
            if (!tags.IsEmpty) return string.Join(" · ", tags);
            foreach (var value in new[] { customer.Discord, customer.Steam })
            {
                var trimmed = ModelText.TrimmingWhitespaces(value);
                if (trimmed.Length != 0) return trimmed;
            }
            return "No details yet";
        }
    }

    public int FileCount => Customer?.Attachments.Count ?? 0;

    public bool HasFiles => FileCount > 0;

    public string FilesCountText => FileCount.ToString(CultureInfo.InvariantCulture);

    public string FilesHelp => string.Create(CultureInfo.InvariantCulture, $"{FileCount} screenshot{(FileCount == 1 ? "" : "s")} or files");

    /// <summary>The row read as one element (Swift's <c>.accessibilityElement(children: .combine)</c>).</summary>
    public string AccessibleName => Customer is null ? "" : HasFiles ? $"{Customer.DisplayName}, {Subtitle}, {FilesHelp}" : $"{Customer.DisplayName}, {Subtitle}";

    private void RowClicked(object sender, RoutedEventArgs e)
    {
        if (Customer is { } customer) Model.SelectedCustomerID = customer.Id;
    }
}
