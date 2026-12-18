using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct VaultRecoverySheet: View` in Sources/VaultApp/VaultRecoverySheet.swift.

/// <summary>Restores the vault from an encrypted archive, or resets it.</summary>
public partial class VaultRecoverySheet : VaultView
{
    /// <summary>The recovery action picker.</summary>
    public static IReadOnlyList<SettingsChoice<bool>> Actions { get; } =
    [
        new(false, "Restore archive"),
        new(true, "Start new vault"),
    ];

    private bool reset;
    private string? archiveURL;
    private string passphrase = "";
    private ArchiveRestore? archive;
    private string confirmation = "";
    private bool reading;
    private string? error;
    private VaultRecovery.Result? result;

    public VaultRecoverySheet(bool initialReset = false, ArchiveRestore? archive = null)
    {
        InitializeComponent();
        InitialReset = initialReset;
        Archive = archive;
        reset = initialReset;
        this.archive = archive;
        PreservedDirectories = SyncedList(() => result?.PreservedDirectories ?? ValueList<string>.Empty, directory => directory);
        // .onChange(of: reset) { confirmation = ""; error = nil; archive = nil; passphrase = "" }
        OnChange(() => Reset, () =>
        {
            Confirmation = "";
            Error = null;
            CurrentArchive = null;
            Passphrase = "";
        });
    }

    public bool InitialReset { get; }

    public ArchiveRestore? Archive { get; }

    /// <summary><c>NSOpenPanel</c>; a test puts in a stand-in that returns a path.</summary>
    internal Func<Window?, OpenFileOptions, IReadOnlyList<string>> OpenPanel { get; set; } = FileDialogs.Open;

    // MARK: State

    public bool Reset
    {
        get => reset;
        set => SetState(ref reset, value);
    }

    public string? ArchiveURL
    {
        get => archiveURL;
        private set => SetState(ref archiveURL, value);
    }

    public string Passphrase
    {
        get => passphrase;
        set => SetState(ref passphrase, value ?? "");
    }

    /// <summary>The archive read and reviewed (Swift's <c>@State archive</c>).</summary>
    public ArchiveRestore? CurrentArchive
    {
        get => archive;
        private set => SetState(ref archive, value);
    }

    public string Confirmation
    {
        get => confirmation;
        set => SetState(ref confirmation, value ?? "");
    }

    public bool Reading
    {
        get => reading;
        private set => SetState(ref reading, value);
    }

    public string? Error
    {
        get => error;
        private set => SetState(ref error, value);
    }

    public VaultRecovery.Result? Result
    {
        get => result;
        private set => SetState(ref result, value);
    }

    public KeyedList<string, string> PreservedDirectories { get; }

    // MARK: Computed

    public bool Busy => Reading || Model.RecoveryBusy;

    public bool NotBusy => !Busy;

    public IReadOnlyList<SettingsChoice<bool>> ActionOptions => Actions;

    public bool HasResult => Result is not null;

    public bool ShowsForm => Result is null;

    public string ResultTitle => Reset ? "New vault created" : "Archive restored";

    public bool HasPreservedDirectories => Result is { PreservedDirectories.IsEmpty: false };

    public bool ShowsResetNote => Result is not null && Reset;

    public bool ShowsReset => Result is null && Reset;

    public bool ShowsRestore => Result is null && !Reset;

    public string ArchiveName => ArchiveURL is { } url ? Path.GetFileName(url) : "Choose a .vaultexport file";

    public bool HasArchive => ShowsRestore && CurrentArchive is not null;

    public bool AsksPassphrase => ShowsRestore && CurrentArchive is null;

    public string ArchiveSummary => CurrentArchive is { } restore
        ? $"{restore.Document.Accounts.Count} accounts · {restore.Attachments.Count} attachments"
        : "";

    public string ArchiveExported => CurrentArchive is { } restore ? "Exported " + AccountDateText.AbbreviatedShortTime(restore.ExportedAt) : "";

    /// <summary><c>.disabled(busy || archiveURL == nil || passphrase.isEmpty)</c>.</summary>
    public bool CanReadArchive => !Busy && ArchiveURL is not null && Passphrase.Length != 0;

    private string Word => Reset ? "RESET" : "RESTORE";

    /// <summary><c>if reset || archive != nil</c>.</summary>
    public bool AsksConfirmation => Result is null && (Reset || CurrentArchive is not null);

    public string ConfirmationPrompt => $"Type {Word} to confirm. Windows will then ask you to authenticate.";

    public string ConfirmationPlaceholder => Word;

    public string BusyText => Reading ? "Reading archive…" : "Applying recovery…";

    public string ApplyTitle => Reset ? "Reset and start new vault" : "Restore archive";

    /// <summary><c>.disabled(busy || (!reset &amp;&amp; archive == nil) || confirmation != (reset ? "RESET" : "RESTORE"))</c>.</summary>
    public bool CanApply => !Busy && (Reset || CurrentArchive is not null) && Confirmation == Word;

    // MARK: Lifetime

    protected override void OnAppear() => ArchiveURL = Model.RecoveryArchiveURL;

    protected override void OnDisappear()
    {
        Passphrase = "";
        CurrentArchive = null;
        Model.RecoveryArchiveURL = null;
    }

    // MARK: Actions

    private void Choose()
    {
        var chosen = OpenPanel(OwnerWindow, new OpenFileOptions
        {
            Title = "Restore Vault archive",
            CanChooseFiles = true,
            CanChooseDirectories = false,
            AllowsMultipleSelection = false,
            Types = [FileType.VaultArchive],
        });
        if (chosen.Count == 0) return;
        ArchiveURL = chosen[0];
        CurrentArchive = null;
        Confirmation = "";
        Passphrase = "";
        Error = null;
    }

    private void ReadArchive()
    {
        if (ArchiveURL is not { } url || Busy) return;
        var phrase = Passphrase;
        Passphrase = "";
        Reading = true;
        Error = null;
        _ = StartTask(async _ =>
        {
            try
            {
                // Swift: Task.detached { try ArchiveRestore.open(Data(contentsOf: url), passphrase: phrase) }
                CurrentArchive = await Task.Run(() => ArchiveRestore.Open(File.ReadAllBytes(url), phrase));
            }
            // What reading and opening an archive reports: the file (IOException, access), the archive or
            // passphrase (ExportError), its contents (JsonException, VaultRecoveryError).
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ExportError or JsonException or VaultRecoveryError)
            {
                Error = failure.Message;
            }
            finally
            {
                Reading = false;
            }
        });
    }

    private void Apply()
    {
        if (Busy) return;
        Error = null;
        var restore = Reset ? null : CurrentArchive;
        var typed = Confirmation;
        _ = StartTask(async cancellation =>
        {
            try
            {
                Result = await Model.PerformRecoveryAsync(restore, typed, cancellation);
                CurrentArchive = null;
                Passphrase = "";
            }
            // What a recovery reports: its own checks (VaultRecoveryError), Windows Hello or the account
            // password (UserPresenceError), the store and the files it moves, and the key in Credential Manager.
            catch (Exception failure) when (failure is VaultRecoveryError or UserPresenceError or IOException or UnauthorizedAccessException
                                                or KeychainError or VaultStoreError or Win32Exception)
            {
                Error = failure.Message;
            }
        });
    }

    private void ChooseClicked(object sender, RoutedEventArgs e) => Choose();

    private void ReadArchiveClicked(object sender, RoutedEventArgs e) => ReadArchive();

    private void ApplyClicked(object sender, RoutedEventArgs e) => Apply();

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss();

    private void DoneClicked(object sender, RoutedEventArgs e) => Dismiss();

    private void PreservedDirectoryClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not KeyedRow<string, string> row) return;
        var directory = row.Value;
        // NSWorkspace.selectFile(nil, inFileViewerRootedAtPath:): opens the folder in File Explorer.
        _ = StartTask(async cancellation => { _ = await Shell.OpenFolderAsync(directory); });
    }
}
