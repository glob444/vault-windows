using System.IO;
using System.Windows;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ExportSheet: View` in Sources/VaultApp/Sheets.swift (lines 6-198).

/// <summary>The export sheet.</summary>
public partial class ExportSheet : VaultView
{
    /// <summary>Swift's <c>enum Mode</c>, with the segment titles.</summary>
    public enum Mode { Quick, Readable, Encrypted }

    public static IReadOnlyList<SettingsChoice<Mode>> Modes { get; } =
    [
        new(Mode.Quick, "Quick info"),
        new(Mode.Readable, "Full folder"),
        new(Mode.Encrypted, "Encrypted archive"),
    ];

    private static readonly ValueSet<QuickExportField> MaFileOnly = [QuickExportField.MaFile];

    private const string AllScope = "all";
    private const string SelectedScope = "selected";
    private const string GroupScopePrefix = "group:";

    private string scope = AllScope;
    private Mode mode = Mode.Quick;
    private ValueSet<QuickExportField> fields = [QuickExportField.Login, QuickExportField.Password];
    private string passphrase = "";
    private string passphrase2 = "";
    private bool includeAttachments = true;
    private string? destination;
    private string? result;
    private bool failed;

    public ExportSheet()
    {
        InitializeComponent();
        ScopeRows = SyncedList(ScopeOptions, option => option.Key);
        FieldRows = SyncedList(FieldOptions, option => option.Field);
        DriveRows = SyncedList(DriveOptions, option => option.Path);
        OnChange(() => CurrentMode, () => Result = null);
        OnChange(() => Fields, () => Result = null);
        OnChange(() => Scope, () => Result = null);
    }

    /// <summary><c>NSOpenPanel</c>; a test puts in a stand-in that returns a folder.</summary>
    internal Func<Window?, OpenFileOptions, IReadOnlyList<string>> OpenPanel { get; set; } = FileDialogs.Open;

    // MARK: State

    /// <summary>Swift's <c>Scope</c>: "all", "selected" or "group:&lt;UUID&gt;".</summary>
    public string Scope
    {
        get => scope;
        set => SetState(ref scope, value ?? AllScope);
    }

    public Mode CurrentMode
    {
        get => mode;
        set => SetState(ref mode, value);
    }

    public ValueSet<QuickExportField> Fields
    {
        get => fields;
        private set => SetState(ref fields, value);
    }

    public string Passphrase
    {
        get => passphrase;
        set => SetState(ref passphrase, value ?? "");
    }

    public string Passphrase2
    {
        get => passphrase2;
        set => SetState(ref passphrase2, value ?? "");
    }

    public bool IncludeAttachments
    {
        get => includeAttachments;
        set => SetState(ref includeAttachments, value);
    }

    public string? Destination
    {
        get => destination;
        private set => SetState(ref destination, value);
    }

    public string? Result
    {
        get => result;
        private set => SetState(ref result, value);
    }

    public bool Failed
    {
        get => failed;
        private set => SetState(ref failed, value);
    }

    public KeyedList<string, ExportScopeOption> ScopeRows { get; }

    public KeyedList<QuickExportField, ExportFieldOption> FieldRows { get; }

    public KeyedList<string, ExportDriveOption> DriveRows { get; }

    // MARK: Computed

    public IReadOnlyList<SettingsChoice<Mode>> ModeOptions => Modes;

    private bool Encrypted => CurrentMode == Mode.Encrypted;

    public bool IsQuick => CurrentMode == Mode.Quick;

    public bool IsFull => CurrentMode != Mode.Quick;

    public bool IsEncrypted => Encrypted;

    public string FormatNote => Encrypted
        ? "One .vaultexport file protected by a passphrase."
        : "Complete account details and maFiles in a readable folder. Not encrypted.";

    public string QuickNote => Fields.Equals(MaFileOnly)
        ? "Separate maFiles containing each account’s complete saved Steam Guard data."
        : "Only checked fields in a text file per account. Selected maFiles include the complete saved Steam Guard data.";

    public string DestinationText
    {
        get
        {
            if (Destination is not { } path) return "Choose a folder or drive";
            var volume = Model.VolumeName(path);
            var last = LastPathComponent(path);
            return volume == last ? path : $"{volume} — {last}";
        }
    }

    public bool HasDestination => Destination is not null;

    public bool HasDrives => DriveRows.Count != 0;

    public bool HasResult => Result is not null;

    private ValueList<Account> ChosenAccounts
    {
        get
        {
            if (Scope == AllScope) return Model.Accounts;
            if (Scope == SelectedScope) return Model.Selected is { } selected ? [selected] : ValueList<Account>.Empty;
            var id = SwiftUuid.Parse(Scope[GroupScopePrefix.Length..]);
            return Model.Accounts.Filter(account => account.GroupID == id);
        }
    }

    /// <summary><c>canExport</c>.</summary>
    public bool CanExport =>
        Model.Unlocked && Destination is not null && !ChosenAccounts.IsEmpty && (CurrentMode != Mode.Quick || !Fields.IsEmpty)
        && (!Encrypted || (Passphrase.Length != 0 && Passphrase == Passphrase2));

    /// <summary><c>canCopy</c>.</summary>
    public bool CanCopy
    {
        get
        {
            if (!Model.Unlocked) return false;
            var chosen = Fields;
            return ChosenAccounts.Any(account => chosen.Any(item => item.Value(account) is not null));
        }
    }

    // MARK: Lists

    private IEnumerable<ExportScopeOption> ScopeOptions()
    {
        yield return new ExportScopeOption(AllScope, $"All ({Model.Accounts.Count})");
        if (Model.Selected is { } selected) yield return new ExportScopeOption(SelectedScope, $"Selected: {selected.DisplayName}");
        foreach (var group in Model.Groups)
        {
            var count = Model.Accounts.Count(account => account.GroupID == group.Id);
            yield return new ExportScopeOption(GroupScopePrefix + group.Id.UuidString(), $"{group.Name} ({count})");
        }
    }

    private IEnumerable<ExportFieldOption> FieldOptions()
    {
        var chosen = ChosenAccounts;
        foreach (var field in SwiftEnum.AllCases<QuickExportField>())
            yield return new ExportFieldOption(field, field.Title(), Availability(field, chosen), Fields.Contains(field));
    }

    private IEnumerable<ExportDriveOption> DriveOptions() =>
        Model.ExternalVolumes.Select(volume => new ExportDriveOption(volume, Model.VolumeName(volume)));

    private static string Availability(QuickExportField field, ValueList<Account> chosen)
    {
        var available = chosen.Count(account => field.Value(account) is not null);
        if (chosen.Count == 1) return available == 1 ? "Saved" : "Not saved";
        return $"Saved for {available} of {chosen.Count} accounts";
    }

    /// <summary>
    /// Swift's <c>URL.lastPathComponent</c>: the last name of the path; a drive root ("E:\") has no name, and,
    /// as Swift's "/" for the root, gives the path itself.
    /// </summary>
    internal static string LastPathComponent(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return name.Length == 0 ? path : name;
    }

    // MARK: Lifetime

    protected override void OnAppear()
    {
        var volumes = Model.ExternalVolumes;
        Destination = volumes.IsEmpty ? null : volumes[0];
        if (Model.Selected is not null) Scope = SelectedScope;
    }

    // MARK: Actions

    private void SetFields(params QuickExportField[] chosen) => Fields = chosen.ToValueSet();

    private void CopySelected()
    {
        if (!CanCopy) return;
        try
        {
            var text = Exporter.QuickInfoClipboard(ChosenAccounts, Fields);
            Model.CopyText(text);
            Failed = false;
            Result = "Copied selected items";
        }
        catch (ExportError error)
        {
            Failed = true;
            Result = error.Message;
        }
    }

    private void Choose()
    {
        var chosen = OpenPanel(OwnerWindow, new OpenFileOptions
        {
            CanChooseDirectories = true,
            CanChooseFiles = false,
            OkLabel = "Export here",
        });
        if (chosen.Count != 0) Destination = chosen[0];
    }

    private void Run()
    {
        if (Destination is not { } folder) return;
        ExportFormat format = CurrentMode switch
        {
            Mode.Quick => new ExportFormat.QuickInfo(Fields),
            Mode.Readable => new ExportFormat.ReadableFolder(),
            _ => new ExportFormat.EncryptedArchive(Passphrase),
        };
        var (url, error) = Model.Export(ChosenAccounts, folder, format, IncludeAttachments);
        if (url is not null)
        {
            Failed = false;
            Result = "Saved " + LastPathComponent(url);
            // NSWorkspace.activateFileViewerSelecting([url])
            _ = StartTask(async cancellation => { _ = await Shell.RevealInFileExplorerAsync(url); });
        }
        else
        {
            Failed = true;
            Result = error?.Message;
        }
    }

    private void AllFieldsClicked(object sender, RoutedEventArgs e) => Fields = SwiftEnum.AllCases<QuickExportField>().ToValueSet();

    private void ClearFieldsClicked(object sender, RoutedEventArgs e) => Fields = ValueSet<QuickExportField>.Empty;

    private void LoginPresetClicked(object sender, RoutedEventArgs e) =>
        SetFields(QuickExportField.Login, QuickExportField.Password, QuickExportField.SteamID);

    private void BotSetupPresetClicked(object sender, RoutedEventArgs e) =>
        SetFields(QuickExportField.Login, QuickExportField.Password, QuickExportField.SteamID, QuickExportField.TradeURL, QuickExportField.ApiKey,
            QuickExportField.ProfileURL, QuickExportField.SharedSecret, QuickExportField.IdentitySecret, QuickExportField.BackpackAPIKey,
            QuickExportField.BackpackAccessToken);

    private void SteamDetailsPresetClicked(object sender, RoutedEventArgs e) =>
        SetFields(QuickExportField.TradeURL, QuickExportField.ApiKey, QuickExportField.ProfileURL, QuickExportField.BackpackAPIKey,
            QuickExportField.BackpackAccessToken, QuickExportField.WalletCodes, QuickExportField.GameKeys);

    private void SteamGuardPresetClicked(object sender, RoutedEventArgs e) =>
        SetFields(QuickExportField.Login, QuickExportField.SharedSecret, QuickExportField.IdentitySecret, QuickExportField.RevocationCode,
            QuickExportField.DeviceID);

    private void MaFilesPresetClicked(object sender, RoutedEventArgs e) => SetFields(QuickExportField.MaFile);

    /// <summary>
    /// The checkbox's <c>Binding(get: fields.contains(field), set: insert / remove)</c>. Checked and Unchecked, not
    /// Click, so toggling through UI Automation (a screen reader) counts too; a refresh that sets the box to
    /// what is already chosen changes nothing.
    /// </summary>
    private void FieldToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox { DataContext: KeyedRow<QuickExportField, ExportFieldOption> row } box) return;
        var field = row.Key;
        var on = box.IsChecked == true;
        if (on == Fields.Contains(field)) return;
        Fields = on ? Fields.Insert(field) : Fields.Remove(field);
    }

    private void DriveClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyedRow<string, ExportDriveOption> row) Destination = row.Value.Path;
    }

    private void CopySelectedClicked(object sender, RoutedEventArgs e) => CopySelected();

    private void ChooseClicked(object sender, RoutedEventArgs e) => Choose();

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss();

    private void ExportClicked(object sender, RoutedEventArgs e) => Run();
}

/// <summary>One choice of the "Accounts" picker.</summary>
public sealed record ExportScopeOption(string Key, string Title)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}

/// <summary>One checkbox of the quick-info grid.</summary>
public sealed record ExportFieldOption(QuickExportField Field, string Title, string Availability, bool IsChecked)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}

/// <summary>One drive button.</summary>
public sealed record ExportDriveOption(string Path, string Name)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Name;
}
