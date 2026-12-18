using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of the body of `ForEach(customer.fields) { field in … }` in CustomerEditor.details
// (Sources/VaultApp/CustomerLedgerViews.swift), with its `fieldBinding(_:)`.

/// <summary>One custom detail of a customer: label, value, Copy and remove.</summary>
internal sealed partial class CustomerFieldRow : VaultView
{
    public static readonly DependencyProperty CustomerIDProperty = Parameter<CustomerFieldRow, Guid>(nameof(CustomerID));
    public static readonly DependencyProperty FieldProperty = Parameter<CustomerFieldRow, Field>(nameof(Field));

    public CustomerFieldRow()
    {
        InitializeComponent();
    }

    public Guid CustomerID
    {
        get => (Guid)GetValue(CustomerIDProperty);
        set => SetValue(CustomerIDProperty, value);
    }

    public Field? Field
    {
        get => (Field?)GetValue(FieldProperty);
        set => SetValue(FieldProperty, value);
    }

    public string Label => Field?.Label ?? "";

    /// <summary>
    /// <c>fieldBinding(field.id)</c>: reads the stored field, writes through <c>model.editCustomer</c>.
    /// </summary>
    public string Value
    {
        get => Field is { } shown ? Model.CustomerFor(CustomerID)?.Fields.FirstOrDefault(f => f.Id == shown.Id)?.Value ?? "" : "";
        set
        {
            if (Field is not { } shown) return;
            var fieldID = shown.Id;
            Model.EditCustomer(CustomerID, c => c with { Fields = c.Fields.Replace(f => f.Id == fieldID, f => f with { Value = value }) });
        }
    }

    public bool HasValue => (Field?.Value ?? "").Length != 0;

    public string RemoveHelp => $"Remove {Label}";

    private void CopyClicked(object sender, RoutedEventArgs e)
    {
        if (Field is { } field) Model.CopyText(field.Value);
    }

    private void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (Field is not { } field) return;
        var fieldID = field.Id;
        Model.EditCustomer(CustomerID, c => c with { Fields = c.Fields.RemoveAll(f => f.Id == fieldID) });
    }
}
