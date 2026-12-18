using System.Globalization;
using Vault.App.Design;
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
    public bool PersistCustomers(CustomerLedger proposed, bool removal = false)
    {
        if (Key is not { } key || CustomerLedger is not { } current) return false;
        if (proposed == current) return true;
        try
        {
            Store.SaveCustomers(proposed, key, forceBackup: removal);
            CustomerLedger = proposed;
            return true;
        }
        catch (Exception error)
        {
            ErrorMessage = "Could not save the customer ledger: " + error.Message;
            return false;
        }
    }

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

    public void AddCustomer()
    {
        if (!Unlocked || CustomerLedger is not { } ledger) return;
        var customer = new Customer { Name = "" };
        ledger = ledger with { Customers = ledger.Customers.Add(customer) };
        if (!PersistCustomers(ledger)) return;
        CustomerSearchText = "";
        SelectedCustomerID = customer.Id;
    }

    /// <summary>
    /// Applies one change to a customer and saves it right away, like account edits. Swift passes
    /// <c>(inout Customer) -> Void</c>; here the change returns the new value.
    /// </summary>
    public void EditCustomer(Guid id, Func<Customer, Customer> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (CustomerLedger is not { } ledger) return;
        var i = ledger.Customers.FirstIndex(candidate => candidate.Id == id);
        if (i < 0) return;
        var stored = ledger.Customers[i];
        var customer = change(stored);
        if (customer == stored) return;
        var removesDetail = customer.Fields.Count < stored.Fields.Count || customer.Alts.Count < stored.Alts.Count;
        customer = customer with { UpdatedAt = DateTimeOffset.UtcNow };
        ledger = ledger with { Customers = ledger.Customers.SetItem(i, customer) };
        _ = PersistCustomers(ledger, removal: removesDetail);
    }

    /// <summary>
    /// A two-way binding to one field of a stored customer, for the editor's text fields. Swift takes a
    /// <c>WritableKeyPath</c>; here it is the getter and a setter that returns the changed customer:
    /// <c>CustomerBinding(id, c => c.Notes, (c, v) => c with { Notes = v }, "")</c>.
    /// </summary>
    public ValueBinding<TValue> CustomerBinding<TValue>(Guid id, Func<Customer, TValue> get, Func<Customer, TValue, Customer> set,
        TValue fallback)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        return new ValueBinding<TValue>(
            () => CustomerFor(id) is { } customer ? get(customer) : fallback,
            value => EditCustomer(id, customer => set(customer, value)));
    }

    // MARK: Alt accounts and links

    /// <summary>Adds an empty alt row and returns its id, so the editor can put the cursor in it.</summary>
    public Guid? AddCustomerAlt(Guid to)
    {
        if (CustomerFor(to) is null) return null;
        var alt = new AltAccount();
        EditCustomer(to, customer => customer with { Alts = customer.Alts.Add(alt) });
        return CustomerFor(to)?.Alts.Any(candidate => candidate.Id == alt.Id) == true ? alt.Id : null;
    }

    public void RemoveCustomerAlt(Guid altID, Guid from) =>
        EditCustomer(from, customer => customer with { Alts = customer.Alts.RemoveAll(alt => alt.Id == altID) });

    /// <summary>
    /// Lists another customer's main Steam account as an alt of this one, named after them.
    /// The link then shows on both customers.
    /// </summary>
    public void LinkCustomer(Guid otherID, Guid to)
    {
        if (otherID == to || CustomerFor(otherID) is not { } other) return;
        var steam = other.Steam.TrimmingWhitespaceAndNewlines();
        if (SteamIdentity.Keys(steam, bareAccountNumber: true).IsEmpty) return;
        EditCustomer(to, customer => customer with { Alts = customer.Alts.Add(new AltAccount { Note = other.DisplayName, Steam = steam }) });
    }

    /// <summary>Customers sharing a Steam account with this one, by name.</summary>
    public ValueList<Customer> LinkedCustomers(Guid of) =>
        (CustomerLedger?.LinkedCustomers(of) ?? ValueList<Customer>.Empty)
            .OrderBy(customer => customer.DisplayName, NaturalOrder.Comparer) // localizedStandardCompare
            .ToValueList();

    /// <summary>Customers that can still be linked: they have a Steam ID and are not linked yet.</summary>
    public ValueList<Customer> LinkableCustomers(Guid id)
    {
        var linked = LinkedCustomers(id).Select(customer => customer.Id).ToHashSet();
        return Customers.Filter(customer =>
            customer.Id != id && !linked.Contains(customer.Id)
                && !SteamIdentity.Keys(customer.Steam, bareAccountNumber: true).IsEmpty);
    }

    /// <summary>Jumps to a linked customer. The search is cleared only if it hides them.</summary>
    public void OpenCustomer(Guid id)
    {
        if (CustomerFor(id) is null) return;
        if (!FilteredCustomers.Any(customer => customer.Id == id)) CustomerSearchText = "";
        SelectedCustomerID = id;
    }

    /// <summary>Deletes the customer and their screenshots for good.</summary>
    public void DeleteCustomer(Guid id)
    {
        if (CustomerLedger is not { } ledger) return;
        var i = ledger.Customers.FirstIndex(candidate => candidate.Id == id);
        if (i < 0) return;
        var removed = ledger.Customers[i];
        ledger = ledger with { Customers = ledger.Customers.RemoveAt(i) };
        if (!PersistCustomers(ledger, removal: true)) return;
        foreach (var attachment in removed.Attachments) TryDeleteCustomerFile(attachment.Id);
        if (SelectedCustomerID == id) SelectedCustomerID = FilteredCustomers.First?.Id;
        StatusMessage = $"Deleted {removed.DisplayName}";
    }

    /// <summary><c>try? store.deleteCustomerFile(id: id)</c>.</summary>
    private void TryDeleteCustomerFile(Guid id)
    {
        try { Store.DeleteCustomerFile(id); }
        catch (Exception error) when (IsFileError(error))
        {
        }
    }

    // MARK: Screenshots

    public void AddCustomerFiles(Guid to)
    {
        Windows.Activate();
        var urls = FileDialogs.Open(PanelOwner(), new OpenFileOptions
        {
            Title = "Add screenshots or files",
            CanChooseFiles = true,
            CanChooseDirectories = false,
            AllowsMultipleSelection = true,
        });
        if (urls.Count == 0) return;
        var items = new List<PastedAttachment>();
        foreach (var url in urls)
        {
            try
            {
                items.Add(new PastedAttachment(LastPathComponent(url), VaultStore.ReadFile(url)));
            }
            catch (Exception error) when (IsFileError(error))
            {
                ErrorMessage = $"Could not attach {LastPathComponent(url)}: {error.Message}";
            }
        }
        _ = AttachCustomerFiles(items, to);
    }

    /// <summary>
    /// Ctrl+V on a customer: images and copied files become screenshots. Text is left to the focused
    /// field. Reads <see cref="Pasteboard"/> (Swift's default argument).
    /// </summary>
    public bool PasteCustomerFiles(Guid to) => PasteCustomerFiles(Pasteboard, to);

    /// <summary>As <see cref="PasteCustomerFiles(Guid)"/>, from another pasteboard.</summary>
    public bool PasteCustomerFiles(IPasteboard pasteboard, Guid to)
    {
        if (!Unlocked || CustomerLedger is null) return false;
        var items = PastedAttachment.Read(pasteboard);
        if (items.Count == 0) return false;
        _ = AttachCustomerFiles(items, to);
        return true;
    }

    /// <summary>
    /// Writes each file as its own sealed blob, then saves the ledger that names them.
    /// If the ledger save fails, the new blobs are removed again.
    /// </summary>
    public int AttachCustomerFiles(IReadOnlyList<PastedAttachment> items, Guid to)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (Key is not { } key || CustomerLedger is not { } ledger) return 0;
        var i = ledger.Customers.FirstIndex(candidate => candidate.Id == to);
        if (i < 0) return 0;
        var written = new List<Attachment>();
        foreach (var item in items)
        {
            var attachment = new Attachment
            {
                Filename = item.Filename,
                Label = Exporter.SplitPathExtension(item.Filename).Base,
                ByteCount = item.Data.Length,
            };
            try
            {
                Store.SaveCustomerFile(item.Data, attachment.Id, key);
                written.Add(attachment);
            }
            catch (Exception error)
            {
                ErrorMessage = $"Could not attach {item.Filename}: {error.Message}";
            }
        }
        if (written.Count == 0) return 0;
        var customer = ledger.Customers[i];
        customer = customer with { Attachments = customer.Attachments.AddRange(written), UpdatedAt = DateTimeOffset.UtcNow };
        ledger = ledger with { Customers = ledger.Customers.SetItem(i, customer) };
        if (!PersistCustomers(ledger))
        {
            foreach (var attachment in written) TryDeleteCustomerFile(attachment.Id);
            return 0;
        }
        StatusMessage = written.Count == 1
            ? $"Attached {written[0].Filename}"
            : string.Create(CultureInfo.InvariantCulture, $"Attached {written.Count} files");
        return written.Count;
    }

    public byte[]? CustomerFileData(Attachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (Key is not { } key) return null;
        try { return Store.LoadCustomerFile(attachment.Id, key); }
        catch (Exception error) when (IsFileError(error) || error is VaultStoreError)
        {
            return null;
        }
    }

    public void SaveCustomerFileAs(Attachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (CustomerFileData(attachment) is not { } data)
        {
            ErrorMessage = $"Could not read {attachment.Filename}";
            return;
        }
        Windows.Activate();
        if (FileDialogs.Save(PanelOwner(), new SaveFileOptions { FileName = attachment.Filename }) is not { } url) return;
        try
        {
            // data.write(to: url, options: [.atomic]); the helper is in VaultModel.Attachments.cs.
            WriteFileAtomically(data, url);
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
        }
    }

    public void RemoveCustomerFile(Attachment attachment, Guid from)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (CustomerLedger is not { } ledger) return;
        var i = ledger.Customers.FirstIndex(candidate => candidate.Id == from);
        if (i < 0) return;
        var customer = ledger.Customers[i];
        customer = customer with
        {
            Attachments = customer.Attachments.RemoveAll(candidate => candidate.Id == attachment.Id),
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        ledger = ledger with { Customers = ledger.Customers.SetItem(i, customer) };
        if (!PersistCustomers(ledger, removal: true)) return;
        TryDeleteCustomerFile(attachment.Id);
    }
}
