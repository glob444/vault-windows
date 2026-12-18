using System.Globalization;
using System.Runtime.ExceptionServices;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Lock state".
//
// What differs from the Mac, and why:
//
// - Swift's unlock() creates an LAContext and reads the Keychain itself. Here the prompt and the key store
//   are reached through UnlockAccess, which only the production model has. An isolated model (a test, a
//   view in the test harness) has none, so its Unlock() does nothing: it can never show a Windows prompt
//   or read the real Credential Manager entry. Tests of the unlock path give the model an UnlockAccess.
// - Windows shows one prompt at a time and queues a second request behind it. While a prompt for the
//   current lock state is open, Unlock() does nothing, so opening the main window and then pressing
//   Unlock asks once, not twice.
// - A SymmetricKey has to be told to erase itself: the key is disposed on lock and on a failed open.
// - Lock() runs every step even when one of them throws (a Swift step cannot throw), so that a fault in
//   one service cannot leave the vault open or the key in memory. The first exception is thrown at the end.
// - RepairInterruptedExchange before every open and ProtectDataFolder after it (PORTING.md).
public sealed partial class VaultModel
{
    /// <summary>
    /// What <see cref="Unlock"/> needs from Windows: the prompt that proves the owner is present, and the
    /// key store, which takes that proof.
    /// </summary>
    internal sealed record UnlockAccess(
        Func<IUserPresence> Presence,
        Func<UserPresenceContext, (SymmetricKey Key, KeyProtection Protection)?> LoadKey,
        Func<UserPresenceContext, (SymmetricKey Key, KeyProtection Protection)> CreateKey)
    {
        /// <summary>Windows Hello (or the Windows password) and the vault key in Windows Credential Manager.</summary>
        public static UnlockAccess Production { get; } = new(
            () => VaultSecurity.UserPresence,
            context => KeychainKey.Default.Load(context),
            context => KeychainKey.Default.Create(context));
    }

    /// <summary>Null for an isolated model, whose <see cref="Unlock"/> does nothing. Tests set it.</summary>
    internal UnlockAccess? Unlocking { get; set; }

    /// <summary>The lock state a prompt of <see cref="Unlock"/> is open for, or null when none is.</summary>
    private Guid? unlockPromptGeneration;

    /// <summary>
    /// Asks Windows Hello (or the account password) and opens the vault. Returns at once; the prompt and
    /// the opening run in a <see cref="VaultTask"/> that checks <c>lockGeneration</c> after the prompt.
    /// </summary>
    public void Unlock()
    {
#if DEBUG
        if (passwordlessTestMode)
        {
            if (Unlocked || ShowingRecovery || RecoveryBusy || recoveryKeys is not { } keys) return;
            try
            {
                _ = RepairInterruptedExchange();
                ApplyOpenedStore(new VaultStorage(Store).Open(keys.Load, keys.Create));
            }
            catch (Exception error) when (!Unlocked)
            {
                ErrorMessage = error.Message;
            }
            return;
        }
#endif
        if (Unlocked || ShowingRecovery || RecoveryBusy) return;
        if (Unlocking is not { } access) return;
        var generation = lockGeneration;
        if (unlockPromptGeneration == generation) return;
        unlockPromptGeneration = generation;
        var owner = MainWindow is { IsVisible: true } window ? window : null;
        _ = VaultTask.Run(async cancellation =>
        {
            UserPresenceResult result;
            try
            {
                // Windows Hello when set up, otherwise the account password.
                result = await access.Presence().VerifyAsync("unlock Vault", owner, cancellation);
            }
            finally
            {
                if (unlockPromptGeneration == generation) unlockPromptGeneration = null;
            }
            if (lockGeneration != generation) return;
            if (!result.IsSuccess)
            {
                if (result.IsCancellation) return;
                ErrorMessage = result.Message.Length != 0 ? result.Message : "Could not unlock";
                return;
            }
            OpenStore(new UserPresenceContext());
        });
    }

    /// <summary>Swift's <c>openStore(context: LAContext)</c>: <paramref name="context"/> is the proof of the prompt that just succeeded.</summary>
    private void OpenStore(UserPresenceContext context)
    {
        try
        {
            if (Unlocking is not { } access) throw new InvalidOperationException("This vault has no key store to unlock from.");
            _ = RepairInterruptedExchange();
            // A key that is missing (VaultStorageError.MissingKey) is only reported: the key store can
            // answer "not found" for a moment, so the app never starts a recovery or a reset by itself.
            var opened = new VaultStorage(Store).Open(() => access.LoadKey(context), () => access.CreateKey(context));
            ApplyOpenedStore(opened);
        }
        catch (Exception error) when (!Unlocked)
        {
            // What Swift can catch here: the store did not open, or the network refused its settings.
            ErrorMessage = error.Message;
            Unlocked = false;
            Key?.Dispose();
            Key = null;
            KeyProtection = null;
            Document = null;
            History = null;
            HistoryByteCount = 0;
        }
    }

    private void ApplyOpenedStore(VaultStorage.Opened opened)
    {
        var settings = opened.Document.ProxySettings ?? new ProxySettings();
        try
        {
            SteamNetwork.Configure(settings);
        }
        catch
        {
            // The opened key was handed to this model and nothing holds it yet.
            opened.Key.Dispose();
            throw;
        }
        if (!ReferenceEquals(Key, opened.Key)) Key?.Dispose();
        Key = opened.Key;
        KeyProtection = opened.Protection;
        Document = opened.Document;
        History = opened.History;
        RefreshHistorySize();
        Unlocked = true;
        lockGeneration = Guid.NewGuid();
        Security.Unlocked();
        ErrorMessage = null;
        Cargo.Reconcile();
        ProxyLocations.Refresh(settings);
        WarnAboutDuplicateLogins();
        PurgeExpiredDeleted();
        LoadCustomerLedger();
        if (SelectedID is null) SelectedID = FilteredAccounts.First?.Id;
        StartFolderWatcher();
        SyncSteamClock();
        // Windows: the store folder exists now. A refusal does not close the vault again; it is shown, and
        // the same call refuses before a helper or a browser is started.
        try
        {
            ProtectDataFolder();
        }
        catch (PlatformException error)
        {
            ErrorMessage = error.Message;
        }
    }

    public void BeginRecovery(string? archiveURL = null)
    {
        if (!RecoveryAvailable || RecoveryBusy) return;
        if (Unlocked && !FlushAllHistory()) return;
        RecoveryArchiveURL = archiveURL;
        ShowingRecovery = true;
        Lock();
    }

    /// <summary>
    /// Authentication happens after the user reviews a fully decoded archive
    /// (or the reset warning). A sleep/lock during authentication invalidates it.
    /// </summary>
    public async Task<VaultRecovery.Result> PerformRecoveryAsync(ArchiveRestore? archive, string confirmation,
        CancellationToken cancellationToken = default)
    {
        if (recoveryKeys is not { } keys || Unlocked || RecoveryBusy) throw VaultRecoveryError.AuthenticationRequired;
        if (confirmation != (archive is null ? "RESET" : "RESTORE")) throw VaultRecoveryError.ConfirmationRequired;
        RecoveryBusy = true;
        try
        {
            var generation = lockGeneration;
            var reason = archive is null ? "reset Vault and erase its old encryption key" : "restore Vault from an encrypted archive";
            if (!await authenticateOwner(reason) || generation != lockGeneration || Unlocked)
            {
                throw VaultRecoveryError.AuthenticationRequired;
            }
            recoveryPreflight();
            if (BackpackUtility.HasActiveConnections) throw VaultRecoveryError.Busy;
            var recovery = new VaultRecovery(Store, AccountsDirectory);
            // VaultRecovery erases every key these functions return, so they hand out keys of their own.
            var result = archive is not null
                ? recovery.Restore(archive, keys.Load, keys.Create)
                : recovery.Reset(keys.Load, keys.Create, keys.Delete);
            SelectedID = null;
            FilterGroupID = null;
            ArchivedFilter = false;
            DeletedFilter = false;
            FavoritesFilter = false;
            UngroupedFilter = false;
            SearchText = "";
            CustomersFilter = false;
            FailedFolderFiles = ValueSet<string>.Empty;
            PendingSDAStore = null;
            didWarnAboutDuplicateLogins = false;
            ErrorMessage = null;
            StatusMessage = archive is not null
                ? string.Create(CultureInfo.InvariantCulture, $"Restored {archive.Document.Accounts.Count} accounts. Unlock Vault to continue.")
                : "New empty vault created. Unlock Vault to continue.";
            return result;
        }
        finally
        {
            RecoveryBusy = false;
        }
    }

    public void Lock()
    {
        // Every step runs, whatever an earlier one did; the first failure is thrown at the end.
        Exception? failure = null;
        void Step(Action step)
        {
            try
            {
                step();
            }
            catch (Exception error)
            {
                failure ??= error;
            }
        }

        Step(() => Cargo.Lock());
        Step(() => CargoSelection = ValueSet<Guid>.Empty);
        Step(() => GuardSetup.Lock());
#if DEBUG
        if (passwordlessTestMode && !ShowingRecovery)
        {
            Step(() => _ = FlushAllHistory());
            Step(() => Browser.Lock());
            Step(() => ProxyLocations.Lock());
            Step(() => Security.Locked());
            Step(() => StatusMessage = disposableTestMode
                ? "Test browser access revoked. This disposable test vault stays passwordless."
                : "Test browser access revoked. Your test accounts remain saved.");
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            return;
        }
#endif
        Step(() => _ = FlushAllHistory());
        Step(() =>
        {
            foreach (var pending in pendingHistory.Values) pending.Task.Cancel();
        });
        pendingHistory.Clear();
        historyAuthorizations.Clear();
        lockGeneration = Guid.NewGuid();
        Step(() => SteamNetwork.Lock());
        Step(() => Security.Locked());
        Step(() => SigningIn = ValueSet<Guid>.Empty);
        Step(() => LoadingConfirmations = ValueSet<Guid>.Empty);
        Step(() => Browser.Lock());
        Step(() => ProxyLocations.Lock());
        Step(() => BackpackUtility.Lock());
        Step(StopFolderWatcher);
        Step(() => Unlocked = false);
        Key?.Dispose();
        Key = null;
        Step(() => Document = null);
        Step(() => History = null);
        Step(() => HistoryByteCount = 0);
        Step(ClearCustomerLedger);
        Step(() => CopiedID = null);
        Step(() => Confirmations = ValueDictionary<Guid, ValueList<Confirmation>>.Empty);
        Step(() => ConfirmationErrors = ValueDictionary<Guid, string>.Empty);
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
