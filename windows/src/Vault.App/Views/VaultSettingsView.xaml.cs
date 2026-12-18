using System.Globalization;
using System.IO;
using System.Windows;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct VaultSettingsView: View` in Sources/VaultApp/SettingsView.swift.

/// <summary>The content of the Settings window.</summary>
public partial class VaultSettingsView : VaultView
{
    /// <summary>The page list: <c>Page.allCases</c> with their titles and symbols.</summary>
    public static IReadOnlyList<SettingsPageOption> Pages { get; } =
    [
        new(Page.Security, "Security", "lock.shield", "Locking and copied values"),
        new(Page.General, "General", "slider.horizontal.3", "Appearance and everyday behavior"),
        new(Page.Browser, "Browser", "globe", "Browser availability and account profiles"),
        new(Page.Network, "Network", "network.badge.shield.half.filled", "Proxy routing and IP protection"),
        new(Page.Cargo, "Cargo", "shippingbox", "Pairing and granted account access"),
    ];

    public static IReadOnlyList<SettingsChoice<int>> AutoLockChoices { get; } =
        [.. VaultPreferences.AutoLockOptions.Select(seconds => new SettingsChoice<int>(seconds, Duration(seconds)))];

    public static IReadOnlyList<SettingsChoice<int>> ClipboardChoices { get; } =
        [.. VaultPreferences.ClipboardOptions.Select(seconds => new SettingsChoice<int>(seconds, Duration(seconds)))];

    public static IReadOnlyList<SettingsChoice<int>> RetentionChoices { get; } =
        [.. VaultPreferences.DeletedRetentionOptions.Select(days => new SettingsChoice<int>(days,
            days == 0 ? "Never" : days.ToString(CultureInfo.InvariantCulture) + " days"))];

    public static IReadOnlyList<SettingsChoice<VaultPreferencesAppearance>> AppearanceChoices { get; } =
    [
        new(VaultPreferencesAppearance.System, "System"),
        new(VaultPreferencesAppearance.Light, "Light"),
        new(VaultPreferencesAppearance.Dark, "Dark"),
    ];

    private SettingsPageOption page = Pages[0];
    private LaunchAtLoginStatus loginStatus;
    private bool loginBusy;
    private string? loginError;
    private FrameworkElement? paneContent;
    private CancellationTokenSource? clearHistoryDialog;

    public VaultSettingsView()
    {
        InitializeComponent();
        // The Network and Cargo panes are made when their page is shown and dropped when another is, so
        // that their onAppear and onDisappear run as in SwiftUI (the Cargo pane cancels a pin on leaving).
        OnChange(() => CurrentPage, (_, current) => PaneContent = current switch
        {
            Page.Network => new ProxySettingsPane(),
            Page.Cargo => new CargoSettingsPane { Service = Model.Cargo },
            _ => null,
        }, initial: true);
        // .onChange(of: model.unlocked) { if !unlocked { confirmClearHistory = false } }
        OnChange(() => Model.Unlocked, (_, unlocked) =>
        {
            if (!unlocked) clearHistoryDialog?.Cancel();
        });
    }

    /// <summary>Swift's <c>enum Page: String</c>; raw values are the names with a lower-case first letter.</summary>
    public enum Page { Security, General, Browser, Network, Cargo }

    /// <summary>
    /// <c>SMAppService.mainApp</c>: the startup entry of the running program. A test gives one under a
    /// registry key of its own before the view appears.
    /// </summary>
    internal LaunchAtLogin LoginItem { get; set; } = new(AppInfo.Current);

    // MARK: State

    public IReadOnlyList<SettingsPageOption> PageOptions => Pages;

    public SettingsPageOption SelectedPage
    {
        get => page;
        set => SetState(ref page, value ?? Pages[0]);
    }

    public Page CurrentPage => SelectedPage.Page;

    public LaunchAtLoginStatus LoginStatus
    {
        get => loginStatus;
        private set => SetState(ref loginStatus, value);
    }

    public bool LoginBusy
    {
        get => loginBusy;
        private set => SetState(ref loginBusy, value);
    }

    public string? LoginError
    {
        get => loginError;
        private set => SetState(ref loginError, value);
    }

    /// <summary>The Network or Cargo pane while its page is shown.</summary>
    public FrameworkElement? PaneContent
    {
        get => paneContent;
        private set => SetState(ref paneContent, value);
    }

    // MARK: Layout

    /// <summary><c>.frame(width: 690, height: page == .network ? 740 : 540)</c>.</summary>
    public double ContentHeight => CurrentPage == Page.Network ? 740 : 540;

    public string PageTitle => SelectedPage.Title;

    public string PageSubtitle => SelectedPage.Subtitle;

    public bool ShowsSecurity => CurrentPage == Page.Security;

    public bool ShowsGeneral => CurrentPage == Page.General;

    public bool ShowsBrowser => CurrentPage == Page.Browser;

    public string VersionText => "Version " + (AppInfo.Current.ShortVersion ?? "0.1.0");

    // MARK: Security

    public IReadOnlyList<SettingsChoice<int>> AutoLockOptions => AutoLockChoices;

    public IReadOnlyList<SettingsChoice<int>> ClipboardOptions => ClipboardChoices;

    public IReadOnlyList<SettingsChoice<int>> RetentionOptions => RetentionChoices;

    public IReadOnlyList<SettingsChoice<VaultPreferencesAppearance>> AppearanceOptions => AppearanceChoices;

    public int AutoLockSeconds
    {
        get => Model.Preferences.AutoLockSeconds;
        set => Model.Preferences = Model.Preferences with { AutoLockSeconds = value };
    }

    public bool LockOnSleep
    {
        get => Model.Preferences.LockOnSleep;
        set => Model.Preferences = Model.Preferences with { LockOnSleep = value };
    }

    public int ClearClipboardSeconds
    {
        get => Model.Preferences.ClearClipboardSeconds;
        set => Model.Preferences = Model.Preferences with { ClearClipboardSeconds = value };
    }

    public bool ClearClipboardOnLock
    {
        get => Model.Preferences.ClearClipboardOnLock;
        set => Model.Preferences = Model.Preferences with { ClearClipboardOnLock = value };
    }

    public int DeletedRetentionDays
    {
        get => Model.Preferences.DeletedRetentionDays;
        set => Model.Preferences = Model.Preferences with { DeletedRetentionDays = value };
    }

    public bool Unlocked => Model.Unlocked;

    /// <summary>
    /// The history line. Swift's <c>String(format: "History: %d entries, %d deleted accounts, %.2f MB", …)</c>
    /// formats without a locale (a point as decimal separator); so does this. Read only on the Security page.
    /// </summary>
    public string HistoryText
    {
        get
        {
            if (!ShowsSecurity) return "";
            if (!Model.Unlocked) return "Unlock Vault to manage history.";
            return string.Create(CultureInfo.InvariantCulture,
                $"History: {Model.History?.Entries.Count ?? 0} entries, {Model.DeletedEntries.Count} deleted accounts, {(Model.HistoryByteCount / 1_000_000.0).ToString("F2", CultureInfo.InvariantCulture)} MB");
        }
    }

    /// <summary><c>.disabled(!model.unlocked || model.history?.entries.contains(where: { $0.kind == .changed }) != true)</c>.</summary>
    public bool CanClearHistory => Model.Unlocked && Model.History?.Entries.Any(entry => entry.Kind == HistoryKind.Changed) == true;

    public string LockStateText => Model.Unlocked ? "Vault is unlocked" : "Vault is locked";

    public string LockStateIcon => Model.Unlocked ? "lock.open" : "lock.fill";

    // MARK: General

    /// <summary><c>Binding(get: { loginStatus == .enabled || loginStatus == .requiresApproval }, set: setLaunchAtLogin)</c>.</summary>
    public bool LaunchAtLoginOn
    {
        get => LoginStatus is LaunchAtLoginStatus.Enabled or LaunchAtLoginStatus.RequiresApproval;
        set => SetLaunchAtLogin(value);
    }

    public bool LoginIdle => !LoginBusy;

    public string LoginDescription => LoginBusy ? "Updating…" : LaunchAtLogin.Describe(LoginStatus);

    public bool LoginRequiresApproval => LoginStatus == LaunchAtLoginStatus.RequiresApproval;

    public VaultPreferencesAppearance Appearance
    {
        get => Model.Preferences.Appearance;
        set => Model.Preferences = Model.Preferences with { Appearance = value };
    }

    public bool KeepInDock
    {
        get => Model.Preferences.KeepInDock;
        set => Model.Preferences = Model.Preferences with { KeepInDock = value };
    }

    public bool HideListCodes
    {
        get => Model.Preferences.HideListCodes;
        set => Model.Preferences = Model.Preferences with { HideListCodes = value };
    }

    public bool CopyCodeOnClick
    {
        get => Model.Preferences.CopyCodeOnClick;
        set => Model.Preferences = Model.Preferences with { CopyCodeOnClick = value };
    }

    // MARK: Browser (read only while the Browser page is shown, as Swift builds that page only then)

    public string BrowserName => ShowsBrowser
        ? Model.Browser.ChromeExecutable is { } path ? Path.GetFileName(path) : "No browser detected"
        : "";

    public string BrowserAvailability => ShowsBrowser ? Model.Browser.AvailabilityText : "";

    // MARK: Lifetime

    protected override void OnAppear()
    {
        Model.WindowDidAppear("settings");
        RefreshLoginStatus();
        // NSApplication.didBecomeActiveNotification: Windows Settings may have switched the entry off meanwhile.
        if (Application.Current is { } app) app.Activated += AppActivated;
    }

    protected override void OnDisappear()
    {
        if (Application.Current is { } app) app.Activated -= AppActivated;
        Model.WindowDidDisappear("settings");
    }

    private void AppActivated(object? sender, EventArgs e) => RefreshLoginStatus();

    private void RefreshLoginStatus() => LoginStatus = LoginItem.Status;

    /// <summary>
    /// Swift registers synchronously and unregisters with <c>await</c>; both registry writes here are quick
    /// and synchronous (Platform\README.md), so the busy state lasts only for the call.
    /// </summary>
    private void SetLaunchAtLogin(bool enabled)
    {
        if (LoginBusy) return;
        LoginBusy = true;
        LoginError = null;
        try
        {
            if (enabled) LoginItem.Register();
            else LoginItem.Unregister();
        }
        catch (LaunchAtLoginException error)
        {
            LoginError = error.Message;
        }
        RefreshLoginStatus();
        LoginBusy = false;
    }

    internal static string Duration(int seconds)
    {
        if (seconds == 0) return "Never";
        if (seconds < 60) return seconds.ToString(CultureInfo.InvariantCulture) + " seconds";
        return seconds == 60 ? "1 minute" : (seconds / 60).ToString(CultureInfo.InvariantCulture) + " minutes";
    }

    // MARK: Actions

    private void ClearHistoryClicked(object sender, RoutedEventArgs e) => _ = StartTask(async cancellation =>
    {
        if (!await Model.AuthorizeAsync(new VaultModel.HistoryAction.ClearHistory(), cancellation)) return;
        using var dialog = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        clearHistoryDialog = dialog;
        try
        {
            _ = await Alerts.Show(OwnerWindow, "Clear change history?",
                "This removes saved edit versions and unused attachments. Deleted accounts and their restore snapshots are kept.",
                [
                    AlertButton.Destructive("Clear change history", () => _ = Model.ClearHistory()),
                    AlertButton.Cancel(() => Model.CancelAuthorization(new VaultModel.HistoryAction.ClearHistory())),
                ],
                dialog.Token);
        }
        finally
        {
            if (ReferenceEquals(clearHistoryDialog, dialog)) clearHistoryDialog = null;
        }
    });

    private void StartupAppsClicked(object sender, RoutedEventArgs e) => _ = StartTask(async cancellation => { _ = await Shell.OpenStartupAppsSettingsAsync(); });

    private void ChooseBrowserClicked(object sender, RoutedEventArgs e) => Model.Browser.ChooseChrome();

    private void DetectBrowserClicked(object sender, RoutedEventArgs e)
    {
        UserDefaults.Standard.RemoveObject("VaultBrowserExecutable");
        Model.StatusMessage = Model.Browser.AvailabilityText;
    }
}

/// <summary>One page of the Settings window.</summary>
public sealed record SettingsPageOption(VaultSettingsView.Page Page, string Title, string Icon, string Subtitle)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}

/// <summary>One choice of a settings picker: the stored value and its title.</summary>
public sealed record SettingsChoice<T>(T Value, string Title)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}
