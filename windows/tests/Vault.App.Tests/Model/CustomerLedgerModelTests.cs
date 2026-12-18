using System.IO;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.Core;
using ListFilter = Vault.App.VaultModel.ListFilter;

namespace Vault.App.Tests.Model;

// Port of Tests/VaultAppTests/CustomerLedgerModelTests.swift.
[Collection(WpfCollection.Name)]
public sealed class CustomerLedgerModelTests
{
    /// <summary>Swift's <c>withModel</c>: a saved vault with one account in <c>&lt;root&gt;\store</c>, and its unlocked model.</summary>
    private static void WithModel(Action<VaultModel, VaultStore, SymmetricKey> body) => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var document = new VaultDocument { Accounts = [new Account { DisplayName = "Bot", Login = "bot", Password = "pw" }] };
        store.Save(document, key);
        // A Swift SymmetricKey is a value: the model gets its own copy, which it erases when it locks.
        using var model = new VaultModel(store, new SymmetricKey(key.Span), document, Path.Combine(root.Path, "inbox"));
        body(model, store, key);
    });

    [Fact]
    public void TestAddEditAndDeleteSaveToDisk() => WithModel((model, store, key) =>
    {
        Assert.Equal(0, model.CustomerCount);
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var id = model.SelectedCustomerID.Value;
        model.CustomerBinding(id, customer => customer.Name, (customer, value) => customer with { Name = value }, "").Value = "Alice";
        model.CustomerBinding(id, customer => customer.Notes, (customer, value) => customer with { Notes = value }, "").Value = "Bought 40 keys";
        model.EditCustomer(id, customer => customer with { Fields = customer.Fields.Add(new Field { Label = "Telegram", Value = "@alice" }) });

        var saved = store.LoadCustomers(key).Customers;
        Assert.Equal(["Alice"], saved.Select(customer => customer.Name));
        Assert.Equal("Bought 40 keys", saved[0].Notes);
        Assert.Equal(["@alice"], saved[0].Fields.Select(field => field.Value));

        model.DeleteCustomer(id);
        Assert.Empty(store.LoadCustomers(key).Customers);
        Assert.Null(model.SelectedCustomerID);
    });

    [Fact]
    public void TestScreenshotsAreSealedAndRemovedWithTheCustomer() => WithModel((model, store, key) =>
    {
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var id = model.SelectedCustomerID.Value;
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        Assert.Equal(2, model.AttachCustomerFiles([new PastedAttachment("chat.png", png), new PastedAttachment("offer.png", [9])], id));
        var files = model.CustomerFor(id)?.Attachments;
        Assert.NotNull(files);
        Assert.Equal(["chat", "offer"], files.Select(file => file.Label));
        Assert.Equal(png, model.CustomerFileData(files[0]));
        Assert.Equal(png, store.LoadCustomerFile(files[0].Id, key));

        model.RemoveCustomerFile(files[1], id);
        Assert.Equal([files[0].Id], model.CustomerFor(id)?.Attachments.Select(file => file.Id));
        _ = Assert.ThrowsAny<Exception>(() => store.LoadCustomerFile(files[1].Id, key));

        model.DeleteCustomer(id);
        _ = Assert.ThrowsAny<Exception>(() => store.LoadCustomerFile(files[0].Id, key));
    });

    [Fact]
    public void TestAccountAttachmentCleanupLeavesCustomerFilesAlone() => WithModel((model, store, key) =>
    {
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var id = model.SelectedCustomerID.Value;
        _ = model.AttachCustomerFiles([new PastedAttachment("proof.png", [1])], id);
        var file = model.CustomerFor(id)?.Attachments.First;
        Assert.NotNull(file);
        model.PurgeOrphanBlobs();
        Assert.Equal(new byte[] { 1 }, store.LoadCustomerFile(file.Id, key));
    });

    [Fact]
    public void TestUnreadableLedgerIsNeverSavedOver() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var document = new VaultDocument { Accounts = [] };
        store.Save(document, key);
        using (var otherKey = SymmetricKey.Generate())
        {
            store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "Kept" }] }, otherKey);
        }
        var before = File.ReadAllBytes(store.CustomersURL);

        using var model = new VaultModel(store, new SymmetricKey(key.Span), document, Path.Combine(root.Path, "inbox"));
        Assert.Null(model.CustomerLedger);
        Assert.NotNull(model.CustomerLedgerError);
        model.AddCustomer();
        Assert.Equal(0, model.CustomerCount);
        Assert.Equal(before, File.ReadAllBytes(store.CustomersURL));
    });

    [Fact]
    public void TestSidebarSwitchesToTheLedgerAndBack() => WithModel((model, _, _) =>
    {
        model.AddCustomer();
        var id = model.SelectedCustomerID;
        model.SelectedCustomerID = null;
        model.ShowList(new ListFilter.Customers());
        Assert.Equal(new ListFilter.Customers(), model.CurrentListFilter);
        Assert.True(model.CustomersFilter);
        Assert.Equal(id, model.SelectedCustomerID);
        // accounts stay listed for the compact view and the system tray
        _ = Assert.Single(model.FilteredAccounts);

        model.ShowList(new ListFilter.Favorites());
        Assert.Equal(new ListFilter.Favorites(), model.CurrentListFilter);
        Assert.False(model.CustomersFilter);
    });

    [Fact]
    public void TestSearchFiltersCustomers() => WithModel((model, _, _) =>
    {
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var a = model.SelectedCustomerID.Value;
        model.EditCustomer(a, customer => customer with { Name = "Alice", Tags = "vip" });
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var b = model.SelectedCustomerID.Value;
        model.EditCustomer(b, customer => customer with { Name = "Bob", Notes = "scammer, chargeback" });
        Assert.Equal(["Alice", "Bob"], model.Customers.Select(customer => customer.Name));
        model.CustomerSearchText = "chargeback";
        Assert.Equal([b], model.FilteredCustomers.Select(customer => customer.Id));
    });

    [Fact]
    public void TestLockForgetsCustomers() => WithModel((model, _, _) =>
    {
        model.AddCustomer();
        model.CustomerSearchText = "x";
        model.Lock();
        Assert.Null(model.CustomerLedger);
        Assert.Null(model.SelectedCustomerID);
        Assert.Equal("", model.CustomerSearchText);
        Assert.Equal(0, model.CustomerCount);
    });

    /// <summary>Ctrl+V with a screenshot on the pasteboard attaches it; copied text is left to the text field.</summary>
    [Fact]
    public void TestPastedScreenshotAttachesAndTextDoesNot() => WithModel((model, store, key) =>
    {
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var id = model.SelectedCustomerID.Value;
        var pasteboard = new MemoryPasteboard();

        _ = pasteboard.ClearContents();
        _ = pasteboard.SetString("just a note");
        Assert.False(model.PasteCustomerFiles(pasteboard, id));
        Assert.Equal(0, model.CustomerFor(id)?.Attachments.Count);

        // Swift: a new NSBitmapImageRep of 4 by 4 pixels with alpha, as PNG.
        var png = PlatformPictures.Encode(new System.Windows.Media.Imaging.PngBitmapEncoder(), PlatformPictures.Source(4, 4, new uint[16]));
        _ = pasteboard.ClearContents();
        pasteboard.SetData(png, PasteboardImageFormat.Png);
        Assert.True(model.PasteCustomerFiles(pasteboard, id));

        var files = model.CustomerFor(id)?.Attachments;
        Assert.NotNull(files);
        _ = Assert.Single(files);
        Assert.StartsWith("Pasted image ", files[0].Filename, StringComparison.Ordinal);
        Assert.Equal(png, store.LoadCustomerFile(files[0].Id, key));
        Assert.Equal([files[0].Id], store.LoadCustomers(key).Customers.First?.Attachments.Select(file => file.Id));
    });

    [Fact]
    public void TestLinkingACustomerShowsOnBothAndRemovingTheAltTakesABackup() => WithModel((model, store, key) =>
    {
        ValueBinding<string> Name(Guid id) => model.CustomerBinding(id, customer => customer.Name, (customer, value) => customer with { Name = value }, "");
        ValueBinding<string> Steam(Guid id) => model.CustomerBinding(id, customer => customer.Steam, (customer, value) => customer with { Steam = value }, "");

        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var main = model.SelectedCustomerID.Value;
        Name(main).Value = "Main";
        Steam(main).Value = "76561198000000001";
        model.AddCustomer();
        Assert.NotNull(model.SelectedCustomerID);
        var alt = model.SelectedCustomerID.Value;
        Name(alt).Value = "Alt";
        Steam(alt).Value = "[U:1:22202]";

        Assert.Equal(["Alt"], model.LinkableCustomers(main).Select(customer => customer.Name));
        model.LinkCustomer(alt, main);
        Assert.Equal(["Alt"], model.CustomerFor(main)?.Alts.Select(account => account.Note));
        Assert.Equal(["Alt"], model.LinkedCustomers(main).Select(customer => customer.Name));
        Assert.Equal(["Main"], model.LinkedCustomers(alt).Select(customer => customer.Name));
        Assert.Empty(model.LinkableCustomers(main));
        Assert.Equal(["[U:1:22202]"], store.LoadCustomers(key).Customers.FirstOrDefault(customer => customer.Id == main)?.Alts.Select(account => account.Steam));

        model.CustomerSearchText = "STEAM_0:0:11101";
        Assert.Equal(new HashSet<string> { "Main", "Alt" }, model.FilteredCustomers.Select(customer => customer.Name).ToHashSet());
        model.CustomerSearchText = "Main";
        model.OpenCustomer(alt);
        Assert.Equal(alt, model.SelectedCustomerID);
        // jumping to a customer the search hides clears it
        Assert.Equal("", model.CustomerSearchText);

        var added = model.AddCustomerAlt(alt);
        Assert.NotNull(added);
        Assert.Equal([added.Value], model.CustomerFor(alt)?.Alts.Select(account => account.Id));
        int Backups()
        {
            try { return Directory.GetFileSystemEntries(store.BackupsDirectory).Count(path => Path.GetFileName(path).StartsWith("customers-", StringComparison.Ordinal)); }
            catch (IOException) { return 0; }
        }
        var before = Backups();
        model.RemoveCustomerAlt(added.Value, alt);
        Assert.Empty(model.CustomerFor(alt)?.Alts ?? [new AltAccount()]);
        // removing an alt takes a backup first
        Assert.Equal(before + 1, Backups());
    });
}
