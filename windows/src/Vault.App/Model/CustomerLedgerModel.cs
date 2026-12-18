using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/CustomerLedgerModel.swift.

/// <summary>
/// The customer ledger: people you deal with, what you know about them, and screenshots.
/// Stored in customers.bin and customer-files/, sealed with the vault key, apart from accounts.
/// </summary>
public sealed partial class VaultModel
{
    // MARK: Load and save

    /// <summary>
    /// Called at unlock. A missing file is an empty ledger; a file that does not open
    /// leaves the ledger null, so no edit can save over it.
    /// </summary>
    public void LoadCustomerLedger()
    {
        if (Key is not { } key)
        {
            CustomerLedger = null;
            return;
        }
        try
        {
            CustomerLedger = Store.LoadCustomers(key);
            CustomerLedgerError = null;
        }
        catch (Exception error)
        {
            CustomerLedger = null;
            CustomerLedgerError = $"Could not open the customer ledger ({error.Message}). Nothing will be saved over it.";
        }
        if (SelectedCustomerID is { } id && CustomerLedger?.Customers.Any(customer => customer.Id == id) != true)
            SelectedCustomerID = null;
        if (CustomersFilter && SelectedCustomerID is null) SelectedCustomerID = FilteredCustomers.First?.Id;
    }

    /// <summary>Called at lock: nothing about customers stays in memory.</summary>
    public void ClearCustomerLedger()
    {
        CustomerLedger = null;
        CustomerLedgerError = null;
        SelectedCustomerID = null;
        CustomerSearchText = "";
    }

    /// <summary><paramref name="removal"/> takes a backup first, whatever the time since the last one.</summary>
    public bool PersistCustomers(CustomerLedger proposed, bool removal = false) => throw new NotImplementedException();

    // MARK: Lists

    /// <summary>Sorted by name, like a contact list.</summary>
    public ValueList<Customer> Customers =>
        (CustomerLedger?.Customers ?? ValueList<Customer>.Empty)
            .OrderBy(customer => customer.DisplayName, NaturalOrder.Comparer) // localizedStandardCompare
            .ToValueList();

    public ValueList<Customer> FilteredCustomers => Customers.Filter(customer => customer.Matches(CustomerSearchText));

    public int CustomerCount => CustomerLedger?.Customers.Count ?? 0;

    public Customer? SelectedCustomer => CustomerFor(SelectedCustomerID);

    /// <summary>Swift's <c>customer(_ id:)</c>. Not named <c>Customer</c>: inside this class that name would hide the type.</summary>
    public Customer? CustomerFor(Guid? id) =>
        id is { } value ? CustomerLedger?.Customers.FirstOrDefault(customer => customer.Id == value) : null;

    // MARK: Edits

    public void AddCustomer() => throw new NotImplementedException();

    /// <summary>
    /// Applies one change to a customer and saves it right away, like account edits. Swift passes
    /// <c>(inout Customer) -> Void</c>; here the change returns the new value.
    /// </summary>
    public void EditCustomer(Guid id, Func<Customer, Customer> change) => throw new NotImplementedException();

    /// <summary>
    /// A two-way binding to one field of a stored customer, for the editor's text fields. Swift takes a
    /// <c>WritableKeyPath</c>; here it is the getter and a setter that returns the changed customer:
    /// <c>CustomerBinding(id, c => c.Notes, (c, v) => c with { Notes = v }, "")</c>.
    /// </summary>
    public ValueBinding<TValue> CustomerBinding<TValue>(Guid id, Func<Customer, TValue> get, Func<Customer, TValue, Customer> set,
        TValue fallback) => throw new NotImplementedException();

    // MARK: Alt accounts and links

    /// <summary>Adds an empty alt row and returns its id, so the editor can put the cursor in it.</summary>
    public Guid? AddCustomerAlt(Guid to) => throw new NotImplementedException();

    public void RemoveCustomerAlt(Guid altID, Guid from) => throw new NotImplementedException();

    /// <summary>
    /// Lists another customer's main Steam account as an alt of this one, named after them.
    /// The link then shows on both customers.
    /// </summary>
    public void LinkCustomer(Guid otherID, Guid to) => throw new NotImplementedException();

    /// <summary>Customers sharing a Steam account with this one, by name.</summary>
    public ValueList<Customer> LinkedCustomers(Guid of) => throw new NotImplementedException();

    /// <summary>Customers that can still be linked: they have a Steam ID and are not linked yet.</summary>
    public ValueList<Customer> LinkableCustomers(Guid id) => throw new NotImplementedException();

    /// <summary>Jumps to a linked customer. The search is cleared only if it hides them.</summary>
    public void OpenCustomer(Guid id) => throw new NotImplementedException();

    /// <summary>Deletes the customer and their screenshots for good.</summary>
    public void DeleteCustomer(Guid id) => throw new NotImplementedException();

    // MARK: Screenshots

    public void AddCustomerFiles(Guid to) => throw new NotImplementedException();

    /// <summary>
    /// Ctrl+V on a customer: images and copied files become screenshots. Text is left to the focused
    /// field. Reads <see cref="Pasteboard"/> (Swift's default argument).
    /// </summary>
    public bool PasteCustomerFiles(Guid to) => PasteCustomerFiles(Pasteboard, to);

    /// <summary>As <see cref="PasteCustomerFiles(Guid)"/>, from another pasteboard.</summary>
    public bool PasteCustomerFiles(IPasteboard pasteboard, Guid to) => throw new NotImplementedException();

    /// <summary>
    /// Writes each file as its own sealed blob, then saves the ledger that names them.
    /// If the ledger save fails, the new blobs are removed again.
    /// </summary>
    public int AttachCustomerFiles(IReadOnlyList<PastedAttachment> items, Guid to) => throw new NotImplementedException();

    public byte[]? CustomerFileData(Attachment attachment) => throw new NotImplementedException();

    public void SaveCustomerFileAs(Attachment attachment) => throw new NotImplementedException();

    public void RemoveCustomerFile(Attachment attachment, Guid from) => throw new NotImplementedException();
}
