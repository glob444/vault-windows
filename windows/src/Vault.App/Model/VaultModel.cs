using System.IO;
using System.Windows;
using System.Windows.Threading;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift: the declarations before "MARK: Lock state" (Metrics,
// ImportSummary, VaultRecoveryKeys, the stored state and both initializers). The MARK sections are in
// VaultModel.LockState.cs, .SteamSessions.cs, .Accounts.cs, .Attachments.cs, .Groups.cs, .SidebarOrder.cs,
// .Export.cs, .Import.cs, .MainWindow.cs and .History.cs. See PORTING.md, "App architecture".

/// <summary>Window and control sizes. One place to tune density.</summary>
public static class Metrics
{
    /// <summary>Expanded mode only: All accounts, Favorites, Groups.</summary>
    public const double SidebarWidth = 190;
    public const double ListWidth = 300;
    public const double DetailsWidth = 500;
    public const double ContentHeight = 560;
    public const double RowHeight = 56;
    public const double Avatar = 36;
    public const double Ring = 22;
    public static readonly Size PopoverSize = new(320, 460);
}

public sealed record ImportSummary
{
    public int Imported { get; init; }
    public int Updated { get; init; }
    public int Skipped { get; init; }
    public ValueList<string> Failed { get; init; } = ValueList<string>.Empty;

    public string Text
    {
        get
        {
            var parts = new List<string>();
            if (Imported > 0 || (Updated == 0 && Skipped == 0)) parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Imported {Imported}"));
            if (Updated > 0) parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"updated {Updated}"));
            if (Skipped > 0) parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"skipped {Skipped} already present"));
            if (!Failed.IsEmpty) parts.Add("failed: " + string.Join(", ", Failed.Take(5)) + (Failed.Count > 5 ? "…" : ""));
            return string.Join(", ", parts);
        }
    }
}

/// <summary>Swift's <c>struct VaultRecoveryKeys</c>: how recovery loads, creates and deletes the vault key.</summary>
public sealed class VaultRecoveryKeys
{
    public VaultRecoveryKeys(Func<(SymmetricKey Key, KeyProtection Protection)?> load,
        Func<(SymmetricKey Key, KeyProtection Protection)> create, Action delete)
    {
        Load = load ?? throw new ArgumentNullException(nameof(load));
        Create = create ?? throw new ArgumentNullException(nameof(create));
        Delete = delete ?? throw new ArgumentNullException(nameof(delete));
    }

    public Func<(SymmetricKey Key, KeyProtection Protection)?> Load { get; }
    public Func<(SymmetricKey Key, KeyProtection Protection)> Create { get; }
    public Action Delete { get; }

    public static VaultRecoveryKeys Production => new(
        () => KeychainKey.Default.Load(), () => KeychainKey.Default.Create(), () => KeychainKey.Default.Delete());
}

/// <summary>
/// Swift's <c>@MainActor final class VaultModel: ObservableObject</c>: all state of the app. One instance
/// per process, created by <see cref="ForApplication"/>; tests build isolated ones with the second
/// constructor. UI thread only.
/// </summary>
public sealed partial class VaultModel : ModelObject, IDisposable
{
    private VaultPreferences preferences;
    private readonly HashSet<string> desktopWindows = [];
    private Guid lockGeneration = Guid.NewGuid();
    private bool didWarnAboutDuplicateLogins;
    private bool unlocked;
    private VaultDocument? document;
    private HistoryDocument? history;
    private long historyByteCount;
    private readonly Dictionary<Guid, (Account Before, VaultTask Task)> pendingHistory = [];
    private readonly Func<string, Task<bool>> authenticateOwner;
    private readonly VaultRecoveryKeys? recoveryKeys;
    private readonly Action recoveryPreflight;
    private bool showingRecovery;
    private bool showingGroups;
    private bool recoveryBusy;
    private readonly Dictionary<HistoryAction, DateTimeOffset> historyAuthorizations = [];
    private KeyProtection? keyProtection;
    private Guid? copiedID;
    private bool timeSynced;
    private string? errorMessage;
    private string? statusMessage;
    private ValueDictionary<Guid, ValueList<Confirmation>> confirmations = ValueDictionary<Guid, ValueList<Confirmation>>.Empty;
    private ValueDictionary<Guid, string> confirmationErrors = ValueDictionary<Guid, string>.Empty;
    private ValueSet<Guid> loadingConfirmations = ValueSet<Guid>.Empty;
    private ValueSet<Guid> signingIn = ValueSet<Guid>.Empty;
    private long lastActionTime;
    private ValueSet<Guid> browserRunning = ValueSet<Guid>.Empty;
    private ValueDictionary<Guid, BrowserCaptureNotice> browserCaptureNotices = ValueDictionary<Guid, BrowserCaptureNotice>.Empty;
    private SteamGuardSetupPresentation? guardSetupPresentation;
    private ValueDictionary<Guid, BackpackUtilityState> backpacks = ValueDictionary<Guid, BackpackUtilityState>.Empty;
    private ValueSet<Guid> cargoSelection = ValueSet<Guid>.Empty;
    private Guid? selectedID;
    private bool showDetails = true;
    private string searchText = "";
    private Guid? filterGroupID;
    private bool archivedFilter;
    private bool deletedFilter;
    private bool favoritesFilter;
    private bool ungroupedFilter;
    private bool customersFilter;
    private CustomerLedger? customerLedger;
    private string? customerLedgerError;
    private Guid? selectedCustomerID;
    private string customerSearchText = "";
    private DispatcherTimer? timer;
#if DEBUG
    private bool passwordlessTestMode;
    private bool disposableTestMode;
#endif
    private int accountsChangedTick;
    private VaultSecurity? security;
    private AccountBrowserService? browser;
    private ProxyLocationService? proxyLocations;
    private SteamGuardSetupService? guardSetup;
    private BackpackUtilityService? backpackUtility;
    private CargoGrantService? cargo;
    private bool disposed;

    /// <summary>
    /// Saved on every change. Folding a sidebar section saves often; it must not reapply appearance or
    /// taskbar state.
    /// </summary>
    public VaultPreferences Preferences
    {
        get => preferences;
        set => SetProperty(ref preferences, value, PreferencesDidSet);
    }

    /// <remarks>
    /// Windows addition: a test of the unlock path gives the model a network that cannot reach the
    /// internet (unlocking asks Steam for its clock).
    /// </remarks>
    public SteamNetwork SteamNetwork { get; internal init; } = new();

    /// <summary>Swift's <c>lazy var security</c>.</summary>
    public VaultSecurity Security
    {
        get => security ??= new VaultSecurity(this);
        set => security = value;
    }

    public bool Unlocked
    {
        get => unlocked;
        private set => SetProperty(ref unlocked, value);
    }

    public VaultDocument? Document
    {
        get => document;
        private set
        {
            // didSet: the starts depend on the document alone, so an equal document needs no new parse.
            if (SetProperty(ref document, value)) TradeHoldStarts = TradeHold.Starts(document?.Accounts ?? ValueList<Account>.Empty);
        }
    }

    /// <summary>Parsed once per document change, not per row render.</summary>
    public ValueDictionary<Guid, DateTimeOffset> TradeHoldStarts { get; private set; } = ValueDictionary<Guid, DateTimeOffset>.Empty;

    public HistoryDocument? History
    {
        get => history;
        private set => SetProperty(ref history, value);
    }

    public long HistoryByteCount
    {
        get => historyByteCount;
        private set => SetProperty(ref historyByteCount, value);
    }

    public bool ShowingRecovery
    {
        get => showingRecovery;
        set => SetProperty(ref showingRecovery, value);
    }

    public bool ShowingGroups
    {
        get => showingGroups;
        set => SetProperty(ref showingGroups, value);
    }

    /// <summary>The <c>.vaultexport</c> file the recovery sheet starts with (Swift <c>recoveryArchiveURL</c>).</summary>
    public string? RecoveryArchiveURL { get; set; }

    public bool RecoveryBusy
    {
        get => recoveryBusy;
        private set => SetProperty(ref recoveryBusy, value);
    }

    public bool RecoveryAvailable => recoveryKeys is not null;

    public abstract record HistoryAction
    {
        private HistoryAction() { }

        public sealed record Delete(Guid Id) : HistoryAction;

        public sealed record DeleteForever(Guid Id) : HistoryAction;

        public sealed record ClearHistory : HistoryAction;
    }

    public KeyProtection? KeyProtection
    {
        get => keyProtection;
        private set => SetProperty(ref keyProtection, value);
    }

    public SteamGuardClock GuardClock { get; } = new();

    public long Now => GuardClock.Now;

    public Guid? CopiedID
    {
        get => copiedID;
        private set => SetProperty(ref copiedID, value);
    }

    public bool TimeSynced
    {
        get => timeSynced;
        set => SetProperty(ref timeSynced, value);
    }

    public string? ErrorMessage
    {
        get => errorMessage;
        set => SetProperty(ref errorMessage, value);
    }

    public string? StatusMessage
    {
        get => statusMessage;
        set => SetProperty(ref statusMessage, value);
    }

    public ValueDictionary<Guid, ValueList<Confirmation>> Confirmations
    {
        get => confirmations;
        set => SetProperty(ref confirmations, value);
    }

    public ValueDictionary<Guid, string> ConfirmationErrors
    {
        get => confirmationErrors;
        set => SetProperty(ref confirmationErrors, value);
    }

    public ValueSet<Guid> LoadingConfirmations
    {
        get => loadingConfirmations;
        set => SetProperty(ref loadingConfirmations, value);
    }

    public ValueSet<Guid> SigningIn
    {
        get => signingIn;
        set => SetProperty(ref signingIn, value);
    }

    public ValueSet<Guid> BrowserRunning
    {
        get => browserRunning;
        set => SetProperty(ref browserRunning, value);
    }

    public ValueDictionary<Guid, BrowserCaptureNotice> BrowserCaptureNotices
    {
        get => browserCaptureNotices;
        set => SetProperty(ref browserCaptureNotices, value);
    }

    /// <summary>Not published in Swift either: the overlay is told through <see cref="BrowserReceiptDidCapture"/>.</summary>
    public ValueDictionary<Guid, ValueList<BrowserCaptureReceipt>> BrowserCaptureReceipts { get; set; } =
        ValueDictionary<Guid, ValueList<BrowserCaptureReceipt>>.Empty;

    public Action<BrowserCaptureReceipt, Account>? BrowserReceiptDidCapture { get; set; }

    /// <summary>Swift's <c>lazy var browser</c>.</summary>
    public AccountBrowserService Browser
    {
        get => browser ??= new AccountBrowserService(this);
        set => browser = value;
    }

    /// <summary>Swift's <c>lazy var proxyLocations</c>.</summary>
    public ProxyLocationService ProxyLocations
    {
        get => proxyLocations ??= new ProxyLocationService(Path.Combine(Store.Directory, "Browser", "Proxy Locations.json"));
        set => proxyLocations = value;
    }

    public SteamGuardSetupPresentation? GuardSetupPresentation
    {
        get => guardSetupPresentation;
        set => SetProperty(ref guardSetupPresentation, value);
    }

    /// <summary>Swift's <c>lazy var guardSetup</c>.</summary>
    public SteamGuardSetupService GuardSetup
    {
        get => guardSetup ??= new SteamGuardSetupService(this);
        set => guardSetup = value;
    }

    public ValueDictionary<Guid, BackpackUtilityState> Backpacks
    {
        get => backpacks;
        set => SetProperty(ref backpacks, value);
    }

    /// <summary>Swift's <c>lazy var backpackUtility</c>.</summary>
    public BackpackUtilityService BackpackUtility
    {
        get => backpackUtility ??= new BackpackUtilityService(this);
        set => backpackUtility = value;
    }

    /// <summary>Swift's <c>lazy var cargo</c>.</summary>
    public CargoGrantService Cargo
    {
        get => cargo ??= new CargoGrantService(this);
        set => cargo = value;
    }

    public ValueSet<Guid> CargoSelection
    {
        get => cargoSelection;
        set => SetProperty(ref cargoSelection, value);
    }

    public Guid? SelectedID
    {
        get => selectedID;
        set => SetProperty(ref selectedID, value, oldValue =>
        {
            if (oldValue is { } old) _ = FlushHistory(old);
        });
    }

    /// <summary>The main window opens expanded (list + details); the footer button collapses it.</summary>
    public bool ShowDetails
    {
        get => showDetails;
        set => SetProperty(ref showDetails, value);
    }

    public string SearchText
    {
        get => searchText;
        set => SetProperty(ref searchText, value ?? "");
    }

    /// <summary>null = all groups; a group id filters to it; <see cref="ArchivedFilter"/> shows archived accounts instead.</summary>
    public Guid? FilterGroupID
    {
        get => filterGroupID;
        set => SetProperty(ref filterGroupID, value);
    }

    public bool ArchivedFilter
    {
        get => archivedFilter;
        set => SetProperty(ref archivedFilter, value);
    }

    public bool DeletedFilter
    {
        get => deletedFilter;
        set => SetProperty(ref deletedFilter, value);
    }

    /// <summary>Shows starred accounts only (across groups).</summary>
    public bool FavoritesFilter
    {
        get => favoritesFilter;
        set => SetProperty(ref favoritesFilter, value);
    }

    /// <summary>Shows only accounts with no group (or whose group is gone).</summary>
    public bool UngroupedFilter
    {
        get => ungroupedFilter;
        set => SetProperty(ref ungroupedFilter, value);
    }

    /// <summary>Shows the customer ledger in the list and details columns instead of accounts.</summary>
    public bool CustomersFilter
    {
        get => customersFilter;
        set => SetProperty(ref customersFilter, value);
    }

    // Customer ledger state; the logic lives in CustomerLedgerModel.cs.

    /// <summary>null while locked, and when customers.bin exists but could not be read (then nothing saves over it).</summary>
    public CustomerLedger? CustomerLedger
    {
        get => customerLedger;
        set => SetProperty(ref customerLedger, value);
    }

    public string? CustomerLedgerError
    {
        get => customerLedgerError;
        set => SetProperty(ref customerLedgerError, value);
    }

    public Guid? SelectedCustomerID
    {
        get => selectedCustomerID;
        set => SetProperty(ref selectedCustomerID, value);
    }

    public string CustomerSearchText
    {
        get => customerSearchText;
        set => SetProperty(ref customerSearchText, value ?? "");
    }

    public VaultStore Store { get; }

    /// <summary>The folder with one drop folder per account (Swift <c>accountsDirectory: URL</c>).</summary>
    public string AccountsDirectory { get; }

    /// <summary>The vault key while unlocked. The model owns it: it is disposed at lock and at <see cref="Dispose"/>.</summary>
    public SymmetricKey? Key { get; private set; }

    public bool UsesDisposableStorage
    {
        get
        {
#if DEBUG
            return disposableTestMode;
#else
            return false;
#endif
        }
    }

    // Per-account drop folders (see AccountFolders.cs).
    public FolderWatcher? FolderWatcher { get; set; }
    public VaultTask? FolderScanTask { get; set; }
    public ValueSet<string> FailedFolderFiles { get; set; } = ValueSet<string>.Empty;

    /// <summary>Every document mutation refreshes open editors, including menu imports and sessions.</summary>
    public int AccountsChangedTick
    {
        get => accountsChangedTick;
        private set => SetProperty(ref accountsChangedTick, value);
    }

    // Windows additions: what Swift reaches through AppKit globals. See PORTING.md, "App architecture".

    /// <summary>
    /// NSPasteboard.general. The production model uses the Windows clipboard; an isolated model gets a
    /// <see cref="MemoryPasteboard"/> unless the caller passes another, so tests never touch the real one.
    /// </summary>
    public IPasteboard Pasteboard { get; }

    /// <summary>Opens and raises the app's windows (NSApp.activate, openWindow). Set once by App at start.</summary>
    public IAppWindows Windows { get; set; } = NoAppWindows.Instance;

    /// <summary>The production model: the real vault, Windows Credential Manager and Windows Hello.</summary>
    public VaultModel()
    {
        preferences = VaultPreferences.Load();
        Store = VaultStore.DefaultLocation();
        AccountsDirectory = AccountsRoot;
        Pasteboard = new SystemPasteboard();
        authenticateOwner = VaultSecurity.AuthenticateAsync;
        recoveryKeys = VaultRecoveryKeys.Production;
        var profiles = Path.Combine(Store.Directory, "Browser", "Profiles") + Path.DirectorySeparatorChar;
        recoveryPreflight = () => ThrowIfBrowserUsesProfiles(profiles);
        Unlocking = UnlockAccess.Production;
        _ = Security;
        ApplyAppearance();
        UpdateDockVisibility();
        StartClock();
        ObserveHistoryLifecycle();
        EnableBrowserReceiptOverlay();
    }

    /// <summary>
    /// The recovery preflight of the production and the test app: recovery must not run while an account
    /// browser still uses a profile under <paramref name="profilesPrefix"/> (a folder path that ends with
    /// a separator). Throws <see cref="VaultRecoveryError"/> busy.
    /// </summary>
    /// <remarks>
    /// Swift tests each argument for the text prefix <c>--user-data-dir=&lt;profiles&gt;/</c>. Windows paths
    /// do not compare as text (letter case, the two separators, short names), so the folder a process
    /// names is compared as a path, as Vault.Core does for its own profile checks.
    /// </remarks>
    internal static void ThrowIfBrowserUsesProfiles(string profilesPrefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(profilesPrefix);
        // Chrome's helper processes repeat the switch: each argument is looked at once.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in AccountBrowser.Processes())
        {
            foreach (var argument in process.Arguments)
            {
                if (seen.Add(argument) && NamesProfileBelow(argument, profilesPrefix)) throw VaultRecoveryError.Busy;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="argument"/> of a process is <c>--user-data-dir=</c> with a folder inside
    /// <paramref name="profilesPrefix"/> (a folder path that ends with a separator).
    /// </summary>
    internal static bool NamesProfileBelow(string argument, string profilesPrefix)
    {
        const string flag = "--user-data-dir=";
        if (!argument.StartsWith(flag, StringComparison.Ordinal)) return false;
        var folder = argument[flag.Length..];
        return folder.StartsWith(profilesPrefix, StringComparison.OrdinalIgnoreCase)
            || IsBelow(folder, Path.TrimEndingDirectorySeparator(profilesPrefix));
    }

    /// <summary>Whether <paramref name="path"/> names something inside <paramref name="folder"/>, the way Windows sees both.</summary>
    private static bool IsBelow(string path, string folder)
    {
        string? parent;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        for (; parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (AccountBrowser.SamePath(parent, folder)) return true;
        }
        return false;
    }

    private void StartClock()
    {
        timer?.Stop();
        // Normal priority: the clock also ticks while the window is busy drawing (Swift adds the timer in .common mode).
        var clock = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) =>
        {
            if (disposed) return;
            Security.Tick();
            GuardClock.Update(SteamTime.Shared.Now());
        };
        timer = clock;
        clock.Start();
    }

#if DEBUG
    public void StartTestSession(bool disposable = false)
    {
        // Swift: precondition(Bundle.main.bundleIdentifier == "local.vault.testing")
        if (!AppInfo.Current.IsTestApp) throw new InvalidOperationException("Only the test app has a passwordless session.");
        passwordlessTestMode = true;
        disposableTestMode = disposable;
        EnableBrowserReceiptOverlay();
        ApplyAppearance();
        UpdateDockVisibility();
        StartClock();
        if (Unlocked)
        {
            Cargo.Reconcile();
            StartFolderWatcher();
            SyncSteamClock();
        }
    }
#endif

    /// <summary>An isolated store without UI services, Credential Manager access, or background work.</summary>
    public VaultModel(VaultStore store, SymmetricKey? key, VaultDocument? document, string accountsDirectory,
        HistoryDocument? history = null, VaultPreferences? preferences = null,
        Func<string, Task<bool>>? authenticate = null,
        VaultRecoveryKeys? recoveryKeys = null, Action? recoveryPreflight = null, IPasteboard? pasteboard = null)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Key = key;
        this.document = document;
        TradeHoldStarts = TradeHold.Starts(document?.Accounts ?? ValueList<Account>.Empty);
        AccountsDirectory = accountsDirectory ?? throw new ArgumentNullException(nameof(accountsDirectory));
        unlocked = key is not null && document is not null;
        this.history = key is not null && document is not null ? history ?? new HistoryDocument() : null;
        this.preferences = preferences ?? new VaultPreferences();
        authenticateOwner = authenticate ?? (_ => Task.FromResult(false));
        this.recoveryKeys = recoveryKeys;
        this.recoveryPreflight = recoveryPreflight ?? (() => { });
        Pasteboard = pasteboard ?? new MemoryPasteboard();
        try { SteamNetwork.Configure(document?.ProxySettings ?? new ProxySettings()); }
        catch (Exception) { /* Swift: try? */ }
        ObserveHistoryLifecycle();
        RefreshHistorySize();
        if (unlocked) LoadCustomerLedger();
    }

    private void PreferencesDidSet(VaultPreferences oldValue)
    {
        preferences.Save();
        // Folding a sidebar section saves often; it must not reapply appearance or taskbar state.
        var others = preferences with { CollapsedSections = oldValue.CollapsedSections };
        if (others == oldValue) return;
        ApplyAppearance();
        UpdateDockVisibility();
        Security.PreferencesChanged();
    }

    /// <summary>
    /// Windows addition, called once when the app quits (App.xaml.cs, step "quit"): saves pending history,
    /// stops every service that holds an OS resource (servers, relays, helper processes, hooks, timers) and
    /// erases the vault key. Account browsers that are open keep running, as on macOS. Safe to call twice.
    /// </summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { _ = FlushAllHistory(); }
        finally
        {
            timer?.Stop();
            timer = null;
            detailsTimer?.Stop();
            detailsTimer = null;
            debugNotifications?.Dispose();
            debugNotifications = null;
            FolderScanTask?.Cancel();
            FolderWatcher?.Dispose();
            FolderWatcher = null;
            foreach (var pending in pendingHistory.Values) pending.Task.Cancel();
            browser?.Dispose();
            backpackUtility?.Dispose();
            cargo?.Dispose();
            guardSetup?.Dispose();
            proxyLocations?.Dispose();
            security?.Dispose();
            SteamNetwork.Lock();
            Key?.Dispose();
            Key = null;
            (Pasteboard as IDisposable)?.Dispose();
        }
    }
}
