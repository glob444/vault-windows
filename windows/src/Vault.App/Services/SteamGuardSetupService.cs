using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/SteamGuardSetupService.swift.

/// <summary>Swift's <c>struct SteamGuardSetupPresentation: Identifiable</c>: the account whose setup sheet is up.</summary>
public sealed record SteamGuardSetupPresentation(Guid Id);

/// <summary>Adds a Steam Guard authenticator to an account, step by step. Owned lazily by the model; its sheet observes it.</summary>
public sealed class SteamGuardSetupService : ModelObject, IDisposable
{
    public enum Step { Working, LoginCode, Phone, PhoneEmail, PhoneCode, Activation, Done, Failed }

    public sealed record Input(string Value, string Country, string RevocationCode)
    {
        /// <summary>Never prints what the user typed (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<Input: redacted>";
    }

    /// <summary>
    /// Swift's injected sign-in <c>(String, String, @Sendable () async -> String?) async throws -> SteamAuth.Tokens</c>:
    /// login, password and the Guard code source.
    /// </summary>
    public delegate Task<SteamAuth.Tokens> Authenticate(string login, string password,
        Func<CancellationToken, Task<string?>> code, CancellationToken cancellationToken);

    /// <summary>Swift's <c>private actor PendingGuardCode</c>: the sign-in may ask for the code from any thread.</summary>
    private sealed class PendingGuardCode
    {
        private readonly Lock gate = new();
        private bool used;

        public bool Used
        {
            get { lock (gate) return used; }
        }

        public string? Generate(string? secret, long offset)
        {
            lock (gate)
            {
                var value = secret is null ? null
                    : SteamGuard.Code(secret, (long)Math.Truncate(DateTimeOffset.UtcNow.ToUnixSeconds()) + offset);
                used = value is not null;
                return value;
            }
        }
    }

    private sealed record PendingResponse(Guid Id, string Login, string SteamID, SteamGuardSetupRecord Record, bool Finalized = false)
    {
        public override string ToString() => "<PendingResponse: redacted>";
    }

    private readonly VaultModel model;
    private readonly Func<SteamConnection, SteamAuthenticator> makeAuthenticator;
    private readonly Authenticate? authenticateOverride;
    private Step step = Step.Working;
    private string message = "";
    private string recoveryCode = "";
    private string accountName = "";
    private string country = "";
    private bool recoverySaveVerified;
    private string? backupURL;
    private VaultTask? task;
    private TaskCompletionSource<Input>? continuation;
    private Guid? accountID;
    private Guid generation = Guid.NewGuid();
    private bool saving;
    private PendingResponse? pendingResponse;

    public Step CurrentStep
    {
        get => step;
        set => SetProperty(ref step, value);
    }

    public string Message
    {
        get => message;
        set => SetProperty(ref message, value ?? "");
    }

    public string RecoveryCode
    {
        get => recoveryCode;
        set => SetProperty(ref recoveryCode, value ?? "");
    }

    public string AccountName
    {
        get => accountName;
        set => SetProperty(ref accountName, value ?? "");
    }

    public string Country
    {
        get => country;
        set => SetProperty(ref country, value ?? "");
    }

    public bool RecoverySaveVerified
    {
        get => recoverySaveVerified;
        private set => SetProperty(ref recoverySaveVerified, value);
    }

    /// <summary>The backup file written by <see cref="SaveBackup"/> (Swift <c>backupURL</c>).</summary>
    public string? BackupURL
    {
        get => backupURL;
        private set => SetProperty(ref backupURL, value);
    }

    public bool RequiresExternalBackup { get; }

    public bool HasActiveOperation => task is not null;

    public SteamGuardSetupService(VaultModel model, Func<SteamConnection, SteamAuthenticator>? makeAuthenticator = null,
        Authenticate? authenticate = null, bool? requiresExternalBackup = null)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.makeAuthenticator = makeAuthenticator ?? (connection => new SteamAuthenticator(connection));
        authenticateOverride = authenticate;
        RequiresExternalBackup = requiresExternalBackup ?? model.UsesDisposableStorage;
    }

    public void Start(Guid accountID)
    {
        if (!model.Unlocked || task is not null) return;
        this.accountID = accountID;
        generation = Guid.NewGuid();
        var run = generation;
        CurrentStep = Step.Working;
        RecoveryCode = "";
        AccountName = "";
        Country = "";
        RecoverySaveVerified = false;
        BackupURL = null;
        Message = "Signing in with the saved account details…";
        model.GuardSetupPresentation = new SteamGuardSetupPresentation(accountID);
        task = VaultTask.Run(async cancellation =>
        {
            try { await RunSetupAsync(accountID, run, cancellation); }
            // Swift's catch-all: whatever ended the setup is what the sheet shows. Nothing is lost by it:
            // every step saved its state before it called Steam.
            catch (Exception error)
            {
                if (generation != run) return;
                CurrentStep = Step.Failed;
                Message = error.Message;
            }
            if (generation == run) task = null;
        });
    }

    public void Submit(string value = "", string country = "", string revocationCode = "")
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(country);
        ArgumentNullException.ThrowIfNull(revocationCode);
        if (continuation is not { } waiting) return;
        continuation = null;
        CurrentStep = Step.Working;
        Message = "Checking with Steam…";
        _ = waiting.TrySetResult(new Input(value.TrimmingWhitespaceAndNewlines(), ModelText.Uppercased(country),
            ModelText.Uppercased(revocationCode.TrimmingWhitespaceAndNewlines())));
    }

    public void Close()
    {
        generation = Guid.NewGuid();
        task?.Cancel();
        task = null;
        _ = continuation?.TrySetCanceled();
        continuation = null;
        RecoveryCode = "";
        AccountName = "";
        Country = "";
        model.GuardSetupPresentation = null;
        RecoverySaveVerified = false;
        BackupURL = null;
    }

    public void Lock()
    {
        Close();
        pendingResponse = null;
    }

    public void AccountChanged(Account old, Account? @new)
    {
        ArgumentNullException.ThrowIfNull(old);
        if (saving || old.Id != accountID) return;
        if (@new is null || @new.Archived != old.Archived || @new.Login != old.Login || @new.Password != old.Password
            || @new.SteamID != old.SteamID || @new.GuardSecrets != old.GuardSecrets || @new.SteamGuardSetup != old.SteamGuardSetup)
        {
            Close();
        }
    }

    private async Task<Input> AskAsync(Step next, string text, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        CurrentStep = next;
        Message = text;
        // The answer resumes this method in a later turn, as a Swift continuation does: never inside Submit.
        var waiting = new TaskCompletionSource<Input>(TaskCreationOptions.RunContinuationsAsynchronously);
        continuation = waiting;
        return await waiting.Task;
    }

    /// <summary>
    /// The <c>emailCode</c> closure of the sign-in. SteamAuth calls it from whichever thread its request
    /// finished on; the question is asked on the UI thread, where Swift's <c>@MainActor</c> puts it.
    /// </summary>
    private async Task<string> AskForLoginCodeAsync(string? hint, CancellationToken cancellation)
    {
        var asking = await Dispatcher.InvokeAsync(() =>
            AskAsync(Step.LoginCode, $"Enter the Steam sign-in code sent to {hint ?? "your email"}.", cancellation));
        return (await asking).Value;
    }

    /// <summary>
    /// <paramref name="cancellation"/> is Swift's <c>Task.checkCancellation()</c>: the setup task's token, or
    /// none when the caller is not that task (<see cref="SaveBackup"/>).
    /// </summary>
    private Account Checked(Guid id, Guid run, CancellationToken cancellation, string? login = null, string? password = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (generation != run || !model.Unlocked || model.Accounts.FirstOrDefault(item => item.Id == id) is not { } account
            || account.Archived || account.GuardSecrets is not null
            || !(login is null || account.Login == login) || !(password is null || account.Password == password))
        {
            throw new OperationCanceledException();
        }
        return account;
    }

    private void Save(Guid id, Guid run, CancellationToken cancellation, Func<Account, Account> change, bool recording = false)
    {
        _ = Checked(id, run, cancellation);
        if (model.Document is not { } doc) throw new OperationCanceledException();
        var index = doc.Accounts.FirstIndex(item => item.Id == id);
        if (index < 0) throw new OperationCanceledException();
        var previous = doc.Accounts[index];
        var updated = change(previous) with { UpdatedAt = DateTimeOffset.UtcNow };
        doc = doc with { Accounts = doc.Accounts.SetItem(index, updated) };
        saving = true;
        bool saved;
        try { saved = recording ? model.Persist(doc, [model.ChangeEntry(previous, updated)]) : model.Persist(doc); }
        finally { saving = false; }
        if (!saved)
        {
            throw SteamWebError.Steam("Vault could not save the latest setup state. Fix the storage issue, then retry. "
                + "Previously saved authenticator secrets remain encrypted in Vault.");
        }
    }

    /// <summary>
    /// Read from the encrypted file, not just the model's in-memory copy. Date
    /// fields intentionally are not compared because disk encoding rounds them.
    /// </summary>
    private SteamGuardSetupRecord VerifiedSavedSetup(Guid id, Guid run, SteamGuardSetupRecord expected, CancellationToken cancellation)
    {
        var account = Checked(id, run, cancellation);
        if (model.Key is not { } key
            || model.Store.Load(key).Accounts.FirstOrDefault(item => item.Id == id) is not { } stored
            || stored.Login != account.Login || stored.SteamID != account.SteamID
            || stored.SteamGuardSetup is not { } pending || pending.Stage != SteamGuardSetupRecordStage.Activation
            || pending.DeviceID != expected.DeviceID || pending.Secrets != expected.Secrets
            || pending.Secrets is not { } secrets || secrets.MaFileJSON is not { } raw
            || secrets.RevocationCode is not { Length: > 0 } revocation)
        {
            throw SteamWebError.Steam("Vault could not verify the saved authenticator. Activation has not been sent. "
                + "Keep this setup open and fix the storage issue.");
        }
        var maFile = MaFile.Parse(Encoding.UTF8.GetBytes(raw));
        if (maFile.RevocationCode != revocation || maFile.SharedSecret != secrets.SharedSecret
            || maFile.IdentitySecret != secrets.IdentitySecret || maFile.DeviceID != pending.DeviceID
            || maFile.SteamID != account.SteamID || !AccountImporter.SameIgnoringCase(maFile.AccountName, account.Login))
        {
            throw SteamWebError.BadResponse;
        }
        return pending;
    }

    /// <summary>Writes the revocation code backup and reads it back. Throws when the copy cannot be verified.</summary>
    public void SaveBackup(string url)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        if (CurrentStep != Step.Activation || accountID is not { } id
            || Checked(id, generation, CancellationToken.None).SteamGuardSetup is not { } record)
        {
            throw new OperationCanceledException();
        }
        var saved = VerifiedSavedSetup(id, generation, record, CancellationToken.None);
        if (saved.Secrets?.MaFileJSON is not { } raw) throw SteamWebError.BadResponse;
        WriteVerifiedBackup(raw, url);
        BackupURL = url;
    }

    /// <summary>
    /// Swift writes the file atomically, sets mode 0600 and reads it back. Here the file is created with an
    /// access list that names the current user alone and then renamed into place, so it is never readable by
    /// anyone else, not even for a moment. A drive without access lists (a FAT memory stick) takes the file
    /// without them, as it takes a mode on macOS.
    /// </summary>
    private static void WriteVerifiedBackup(string raw, string url)
    {
        var data = Encoding.UTF8.GetBytes(raw);
        try
        {
            BrowserFiles.WriteAtomically(url, data, currentUserOnly: true);
            var written = VaultStore.ReadFile(url);
            try
            {
                if (!written.AsSpan().SequenceEqual(data))
                {
                    throw SteamWebError.Steam("The maFile backup could not be verified. Save it again before activating.");
                }
            }
            finally { CryptographicOperations.ZeroMemory(written); }
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private void VerifyRequiredBackup(SteamGuardSetupRecord record)
    {
        if (!RequiresExternalBackup) return;
        if (BackupURL is not { } url || record.Secrets?.MaFileJSON is not { } raw || !FileHolds(url, raw))
        {
            throw SteamWebError.Steam("Save a maFile backup before activation. Vault Test discards its encryption key when it quits.");
        }
    }

    /// <summary><c>(try? Data(contentsOf: url)) == Data(raw.utf8)</c>: a file that cannot be read holds nothing.</summary>
    private static bool FileHolds(string url, string raw)
    {
        byte[] data;
        try { data = VaultStore.ReadFile(url); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            return false;
        }
        var expected = Encoding.UTF8.GetBytes(raw);
        try { return data.AsSpan().SequenceEqual(expected); }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    private async Task RunSetupAsync(Guid id, Guid run, CancellationToken cancellation)
    {
        var account = Checked(id, run, cancellation);
        if (account.SteamRegistration?.Pending == true)
        {
            saving = true;
            try { model.FinishSteamRegistration(id); }
            finally { saving = false; }
        }
        account = Checked(id, run, cancellation);
        if (!BrowserPagePolicy.ValidAccountName(account.Login) || account.Password.Length == 0)
        {
            throw SteamWebError.Steam("Save a login and password first, or finish entering them in the signup tab.");
        }
        AccountName = account.Login;
        Country = account.SteamGuardSetup?.Country ?? account.SteamRegistration?.Country ?? "";
        var login = account.Login;
        var password = account.Password;
        if (pendingResponse is { } pending && pending.Id == id)
        {
            if (pending.Login != login || pending.SteamID != account.SteamID) throw SteamWebError.BadResponse;
            if (pending.Finalized)
            {
                Save(id, run, cancellation, recording: true, change: saved => saved with
                {
                    GuardSecrets = pending.Record.Secrets, GuardAddedAt = DateTimeOffset.UtcNow, SteamGuardSetup = null,
                });
                pendingResponse = null;
                RecoveryCode = pending.Record.Secrets?.RevocationCode ?? "";
                CurrentStep = Step.Done;
                Message = "Steam Guard is active and saved in Vault.";
                return;
            }
            Save(id, run, cancellation, saved => saved with { SteamGuardSetup = pending.Record });
            pendingResponse = null;
            account = Checked(id, run, cancellation);
        }
        var connection = model.SteamNetwork.Connection(id);
        var api = makeAuthenticator(connection);
        var pendingSecret = account.SteamGuardSetup?.Secrets?.SharedSecret;
        var pendingTimeOffset = account.SteamGuardSetup?.ServerTimeOffset ?? 0;
        var pendingCode = new PendingGuardCode();
        Task<string?> DeviceCode(CancellationToken _) => Task.FromResult(pendingCode.Generate(pendingSecret, pendingTimeOffset));
        if (account.SteamGuardSetup?.Secrets?.MaFileJSON is { } pendingRaw)
        {
            var maFile = MaFile.Parse(Encoding.UTF8.GetBytes(pendingRaw));
            if (!AccountImporter.SameIgnoringCase(maFile.AccountName, login) || maFile.SteamID != account.SteamID)
            {
                throw SteamWebError.Steam("The saved pending authenticator belongs to different account details. "
                    + "Restore this account’s original login before resuming setup.");
            }
        }
        SteamAuth.Tokens tokens;
        if (authenticateOverride is not null)
        {
            tokens = await authenticateOverride(login, password, DeviceCode, cancellation);
        }
        else
        {
            tokens = await new SteamAuth(connection).SignInAsync(login, password,
                emailCode: (hint, _) => AskForLoginCodeAsync(hint, cancellation), code: DeviceCode, cancellation);
        }
        account = Checked(id, run, cancellation, login, password);
        if (!AccountImporter.SameIgnoringCase(tokens.AccountName, login) || !BrowserPagePolicy.ValidSteamID(tokens.SteamID)
            || !(account.SteamID is null || account.SteamID == tokens.SteamID)
            || model.Accounts.Any(other => other.Id != id && other.SteamID == tokens.SteamID))
        {
            throw SteamWebError.Steam("Steam’s signed-in identity does not match this account. No authenticator was added.");
        }
        var session = new WebSession { SteamID = tokens.SteamID, AccessToken = tokens.AccessToken, RefreshToken = tokens.RefreshToken };
        Save(id, run, cancellation, saved => saved with
        {
            SteamID = tokens.SteamID,
            WebSession = session,
            SteamRegistration = saved.SteamRegistration is { } registration ? registration with { Verified = true } : null,
        });
        var record = Checked(id, run, cancellation).SteamGuardSetup ?? new SteamGuardSetupRecord();
        // A completed sign-in that accepted this pending secret's device code
        // proves it is active, even if Vault quit before saving finalization.
        if (pendingCode.Used && record.Secrets is { } accepted && accepted.MaFileJSON is { } json
            && VaultJson.Parse(json) is JsonObject raw)
        {
            raw["fully_enrolled"] = true;
            raw["Session"] = new JsonObject
            {
                ["SteamID"] = session.SteamID, ["AccessToken"] = session.AccessToken,
                ["RefreshToken"] = session.RefreshToken, ["SessionID"] = session.SessionID,
            };
            // The key order JSONSerialization writes with .sortedKeys, as SteamAuthenticator.FinalizeAsync writes it.
            var secrets = accepted with { MaFileJSON = VaultJson.SerializeToString(raw, sortedKeys: true, keyOrder: JsonKeyOrder.LegacyFoundation) };
            record = record with { Secrets = secrets };
            pendingResponse = new PendingResponse(id, login, session.SteamID, record, Finalized: true);
            Save(id, run, cancellation, recording: true, change: saved => saved with
            {
                GuardSecrets = secrets, GuardAddedAt = DateTimeOffset.UtcNow, SteamGuardSetup = null,
            });
            pendingResponse = null;
            RecoveryCode = secrets.RevocationCode ?? "";
            CurrentStep = Step.Done;
            Message = "Steam accepted the saved authenticator. Steam Guard is active and ready in Vault.";
            return;
        }
        var phonePasses = 0;
        while (record.Stage != SteamGuardSetupRecordStage.Activation)
        {
            _ = Checked(id, run, cancellation);
            if (record.Stage != SteamGuardSetupRecordStage.Requesting)
            {
                phonePasses += 1;
                if (phonePasses > 1) throw SteamAuthenticatorError.PhoneRequired;
                record = await AddPhoneAsync(api, session, record, id, run, cancellation);
            }
            record = record with { Stage = SteamGuardSetupRecordStage.Requesting };
            var requesting = record;
            Save(id, run, cancellation, saved => saved with { SteamGuardSetup = requesting });
            CurrentStep = Step.Working;
            Message = "Adding a Steam Guard authenticator…";
            try
            {
                var response = await api.AddAsync(session, login, requesting, cancellation);
                _ = Checked(id, run, cancellation);
                pendingResponse = new PendingResponse(id, login, session.SteamID, response);
                Save(id, run, cancellation, saved => saved with { SteamGuardSetup = response });
                pendingResponse = null;
                record = response;
            }
            catch (SteamAuthenticatorError error) when (error.Kind == SteamAuthenticatorError.Case.PhoneRequired)
            {
                record = record with { Stage = SteamGuardSetupRecordStage.Phone };
                var needsPhone = record;
                Save(id, run, cancellation, saved => saved with { SteamGuardSetup = needsPhone });
            }
        }
        var verified = VerifiedSavedSetup(id, run, record, cancellation);
        RecoveryCode = verified.Secrets?.RevocationCode ?? "";
        RecoverySaveVerified = true;
        var prompt = "Save your revocation code, then re-enter it to confirm your copy. "
            + "Enter Steam’s activation code when you’re ready to enable Steam Guard.";
        while (true)
        {
            var input = await AskAsync(Step.Activation, prompt, cancellation);
            _ = Checked(id, run, cancellation);
            if (input.RevocationCode != ModelText.Uppercased(RecoveryCode))
            {
                prompt = "The revocation code does not match. Re-enter the code you saved. Steam Guard has not been activated.";
                continue;
            }
            _ = VerifiedSavedSetup(id, run, record, cancellation);
            VerifyRequiredBackup(record);
            try
            {
                var secrets = await api.FinalizeAsync(session, record, input.Value, cancellation);
                _ = Checked(id, run, cancellation);
                var completed = record with { Secrets = secrets };
                pendingResponse = new PendingResponse(id, login, session.SteamID, completed, Finalized: true);
                Save(id, run, cancellation, recording: true, change: saved => saved with
                {
                    GuardSecrets = secrets, GuardAddedAt = DateTimeOffset.UtcNow, SteamGuardSetup = null,
                });
                pendingResponse = null;
                CurrentStep = Step.Done;
                Message = $"Steam Guard is active. Vault now generates codes for {login}; its SDA-compatible maFile is ready to export.";
                if (BackupURL is { } url && secrets.MaFileJSON is { } finalRaw)
                {
                    try { WriteVerifiedBackup(finalRaw, url); }
                    // Swift's catch-all. The authenticator is active and saved by now: whatever stops the
                    // backup from being refreshed must end in this sentence, never in "failed".
                    catch (Exception)
                    {
                        Message += " The backup could not be updated after activation. Export a fresh maFile before quitting.";
                        BackupURL = null;
                    }
                }
                model.StatusMessage = $"Steam Guard added for {login}";
                return;
            }
            catch (SteamAuthenticatorError error) when (error.Kind == SteamAuthenticatorError.Case.InvalidCode)
            {
                prompt = SteamAuthenticatorError.InvalidCode.Message;
            }
        }
    }

    /// <summary>Swift's <c>addPhone(... record: inout ...)</c>: returns the record as the phone steps left it.</summary>
    private async Task<SteamGuardSetupRecord> AddPhoneAsync(SteamAuthenticator api, WebSession session, SteamGuardSetupRecord record,
        Guid id, Guid run, CancellationToken cancellation)
    {
        if (await api.PhoneVerifiedAsync(session, cancellation))
        {
            record = record with { Stage = SteamGuardSetupRecordStage.Requesting };
            SaveVerifiedPhone(record, id, run, cancellation);
            return record;
        }
        _ = Checked(id, run, cancellation);
        if (record.Stage == SteamGuardSetupRecordStage.Phone)
        {
            var input = await AskAsync(Step.Phone,
                "Steam requires a verified phone number. Enter it with the country prefix and the two-letter country code.", cancellation);
            _ = Checked(id, run, cancellation);
            var email = await api.SetPhoneAsync(session, input.Value, input.Country, cancellation);
            _ = Checked(id, run, cancellation);
            record = record with
            {
                PhoneNumber = input.Value, Country = input.Country, EmailHint = email, Stage = SteamGuardSetupRecordStage.PhoneEmail,
            };
            var awaitingEmail = record;
            Save(id, run, cancellation, saved => saved with { SteamGuardSetup = awaitingEmail });
        }
        if (record.Stage == SteamGuardSetupRecordStage.PhoneEmail)
        {
            do
            {
                _ = await AskAsync(Step.PhoneEmail,
                    $"Open Steam’s confirmation link sent to {record.EmailHint ?? "your email"}, then continue.", cancellation);
                _ = Checked(id, run, cancellation);
            }
            while (await api.AwaitingPhoneEmailAsync(session, cancellation));
            await api.SendPhoneSMSAsync(session, cancellation);
            _ = Checked(id, run, cancellation);
            record = record with { Stage = SteamGuardSetupRecordStage.PhoneSMS };
            var awaitingCode = record;
            Save(id, run, cancellation, saved => saved with { SteamGuardSetup = awaitingCode });
        }
        if (record.Stage == SteamGuardSetupRecordStage.PhoneSMS)
        {
            var input = await AskAsync(Step.PhoneCode, "Enter the phone-verification code Steam sent by SMS.", cancellation);
            _ = Checked(id, run, cancellation);
            await api.VerifyPhoneAsync(session, input.Value, cancellation);
            _ = Checked(id, run, cancellation);
            record = record with { Stage = SteamGuardSetupRecordStage.Requesting };
            SaveVerifiedPhone(record, id, run, cancellation);
        }
        return record;
    }

    private void SaveVerifiedPhone(SteamGuardSetupRecord record, Guid id, Guid run, CancellationToken cancellation)
    {
        Save(id, run, cancellation, account =>
        {
            account = account with { SteamGuardSetup = record };
            if (record.PhoneNumber is not { Length: > 0 } phone) return account;
            var index = account.Fields.FirstIndex(field => AccountImporter.SameIgnoringCase(field.Label, "Phone number"));
            return index >= 0
                ? account with { Fields = account.Fields.SetItem(index, account.Fields[index] with { Value = phone }) }
                : account with { Fields = account.Fields.Add(new Field { Label = "Phone number", Value = phone, Kind = FieldKind.Text }) };
        });
    }

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: as <see cref="Lock"/>.</summary>
    public void Dispose() => Lock();
}
