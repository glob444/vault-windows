using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `private struct CustomerEditor: View` in Sources/VaultApp/CustomerLedgerViews.swift. LedgerRow is written
// out in the XAML (a DockPanel: the 104-point label left, the actions right, the field in between) and in the row
// views CustomerFieldRow, CustomerAltRow and CustomerAttachmentRow, which are the bodies of Swift's ForEach loops.
// The text fields write through the model as Swift's bindings do: name, Steam, Discord, tags and notes through
// model.customerBinding, the field, alt and caption rows through model.editCustomer.

/// <summary>The editor of one stored customer. Made again for every customer, as Swift's <c>.id(customer.id)</c>.</summary>
internal sealed partial class CustomerEditor : VaultView
{
    private static readonly ValueList<string> Presets = Customer.DetailPresets;

    private ValueBinding<string>? nameBinding;
    private ValueBinding<string>? steamBinding;
    private ValueBinding<string>? discordBinding;
    private ValueBinding<string>? tagsBinding;
    private ValueBinding<string>? notesBinding;
    private ValueList<Customer> linkable = ValueList<Customer>.Empty;

    public CustomerEditor(Guid id)
    {
        CustomerID = id;
        PasteAction = pasteboard => Model.PasteCustomerFiles(pasteboard, CustomerID);
        RemoveFileAction = ConfirmRemoveFile;
        SteamFormats = SyncedList(() => SteamFormatTexts, text => text);
        Fields = SyncedList(() => Customer?.Fields ?? ValueList<Field>.Empty, field => field.Id);
        Alts = SyncedList(() => Customer?.Alts ?? ValueList<AltAccount>.Empty, alt => alt.Id);
        Linked = SyncedList(() => HasCustomer ? Model.LinkedCustomers(CustomerID) : ValueList<Customer>.Empty, other => other.Id);
        Attachments = SyncedList(() => Customer?.Attachments ?? ValueList<Attachment>.Empty, attachment => attachment.Id);
        InitializeComponent();
    }

    public Guid CustomerID { get; }

    /// <summary><c>model.customer(id)</c>.</summary>
    public Customer? Customer => Model.CustomerFor(CustomerID);

    public bool HasCustomer => Customer is not null;

    // MARK: Header

    /// <summary><c>model.customerBinding(id, \.name, default: "")</c>.</summary>
    public string CustomerName
    {
        get => Customer?.Name ?? "";
        set => (nameBinding ??= Model.CustomerBinding(CustomerID, c => c.Name, (c, v) => c with { Name = v }, "")).Value = value;
    }

    /// <summary>"Added {date, abbreviated} · edited {relative, named}".</summary>
    public string DatesText => Customer is { } customer
        ? $"Added {AccountDateText.Abbreviated(customer.CreatedAt)} · edited {AccountDateText.RelativeNamed(customer.UpdatedAt, DateTimeOffset.Now)}"
        : "";

    // MARK: Details

    public string Steam
    {
        get => Customer?.Steam ?? "";
        set => (steamBinding ??= Model.CustomerBinding(CustomerID, c => c.Steam, (c, v) => c with { Steam = v }, "")).Value = value;
    }

    public string Discord
    {
        get => Customer?.Discord ?? "";
        set => (discordBinding ??= Model.CustomerBinding(CustomerID, c => c.Discord, (c, v) => c with { Discord = v }, "")).Value = value;
    }

    public string Tags
    {
        get => Customer?.Tags ?? "";
        set => (tagsBinding ??= Model.CustomerBinding(CustomerID, c => c.Tags, (c, v) => c with { Tags = v }, "")).Value = value;
    }

    public bool HasSteam => Steam.Length != 0;

    public bool HasSteamProfile => Customer?.SteamProfileURL is not null;

    public bool HasDiscord => Discord.Length != 0;

    public KeyedList<string, string> SteamFormats { get; }

    public bool HasSteamFormats => SteamFormats.Count != 0;

    /// <summary>
    /// The typed Steam ID in its other forms (SteamID64, STEAM_0:…, [U:1:…]), without the one that was typed
    /// (compared ignoring case and surrounding whitespace). Empty when the text is not a Steam ID.
    /// </summary>
    internal static ValueList<string> FormatTexts(string typed)
    {
        if (SteamIdentity.Id64(typed, bareAccountNumber: true) is not { } id64 || SteamIdentity.Formats(id64) is not { } formats)
            return ValueList<string>.Empty;
        var trimmed = typed.TrimmingWhitespaceAndNewlines();
        return new[] { id64.ToString(CultureInfo.InvariantCulture), formats.Steam2, formats.Steam3 }
            .Where(text => !string.Equals(text, trimmed, StringComparison.OrdinalIgnoreCase))
            .ToValueList();
    }

    private ValueList<string> SteamFormatTexts => FormatTexts(Steam);

    public KeyedList<Guid, Field> Fields { get; }

    public ValueList<string> DetailPresets => Presets;

    // MARK: Alt accounts

    public KeyedList<Guid, AltAccount> Alts { get; }

    public KeyedList<Guid, Customer> Linked { get; }

    public bool HasAlts => Alts.Count != 0;

    public bool HasLinked => Linked.Count != 0;

    /// <summary><c>model.linkableCustomers(for: id)</c>, the same list object while it does not change (it is a menu's ItemsSource).</summary>
    public ValueList<Customer> Linkable
    {
        get
        {
            var fresh = HasCustomer ? Model.LinkableCustomers(CustomerID) : ValueList<Customer>.Empty;
            if (fresh != linkable) linkable = fresh;
            return linkable;
        }
    }

    public bool HasLinkable => !Linkable.IsEmpty;

    /// <summary>VStack(spacing: 8): the linked list is 8 below the alts card when there is one.</summary>
    public Thickness LinkedMargin => new(0, HasAlts ? 8 : 0, 0, 0);

    /// <summary>The buttons row: 8 below whatever is above it, plus its own .padding(.top, 2).</summary>
    public Thickness AltButtonsMargin => new(0, (HasAlts || HasLinked ? 8 : 0) + 2, 0, 0);

    // MARK: Context and files

    public string Notes
    {
        get => Customer?.Notes ?? "";
        set => (notesBinding ??= Model.CustomerBinding(CustomerID, c => c.Notes, (c, v) => c with { Notes = v }, "")).Value = value;
    }

    public bool HasNotes => Notes.Length != 0;

    public KeyedList<Guid, Attachment> Attachments { get; }

    /// <summary>The paste catcher's action: Ctrl+V adds copied images and files to this customer.</summary>
    public Func<IPasteboard, bool> PasteAction { get; }

    /// <summary>Asks before removing a file (each attachment row calls it with its own attachment).</summary>
    public Action<Attachment> RemoveFileAction { get; }

    /// <summary>Swift's <c>isImage</c>: the file name ends in a picture extension.</summary>
    internal static bool IsImage(string name) =>
        Exporter.SplitPathExtension(name).Extension.ToLowerInvariant() is "png" or "jpg" or "jpeg" or "gif" or "heic" or "webp" or "tiff" or "bmp";

    // MARK: Lifetime

    protected override void OnAppear()
    {
        // .onAppear { if customer.name.isEmpty { nameFocused = true } }
        if (Customer is { Name.Length: 0 })
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => _ = NameField.Focus()));
    }

    // MARK: Actions

    private void CopySteamClicked(object sender, RoutedEventArgs e) => Model.CopyText(Steam);

    private void OpenSteamClicked(object sender, RoutedEventArgs e)
    {
        if (Customer?.SteamProfileURL is { } url) _ = Shell.OpenInDefaultBrowserAsync(url);
    }

    private void CopyFormatClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is KeyedRow<string, string> row) Model.CopyText(row.Value);
    }

    private void CopyDiscordClicked(object sender, RoutedEventArgs e) => Model.CopyText(Discord);

    private void AddDetailClicked(object sender, RoutedEventArgs e)
    {
        if ((e.OriginalSource as MenuItem)?.DataContext is not string label) return;
        Model.EditCustomer(CustomerID, c => c with { Fields = c.Fields.Add(new Field { Label = label, Value = "" }) });
    }

    private void AddAltClicked(object sender, RoutedEventArgs e)
    {
        var added = Model.AddCustomerAlt(CustomerID);
        // DispatchQueue.main.async { focusedAlt = new }: after the new row is on screen.
        if (added is { } id) _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FocusAlt(id)));
    }

    private void FocusAlt(Guid id)
    {
        foreach (var row in Descendants<CustomerAltRow>(AltsList))
        {
            if (row.Alt?.Id == id)
            {
                row.FocusSteam();
                return;
            }
        }
    }

    private void LinkCustomerClicked(object sender, RoutedEventArgs e)
    {
        if ((e.OriginalSource as MenuItem)?.DataContext is Customer other) Model.LinkCustomer(other.Id, CustomerID);
    }

    private void LinkedClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is KeyedRow<Guid, Customer> row) Model.OpenCustomer(row.Value.Id);
    }

    private void AddFileClicked(object sender, RoutedEventArgs e) => Model.AddCustomerFiles(CustomerID);

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (Customer is not { } customer) return;
        var count = customer.Attachments.Count;
        var message = string.Create(CultureInfo.InvariantCulture,
            $"Their details, context and {count} screenshot{(count == 1 ? "" : "s")} or files are removed for good.");
        var id = CustomerID;
        var owner = OwnerWindow;
        _ = StartTask(async dismiss => _ = await Alerts.Show(owner, $"Delete {customer.DisplayName}?", message,
            [AlertButton.Destructive("Delete customer", () => Model.DeleteCustomer(id)), AlertButton.Cancel()], dismiss));
    }

    /// <summary>Swift's <c>removingFile</c> dialog: removes exactly the attachment whose button was clicked.</summary>
    private void ConfirmRemoveFile(Attachment file)
    {
        var name = file.Label.Length != 0 ? file.Label : file.Filename;
        var id = CustomerID;
        var owner = OwnerWindow;
        _ = StartTask(async dismiss => _ = await Alerts.Show(owner, $"Remove {name}?", "The file is deleted for good. Use Save… first to keep a copy.",
            [AlertButton.Destructive("Remove", () => Model.RemoveCustomerFile(file, id)), AlertButton.Cancel()], dismiss));
    }

    // MARK: Helpers

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
