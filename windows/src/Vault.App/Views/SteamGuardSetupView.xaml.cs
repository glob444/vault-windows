using System.IO;
using System.Windows;
using System.Windows.Input;
using Vault.App.Design;
using Vault.Core;
using Step = Vault.App.SteamGuardSetupService.Step;

namespace Vault.App.Views;

// Port of `struct SteamGuardSetupView: View` in Sources/VaultApp/SteamGuardSetupView.swift.

/// <summary>The sheet that walks through adding a Steam Guard authenticator. Observes the service.</summary>
public partial class SteamGuardSetupView : VaultView
{
    private string code = "";
    private string phone = "";
    private string country = "";
    private bool revealRecovery = true;
    private string recoveryConfirmation = "";
    private string? backupError;

    public SteamGuardSetupView(SteamGuardSetupService service, Guid accountID)
    {
        Service = service;
        AccountID = accountID;
        Observe(() => Service);
        // .onChange(of: service.country) { _, value in if country.isEmpty { country = value } }
        OnChange(() => Service.Country, (_, value) =>
        {
            if (Country.Length == 0) Country = value;
        });
        // .onChange(of: service.step) { code = ""; recoveryConfirmation = ""; if next == .activation { revealRecovery = true } }
        OnChange(() => Service.CurrentStep, (_, next) =>
        {
            Code = "";
            RecoveryConfirmation = "";
            if (next == Step.Activation) RevealRecovery = true;
        });
        InitializeComponent();
    }

    public SteamGuardSetupService Service { get; }

    public Guid AccountID { get; }

    // MARK: State

    public string Code
    {
        get => code;
        set => SetState(ref code, value);
    }

    public string Phone
    {
        get => phone;
        set => SetState(ref phone, value);
    }

    public string Country
    {
        get => country;
        set => SetState(ref country, value);
    }

    public bool RevealRecovery
    {
        get => revealRecovery;
        set => SetState(ref revealRecovery, value);
    }

    public string RecoveryConfirmation
    {
        get => recoveryConfirmation;
        set => SetState(ref recoveryConfirmation, value);
    }

    public string? BackupError
    {
        get => backupError;
        set => SetState(ref backupError, value);
    }

    // MARK: Derived

    private Step CurrentStep => Service.CurrentStep;

    public bool HasAccountName => Service.AccountName.Length != 0;

    public bool HasRecoveryCode => Service.RecoveryCode.Length != 0;

    public string RecoveryShown => RevealRecovery ? Service.RecoveryCode : "••••••••";

    public string RevealTitle => RevealRecovery ? "Hide" : "Show";

    public string RevealLabel => RevealRecovery ? "Hide revocation code" : "Show revocation code";

    public string SavedText => Service.RequiresExternalBackup ? "Read back from the temporary test vault" : "Saved and read back from encrypted Vault";

    public string SaveBackupTitle => Service.BackupURL is null ? "Save maFile backup…" : "Save another maFile backup…";

    /// <summary>Swift: <c>"Backup saved and verified · \(url.lastPathComponent)"</c>.</summary>
    public string? BackupSavedLine => Service.BackupURL is { } url ? "Backup saved and verified · " + Path.GetFileName(url) : null;

    public string? BackupHint => Service.BackupURL is not null ? null
        : Service.RequiresExternalBackup
            ? "Vault Test resets on quit. Save a maFile backup before activating."
            : "Keep a separate copy of this code. A maFile backup also saves your authenticator secrets.";

    public bool IsWorking => CurrentStep == Step.Working;

    public bool IsCodeStep => CurrentStep is Step.LoginCode or Step.PhoneCode;

    public bool IsActivation => CurrentStep == Step.Activation;

    public bool IsPhone => CurrentStep == Step.Phone;

    public bool IsPhoneEmail => CurrentStep == Step.PhoneEmail;

    public bool IsFailed => CurrentStep == Step.Failed;

    public bool IsDone => CurrentStep == Step.Done;

    public bool HasCode => Code.TrimmingWhitespaceAndNewlines().Length != 0;

    /// <summary>Swift's <c>canActivate</c>.</summary>
    public bool CanActivate => HasCode && Service.RecoverySaveVerified &&
        string.Equals(RecoveryConfirmation.TrimmingWhitespaceAndNewlines().ToUpperInvariant(), Service.RecoveryCode.ToUpperInvariant(), StringComparison.Ordinal) &&
        (!Service.RequiresExternalBackup || Service.BackupURL is not null);

    /// <summary>Swift: <c>.disabled(phone.isEmpty || country.count != 2)</c> (count is in characters).</summary>
    public bool CanAddPhone => Phone.Length != 0 && new System.Globalization.StringInfo(Country).LengthInTextElements == 2;

    public string FooterLine => IsDone
        ? "Your revocation code is also available in Account information."
        : "Steam Guard activates only when you press Activate Steam Guard.";

    public string CloseTitle => IsDone ? "Done" : "Close";

    // MARK: Lifecycle

    /// <summary>.onAppear { country = service.country }</summary>
    protected override void OnAppear() => Country = Service.Country;

    /// <summary>.onDisappear { service.close() }</summary>
    protected override void OnDisappear() => Service.Close();

    // MARK: Actions

    private void SubmitCode()
    {
        var value = Code;
        var confirmation = RecoveryConfirmation;
        Code = "";
        RecoveryConfirmation = "";
        Service.Submit(value, revocationCode: confirmation);
    }

    private void SubmitCodeClicked(object sender, RoutedEventArgs e) => SubmitCode();

    /// <summary>.onSubmit { if !code.isEmpty { submitCode() } }</summary>
    private void CodeFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (Code.Length != 0) SubmitCode();
    }

    /// <summary>.onSubmit { if canActivate { submitCode() } }</summary>
    private void ActivationFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (CanActivate) SubmitCode();
    }

    private void RevealRecoveryClicked(object sender, RoutedEventArgs e) => RevealRecovery = !RevealRecovery;

    private void CopyRecoveryClicked(object sender, RoutedEventArgs e) => Model.CopyText(Service.RecoveryCode);

    private void AddPhoneClicked(object sender, RoutedEventArgs e) => Service.Submit(Phone, country: Country);

    private void EmailConfirmedClicked(object sender, RoutedEventArgs e) => Service.Submit();

    private void RetryClicked(object sender, RoutedEventArgs e) => Service.Start(AccountID);

    private void CloseClicked(object sender, RoutedEventArgs e) => Service.Close();

    private void SaveBackupClicked(object sender, RoutedEventArgs e)
    {
        var path = FileDialogs.Save(OwnerWindow, new SaveFileOptions
        {
            FileName = Service.AccountName + ".maFile",
            Message = "This backup contains your Steam authenticator secrets and revocation code. Keep it somewhere private.",
            Types = [FileType.MaFile],
        });
        if (path is null) return;
        try
        {
            Service.SaveBackup(path);
            BackupError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SteamWebError or OperationCanceledException or VaultStoreError)
        {
            BackupError = error.Message;
        }
    }
}
