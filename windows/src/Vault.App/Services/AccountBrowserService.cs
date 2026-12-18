using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/AccountBrowserService.swift.
//
// Windows notes:
// - Finding Chrome. Swift looks in the user's choice, Vault's own folder, /Applications and ~/Applications, then
//   asks Launch Services. Here: the user's choice, Chrome for Testing unpacked in Vault's browser folder
//   (Chrome\chrome-win64\chrome.exe, the folder name of Google's archive), "Google\Chrome for Testing" and
//   "Google\Chrome\Application" under Program Files and under the user's own programs, then the program
//   Windows has registered as chrome.exe.
// - Both browsers are chrome.exe on Windows. Which one a file is, is read from the product name in its version
//   information ("Google Chrome for Testing", "Google Chrome"), where Swift reads the name of the app bundle.
//   AvailabilityText and the "Browser selected" status show that name.
// - "In front" is the window in front (BrowserReceiptOverlay.IsFront), where Swift asks for the frontmost app.
// - close(accountID:) takes seconds on Windows, because the browser is asked to leave in the way that keeps
//   its session cookies (AccountBrowser.CloseAsync). Close(accountID) revokes at once and closes in a task;
//   CloseAsync is the same for a caller that waits. A page opened meanwhile waits for the close to end.
// - A running browser with other network switches is asked to leave through AccountBrowser.RequestExitAsync
//   (Swift: SIGINT, then a look every 100 ms for 8 seconds). It reports only whether the browser left, so the
//   one message for "it did not" is Swift's "Chrome is still closing…".
// - The native messaging host is registered for the user in the registry, with its manifest in one folder of
//   Vault's browser folder; each profile holds only its binding (see BrowserNativeInstallation).
// - ProtectDataFolder is called after a folder was made in the browser folder and immediately before Chrome
//   starts (PORTING.md).
// - `await SteamTime.shared.now()` does not wait here, so HandleNativeMessageAsync never suspends.
// - Swift's `catch` takes thrown errors only. The catch blocks here leave what a programming mistake raises
//   (and NotImplementedException) alone, so it reaches the user as an unexpected failure.
// - Swift holds the model weakly and does nothing once it is gone. Here the service is done when it is disposed.
// - The properties marked "for tests" replace the browser, the processes and the registry in a test.

/// <summary>
/// Opens one Chrome profile per account, routes it through the account's proxy and answers the Vault
/// browser extension. Owned lazily by the model (<see cref="VaultModel.Browser"/>).
/// </summary>
public sealed partial class AccountBrowserService : IDisposable
{
    internal const string ExecutableKey = "VaultBrowserExecutable";
    internal const string ChromeForTesting = "Google Chrome for Testing";
    internal const string Chrome = "Google Chrome";

    private static readonly string[] OverlayScreens = ["login", "guard", "guardChoice", "otherAccount", "unavailable"];

    private readonly VaultModel model;
    public BrowserHTTPServer Server { get; } = new();
    public BrowserNativeServer NativeServer { get; } = new();
    public BrowserCredentialGrants CredentialGrants { get; } = new();
    public BrowserCredentialGrants LaunchGrants { get; } = new();
    public BrowserCredentialGrants AutomaticFillGrants { get; } = new();
    public BrowserCredentialGrants RegistrationGrants { get; } = new();
    private readonly HashSet<Guid> activeRegistrations = [];
    public BrowserCaptureTokens? CaptureTokens { get; set; }
    private readonly string support;
    private readonly Dictionary<Guid, string> executables = [];
    private string? installedExtension;
    private string? installedBrand;
    private readonly Dictionary<Guid, BrowserProxy> proxies = [];
    private readonly HashSet<Guid> opening = [];
    private readonly Dictionary<Guid, Task> closing = [];
    public BrowserReceiptOverlay ReceiptOverlay { get; } = new();
    private readonly Dictionary<Guid, BrowserAutofillState> autofillStates = [];
    private Guid? overlayAccountID;
    private bool disposed;

    private void ShowAutofill(Account account, BrowserAutofillState state)
    {
        if ((executables.GetValueOrDefault(account.Id) ?? ChromeExecutable) is not { } executable) return;
        var profile = AccountBrowser.ProfileDirectory(ProfileRoot, account.Id);
        if (!ReceiptOverlay.IsFront(profile, executable)) return;
        if (!(overlayAccountID != account.Id || ReceiptOverlay.Panel is null)) return;
        overlayAccountID = account.Id;
        var weak = new WeakReference<BrowserAutofillState>(state);
        ReceiptOverlay.Present(new BrowserAutofillOverlayView(state), account.Id, profile, executable, "Vault Autofill",
            isCurrent: () => weak.TryGetTarget(out var live) && live.ShouldShow);
    }

    public string ExtensionID { get; private set; } = "";

    public AccountBrowserService(VaultModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        this.model = model;
        support = model.BrowserDirectory;
        ReceiptOverlay.Model = model;
        ResourcesFolder = AppInfo.Current.ResourcesFolder;
        BridgeExecutable = AppInfo.Current.Helper("VaultBrowserBridge");
        LocateChrome = FindChrome;
        NativeServer.Handler = (data, cancellation) =>
            disposed ? Task.FromResult("{\"ok\":false}"u8.ToArray()) : HandleNativeMessageAsync(data, cancellation);
    }

    /// <summary>For tests: the folder that holds LoginAssist and BrowserBrand (<c>Bundle.main.resourceURL</c>).</summary>
    internal string ResourcesFolder { get; set; }

    /// <summary>For tests: the installed VaultBrowserBridge.exe.</summary>
    internal string BridgeExecutable { get; set; }

    /// <summary>For tests: the registry root the native messaging host is registered under.</summary>
    internal RegistryKey NativeHostRegistry { get; set; } = Registry.CurrentUser;

    /// <summary>For tests: what <see cref="ChromeExecutable"/> answers.</summary>
    internal Func<string?> LocateChrome { get; set; }

    /// <summary>For tests: the product name in a program's version information.</summary>
    internal Func<string, string?> ProductName { get; set; } = ReadProductName;

    /// <summary>For tests: <see cref="AccountBrowser.Processes"/>.</summary>
    internal Func<IReadOnlyList<BrowserProcessInfo>> Processes { get; set; } = AccountBrowser.Processes;

    /// <summary>For tests: <see cref="AccountBrowser.Launch"/>.</summary>
    internal Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, int> Launch { get; set; } = AccountBrowser.Launch;

    /// <summary>For tests: <see cref="AccountBrowser.RequestExitAsync"/> with Swift's eight seconds.</summary>
    internal Func<string, string, CancellationToken, Task<bool>> RequestExit { get; set; } =
        (profile, executable, cancellation) => AccountBrowser.RequestExitAsync(profile, executable, 8, cancellation);

    /// <summary>For tests: <see cref="AccountBrowser.CloseAsync"/>.</summary>
    internal Func<string, string, CancellationToken, Task<int>> CloseBrowser { get; set; } =
        (profile, executable, cancellation) => AccountBrowser.CloseAsync(profile, executable, cancellationToken: cancellation);

    /// <summary>For tests: the relay of one account's browser.</summary>
    internal Func<ProxyEndpoint, BrowserProxy> MakeRelay { get; set; } =
        // A proxy is often paid by the gigabyte, and game art is most of a Steam page.
        endpoint => new BrowserProxy(endpoint, blockedHosts: BrowserProxy.SteamMediaHosts);

    /// <summary>For tests: the file dialog of <see cref="ChooseChrome"/>.</summary>
    internal Func<Window?, OpenFileOptions, IReadOnlyList<string>> OpenFiles { get; set; } = FileDialogs.Open;

    /// <summary>For tests: opens a folder in File Explorer.</summary>
    internal Func<string, Task<bool>> OpenFolder { get; set; } = Shell.OpenFolderAsync;

    /// <summary>The folder with one Chrome profile per account: &lt;store&gt;\Browser\Profiles.</summary>
    public string ProfileRoot => Path.Combine(support, "Profiles");

    /// <summary>The folder of the native messaging host's manifest, the same for every profile.</summary>
    internal string ManifestDirectory => Path.Combine(support, "NativeHost");

    /// <summary>The chrome.exe Vault will start, or null when none is found.</summary>
    public string? ChromeExecutable => LocateChrome();

    private string? FindChrome()
    {
        var paths = ChromeCandidates(UserDefaults.Standard.String(ExecutableKey), support,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (paths.FirstOrDefault(IsExecutableFile) is { } path) return path;
        // Windows also knows programs installed outside the standard folders.
        return Shell.FindApplication("chrome.exe") is { } registered && IsExecutableFile(registered) ? registered : null;
    }

    /// <summary>Where <see cref="ChromeExecutable"/> looks, in order. A folder Windows does not have (an empty name) is left out.</summary>
    internal static IReadOnlyList<string> ChromeCandidates(string? chosen, string support, string programFiles, string programFilesX86, string localPrograms)
    {
        List<string> paths = [];
        if (chosen is { Length: > 0 }) paths.Add(chosen);
        paths.Add(Path.Combine(support, "Chrome", "chrome-win64", "chrome.exe"));
        foreach (var folder in new[] { programFiles, localPrograms })
        {
            if (folder.Length > 0) paths.Add(Path.Combine(folder, "Google", "Chrome for Testing", "chrome.exe"));
        }
        foreach (var folder in new[] { programFiles, programFilesX86, localPrograms })
        {
            if (folder.Length > 0) paths.Add(Path.Combine(folder, "Google", "Chrome", "Application", "chrome.exe"));
        }
        return paths;
    }

    public string AvailabilityText
    {
        get
        {
            if (ChromeExecutable is not { } executable) return "Missing: Chrome browser.";
            return $"Available: {ProductName(executable) ?? Path.GetFileName(executable)}.";
        }
    }

    public void ChooseChrome()
    {
        var picked = OpenFiles(model.Windows.Find(WindowID.Main) is { IsVisible: true } main ? main : null, new OpenFileOptions
        {
            Title = "Choose Chrome for Vault",
            Message = "Chrome for Testing loads Vault’s password manager and saver automatically. Regular Chrome needs the extension installed manually in each account profile.",
            Types = [FileType.Application],
            AllowsMultipleSelection = false,
        });
        if (picked.Count == 0) return;
        var executable = picked[0];
        if (ProductName(executable) is not { } product || product is not (ChromeForTesting or Chrome) || !IsExecutableFile(executable)) return;
        UserDefaults.Standard.Set(executable, ExecutableKey);
        if (!disposed) model.StatusMessage = $"Browser selected: {product}";
    }

    public void Revoke(Guid accountID)
    {
        _ = autofillStates.Remove(accountID);
        if (overlayAccountID == accountID) overlayAccountID = null;
        RegistrationGrants.Revoke(accountID);
        _ = activeRegistrations.Remove(accountID);
        CredentialGrants.Revoke(accountID);
        LaunchGrants.Revoke(accountID);
        AutomaticFillGrants.Revoke(accountID);
        CaptureTokens?.Revoke(accountID);
        model.BrowserCaptureNotices = model.BrowserCaptureNotices.Remove(accountID);
        model.BrowserCaptureReceipts = model.BrowserCaptureReceipts.Remove(accountID);
        ReceiptOverlay.Dismiss(accountID);
    }

    public void Lock(bool stopProxies = true)
    {
        autofillStates.Clear();
        overlayAccountID = null;
        RegistrationGrants.RevokeAll();
        activeRegistrations.Clear();
        CredentialGrants.RevokeAll();
        LaunchGrants.RevokeAll();
        AutomaticFillGrants.RevokeAll();
        NativeServer.Stop();
        CaptureTokens?.RevokeAll();
        model.BrowserCaptureNotices = ValueDictionary<Guid, BrowserCaptureNotice>.Empty;
        model.BrowserCaptureReceipts = ValueDictionary<Guid, ValueList<BrowserCaptureReceipt>>.Empty;
        ReceiptOverlay.Dismiss();
        Server.Stop();
        if (stopProxies)
        {
            foreach (var proxy in proxies.Values) proxy.Dispose();
            proxies.Clear();
        }
    }

    public void ShowReceipt(BrowserCaptureReceipt receipt, Account account)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(account);
        if (disposed) return;
        if (autofillStates.TryGetValue(account.Id, out var state))
        {
            state.Receipts = BrowserCaptureReceipt.Merging(receipt, state.Receipts);
            state.Collapsed = false;
            ShowAutofill(account, state);
            return;
        }
        overlayAccountID = null;
        if ((executables.GetValueOrDefault(account.Id) ?? ChromeExecutable) is not { } executable) return;
        ReceiptOverlay.Show(receipt, account, AccountBrowser.ProfileDirectory(ProfileRoot, account.Id), executable);
    }

    /// <summary>Throws <see cref="ProxyError"/> locked, or <see cref="SteamWebError"/> when an open account browser would change its route.</summary>
    public void CheckProxyTransition(ProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (disposed) throw ProxyError.Locked;
        var previous = model.ProxySettings;
        foreach (var process in Processes())
        {
            // Swift compares the text of --user-data-dir with the profile folder; a Windows path is compared as a path.
            if (AccountBrowser.ProfileAccountID(process.Arguments, ProfileRoot) is not { } id) continue;
            // A route that cannot be resolved (no proxy port of its own) counts as changed.
            var before = RouteResult(previous, id);
            var after = RouteResult(settings, id);
            if (before.Resolved && after.Resolved && before.Endpoint == after.Endpoint) continue;
            throw SteamWebError.Steam("Close this account’s browser from Misc → Close account browser, then apply the network change. Reopen it to use the new route.");
        }
    }

    /// <summary><c>Result { try settings.route(for: id) }</c>.</summary>
    private static (bool Resolved, ProxyEndpoint? Endpoint) RouteResult(ProxySettings settings, Guid id)
    {
        try { return (true, settings.Route(id)); }
        catch (ProxyError) { return (false, null); }
    }

    public static readonly Uri PasswordManagerURL = new("chrome://password-manager/passwords");

    public async Task CreateSteamAccountAsync(CancellationToken cancellationToken = default)
    {
        if (disposed || !model.Unlocked) return;
        if (ChromeExecutable is null)
        {
            model.ErrorMessage = "Choose Chrome in Browser settings before creating a Steam account.";
            return;
        }
        if (model.CreateSteamRegistrationDraft() is not { } id) return;
        await ResumeSteamRegistrationAsync(id, cancellationToken);
    }

    public Task ResumeSteamRegistrationAsync(Guid accountID, CancellationToken cancellationToken = default) =>
        OpenPageAsync(accountID, action: null, page: null, signup: true, cancellationToken);

    /// <summary>
    /// <paramref name="page"/> replaces the action's default URL only with another launch page,
    /// such as a different backpack expander quantity.
    /// </summary>
    public Task OpenAsync(Guid accountID, BrowserAction action, Uri? page = null, CancellationToken cancellationToken = default) =>
        OpenPageAsync(accountID, action, page, signup: false, cancellationToken);

    public Task OpenPasswordManagerAsync(Guid accountID, CancellationToken cancellationToken = default) =>
        OpenPageAsync(accountID, action: null, page: null, signup: false, cancellationToken);

    private async Task OpenPageAsync(Guid accountID, BrowserAction? action, Uri? page, bool signup, CancellationToken cancellationToken)
    {
        if (disposed || !model.Unlocked || model.Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is not { } account) return;
        if (account.Archived)
        {
            model.ErrorMessage = $"{account.DisplayName} is archived. Restore it first.";
            return;
        }
        if (signup)
        {
            if (!(account.SteamRegistration?.Pending == true && account.Login.Length == 0 && account.Password.Length == 0
                && account.SteamID is null && account.GuardSecrets is null && !account.Archived))
            {
                model.ErrorMessage = "Create a new Steam signup draft from the + menu.";
                return;
            }
        }
        if (!opening.Add(accountID)) return;
        try
        {
            // Windows: closing takes seconds and does not hold the window. The page opens when the browser has gone.
            if (closing.TryGetValue(accountID, out var closed)) await closed;
            try
            {
                _ = model.BrowserProxyFor(accountID);
            }
            catch (Exception error) when (IsThrown(error))
            {
                model.ErrorMessage = error.Message;
                return;
            }
            if (ChromeExecutable is not { } executable)
            {
                model.ErrorMessage = "Missing: Chrome browser. Neither Google Chrome nor Chrome for Testing was found on this PC.";
                return;
            }
            try
            {
                var endpoint = model.BrowserProxyFor(accountID);
                var ext = PrepareExtension();
                // Chrome for Testing is the only browser that takes extensions from the
                // command line, and the only one that names itself just "Chromium".
                var automaticExtension = ProductName(executable) == ChromeForTesting;
                var brand = automaticExtension ? PrepareBrand() : null;
                // Vault may have locked or the account may have changed while the listener started.
                if (!(model.Unlocked && model.Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is { } current
                    && current.Login == account.Login && current.SteamID == account.SteamID)) throw AssistError.Unavailable;
                var profile = AccountBrowser.ProfileDirectory(ProfileRoot, accountID);
                AccountBrowser.CreateProfile(profile, ProfileRoot);
                model.ProtectDataFolder();
                var socketPath = await NativeServer.StartAsync(cancellationToken);
                if (!(model.Unlocked && model.Accounts.FirstOrDefault(candidate => candidate.Id == accountID) == current && !current.Archived
                    && (signup || BrowserPagePolicy.ValidAccountName(current.Login)))) throw AssistError.Unavailable;
                InstallNativeHost(profile, socketPath, accountID, signup);
                var destination = signup ? SteamRegistrationPolicy.Url : action is { } chosen ? page ?? chosen.Url() : PasswordManagerURL;
                if (signup)
                {
                    var port = await Server.StartAsync(cancellationToken);
                    if (!(model.Unlocked && model.Accounts.FirstOrDefault(candidate => candidate.Id == accountID) == current)) throw AssistError.Unavailable;
                    var payload = new JsonObject
                    {
                        ["protocolVersion"] = 2, ["purpose"] = "signup", ["extensionId"] = ExtensionID, ["brand"] = brand is not null,
                        ["accountID"] = accountID.UuidString(), ["targetUrl"] = SteamRegistrationPolicy.Url.OriginalString,
                        ["launchToken"] = LaunchGrants.Issue(accountID, lifetime: 120),
                        ["expiresAt"] = NowMilliseconds() + 120_000,
                    };
                    destination = BootstrapURL(port, payload);
                }
                else if (action is null)
                {
                    var port = await Server.StartAsync(cancellationToken);
                    if (!model.Unlocked) throw AssistError.Unavailable;
                    var payload = new JsonObject
                    {
                        ["protocolVersion"] = 2, ["purpose"] = "passwords", ["extensionId"] = ExtensionID,
                        ["nonce"] = Guid.NewGuid().UuidString(), ["targetUrl"] = PasswordManagerURL.OriginalString,
                        ["expiresAt"] = NowMilliseconds() + 120_000,
                    };
                    destination = BootstrapURL(port, payload);
                }
                else
                {
                    var target = page ?? action.Value.Url();
                    if (!BrowserActionExtensions.IsLaunchPage(target.OriginalString)) throw AssistError.InvalidConfiguration;
                    var port = await Server.StartAsync(cancellationToken);
                    if (!(model.Unlocked && model.Accounts.FirstOrDefault(candidate => candidate.Id == accountID) == current)) throw AssistError.Unavailable;
                    AutomaticFillGrants.Revoke(accountID);
                    var payload = new JsonObject
                    {
                        ["protocolVersion"] = 2, ["purpose"] = "login", ["extensionId"] = ExtensionID, ["brand"] = brand is not null,
                        ["accountID"] = accountID.UuidString(), ["accountName"] = current.Login, ["targetUrl"] = target.OriginalString,
                        ["launchToken"] = LaunchGrants.Issue(accountID, lifetime: 120),
                        ["expiresAt"] = NowMilliseconds() + 120_000,
                    };
                    // Autosave is always on whenever Vault can match the browser to this account.
                    if (current.SteamID is { } steamID && BrowserPagePolicy.ValidSteamID(steamID))
                    {
                        _ = payload.Remove("purpose");
                        foreach (var (key, value) in CaptureGrant(current, steamID, target, port).ToList()) payload[key] = value?.DeepClone();
                    }
                    destination = BootstrapURL(port, payload);
                }
                if (endpoint is not null)
                {
                    if (proxies.GetValueOrDefault(accountID)?.Endpoint != endpoint)
                    {
                        StopProxy(accountID);
                        proxies[accountID] = MakeRelay(endpoint);
                    }
                }
                else
                {
                    StopProxy(accountID);
                }
                // A shared proxy's location was found when it was saved; no lookup for it here.
                BrowserLocale? locale = null;
                if (endpoint is not null)
                {
                    // An account's own port gets a new exit IP every so often, so ask where it exits now.
                    locale = model.ProxySettings.OwnPort(accountID) is not null
                        ? await model.ProxyLocations.CurrentLocaleAsync(endpoint, cancellationToken)
                        : await model.ProxyLocations.LocaleAsync(endpoint, cancellationToken);
                }
                var args = AccountBrowser.Arguments(profile, automaticExtension ? ext : null, destination,
                    proxies.GetValueOrDefault(accountID)?.Port, Server.Port, locale, brand);
                // An existing Chrome process ignores new flags. Reopen only this
                // profile after a lock/restart or route change; its saved tabs survive.
                var processes = Processes;
                var running = (await Task.Run(processes, cancellationToken))
                    .Where(process => AccountBrowser.IsBrowser(process, profile, executable)).ToList();
                if (running.Any(process => !AccountBrowser.MatchesNetwork(process.Arguments, args)))
                {
                    if (!await RequestExit(profile, executable, cancellationToken))
                        throw SteamWebError.Steam("Chrome is still closing. Close this account’s browser and open the page again.");
                }
                if (!(!disposed && model.Unlocked && model.BrowserProxyFor(accountID) == endpoint
                    && model.Accounts.FirstOrDefault(candidate => candidate.Id == accountID) == current)) throw ProxyError.Changed;
                // Chrome rewrites Preferences while it runs, so only edit a closed profile.
                if (running.Count == 0 || !running.Any(process => AccountBrowser.MatchesNetwork(process.Arguments, args)))
                    BrowserLocale.ApplyPreferences(profile, locale, automaticExtension ? ExtensionID : null);
                model.ProtectDataFolder();
                _ = Launch(executable, args, locale?.Environment ?? new Dictionary<string, string>());
                executables[accountID] = executable;
                model.BrowserRunning = model.BrowserRunning.Insert(accountID);
                var opened = signup
                    ? "Complete Steam signup in Chrome. Vault saves the email, country, login and password as you enter them."
                    : $"Opened {action?.Title() ?? "Chrome passwords"} for {current.DisplayName}" + (endpoint is null ? "" : " through the saved proxy");
                model.StatusMessage = opened + (locale is null ? "" : $" · {locale.CountryName} time and language")
                    + (endpoint is not null && locale is null ? " · Vault is still finding where this proxy exits, so Chrome uses this PC’s time and language this time" : "");
            }
            catch (OperationCanceledException)
            {
                // Swift never cancels this task. A cancelled one leaves nothing behind and reports nothing.
                StopProxy(accountID);
                Revoke(accountID);
                throw;
            }
            catch (Exception error) when (IsThrown(error))
            {
                StopProxy(accountID);
                Revoke(accountID);
                model.ErrorMessage = error.Message;
            }
        }
        finally
        {
            _ = opening.Remove(accountID);
        }
    }

    /// <summary><c>proxies.removeValue(forKey: accountID)?.stop()</c>.</summary>
    private void StopProxy(Guid accountID)
    {
        if (proxies.Remove(accountID, out var proxy)) proxy.Dispose();
    }

    /// <summary>The page of Vault's own listener that hands <paramref name="payload"/> to the extension, in its fragment.</summary>
    private static Uri BootstrapURL(ushort port, JsonObject payload)
    {
        var fragment = SwiftString.AddingPercentEncoding(VaultJson.SerializeToString(payload, sortedKeys: true), IsFragmentAllowed);
        return new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/browser/capture#{fragment}"));
    }

    /// <summary><c>CharacterSet.urlFragmentAllowed</c>, which <c>URLComponents.fragment</c> keeps as it is.</summary>
    internal static bool IsFragmentAllowed(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or '-' or '.' or '/' or ':' or ';' or '=' or '?' or '@' or '_' or '~';

    /// <summary><c>Date().timeIntervalSince1970 * 1000</c>.</summary>
    private static double NowMilliseconds() => DateTimeOffset.UtcNow.ToUnixSeconds() * 1000;

    /// <summary>
    /// Swift's <c>close(accountID:)</c>. Everything the browser holds stops working before this returns; the
    /// browser itself closes in a task, because that takes seconds on Windows.
    /// </summary>
    public void Close(Guid accountID)
    {
        // Revoked here, in this call: a task would only start in the dispatcher's next turn.
        var closed = CloseAsync(accountID);
        // The task is only there so that a failure nobody expected is reported like any other.
        if (!closed.IsCompletedSuccessfully) _ = VaultTask.Run(() => closed);
    }

    /// <summary><see cref="Close"/> for a caller that waits for the browser to be closed.</summary>
    internal Task CloseAsync(Guid accountID, CancellationToken cancellationToken = default)
    {
        Revoke(accountID);
        StopProxy(accountID);
        // A second request while the first is still closing waits for the first.
        if (closing.TryGetValue(accountID, out var running)) return running;
        if ((executables.GetValueOrDefault(accountID) ?? ChromeExecutable) is not { } executable) return Task.CompletedTask;
        var task = CloseBrowserAsync(accountID, executable, cancellationToken);
        if (!task.IsCompleted) closing[accountID] = task;
        return task;
    }

    private async Task CloseBrowserAsync(Guid accountID, string executable, CancellationToken cancellationToken)
    {
        try
        {
            var count = await CloseBrowser(AccountBrowser.ProfileDirectory(ProfileRoot, accountID), executable, cancellationToken);
            if (disposed) return;
            model.BrowserRunning = model.BrowserRunning.Remove(accountID);
            model.StatusMessage = count == 0 ? "This account’s browser is already closed" : "Closed this account’s browser";
        }
        catch (Exception error) when (IsThrown(error))
        {
            if (!disposed) model.ErrorMessage = error.Message;
        }
        finally
        {
            _ = closing.Remove(accountID);
        }
    }

    /// <summary>Throws <see cref="ProxyError"/>.</summary>
    public void RequireBrowserRoute(Guid accountID)
    {
        if (disposed) throw ProxyError.Locked;
        if (model.BrowserProxyFor(accountID) is { } endpoint)
        {
            if (proxies.GetValueOrDefault(accountID)?.Endpoint != endpoint) throw ProxyError.BrowserRelay;
        }
    }

    public void RefreshStatus(Guid accountID)
    {
        if ((executables.GetValueOrDefault(accountID) ?? ChromeExecutable) is not { } executable) return;
        IReadOnlyList<BrowserProcessInfo> processes;
        try
        {
            processes = Processes();
        }
        catch (AssistError)
        {
            return;
        }
        var running = AccountBrowser.ProfileProcesses(processes, AccountBrowser.ProfileDirectory(ProfileRoot, accountID), executable).Count > 0;
        if (disposed) return;
        model.BrowserRunning = running ? model.BrowserRunning.Insert(accountID) : model.BrowserRunning.Remove(accountID);
    }

    public void RevealExtension()
    {
        try
        {
            var folder = PrepareExtension();
            _ = VaultTask.Run(() => OpenFolder(folder));
        }
        catch (Exception error) when (IsThrown(error))
        {
            if (!disposed) model.ErrorMessage = error.Message;
        }
    }

    private string PrepareExtension()
    {
        if (installedExtension is { } installed) return installed;
        var source = Path.Combine(ResourcesFolder, "LoginAssist");
        if (!(VaultJson.ParseObject(File.ReadAllBytes(Path.Combine(source, "manifest.json"))) is { } manifest
            && Text(manifest["key"]) is { } key && SwiftBase64.Decode(key) is { } keyBytes
            && manifest["background"] is JsonObject background
            && Text(background["service_worker"]) is { } worker
            && WorkerName().IsMatch(worker))) throw AssistError.Unavailable;
        ExtensionID = string.Concat(SHA256.HashData(keyBytes).Take(16).SelectMany(value => new[] { value >> 4, value & 15 })
            .Select(nibble => (char)('a' + nibble)));
        CaptureTokens = new BrowserCaptureTokens(ExtensionID);
        var destination = Path.Combine(support, "LoginAssist");
        _ = Directory.CreateDirectory(destination);
        model.ProtectDataFolder();
        // The worker filename changes with its contents. Chrome otherwise keeps
        // running a cached worker across restarts of an existing account profile.
        foreach (var file in new[] { worker, "identity.js", "capture.js", "backpack.js", "signup.js", "launch.js", "fill.js", "popup.html", "popup.js", "popup.css", "manifest.json" })
        {
            BrowserFiles.WriteAtomically(Path.Combine(destination, file), File.ReadAllBytes(Path.Combine(source, file)));
        }
        try
        {
            File.Delete(Path.Combine(destination, "launcher.js"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // try?: an old file that stays is not loaded by the manifest.
        }
        installedExtension = destination;
        Server.Handler = request => disposed ? BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Vault unavailable" }, status: 403) : Handle(request);
        return destination;
    }

    /// <summary>
    /// Copies the extension that makes Chrome for Testing report the Google
    /// Chrome brand. It has no access to Vault and holds no account data.
    /// </summary>
    private string PrepareBrand()
    {
        if (installedBrand is { } installed) return installed;
        var source = Path.Combine(ResourcesFolder, "BrowserBrand");
        if (!(VaultJson.ParseObject(File.ReadAllBytes(Path.Combine(source, "manifest.json"))) is { } manifest
            && Text((manifest["background"] as JsonObject)?["service_worker"]) is { } worker
            && WorkerName().IsMatch(worker))) throw AssistError.Unavailable;
        var destination = Path.Combine(support, "BrowserBrand");
        _ = Directory.CreateDirectory(destination);
        model.ProtectDataFolder();
        foreach (var file in new[] { worker, "brand.js", "manifest.json" })
        {
            BrowserFiles.WriteAtomically(Path.Combine(destination, file), File.ReadAllBytes(Path.Combine(source, file)));
        }
        installedBrand = destination;
        return destination;
    }

    /// <summary>The write-only grant that lets this account's browser save the details it shows.</summary>
    private JsonObject CaptureGrant(Account account, string steamID, Uri target, ushort port)
    {
        var binding = new AssistBinding(account.Id, account.Login, steamID, target.OriginalString);
        if (CaptureTokens is not { } tokens) throw AssistError.Unavailable;
        var token = tokens.Issue(binding);
        return new JsonObject
        {
            ["steamid64"] = steamID,
            ["endpoint"] = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/api/browser/capture"),
            ["token"] = token,
            ["expiresAt"] = NowMilliseconds() + BrowserCaptureTokens.Lifetime * 1000,
            ["selected"] = new JsonArray([.. SwiftEnum.AllCases<SteamDetail>().Select(detail => (JsonNode?)JsonValue.Create(detail.RawValue()))]),
        };
    }

    private void InstallNativeHost(string profile, string socketPath, Guid accountID, bool signup = false)
    {
        var source = BridgeExecutable;
        if (!IsExecutableFile(source)) throw AssistError.Unavailable;
        if (signup)
        {
            Revoke(accountID);
        }
        else
        {
            RegistrationGrants.Revoke(accountID);
            _ = activeRegistrations.Remove(accountID);
        }
        var token = (signup ? RegistrationGrants : CredentialGrants).Issue(accountID);
        var configuration = new BrowserNativeConfiguration { SocketPath = socketPath, Token = token, ExtensionOrigin = "chrome-extension://" + ExtensionID };
        BrowserNativeInstallation.Install(profile, source, configuration, ManifestDirectory, ProfileRoot, NativeHostRegistry,
            BrowserNativeInstallation.RegistryBases);
    }

    private sealed record NativeRequest
    {
        [JsonPropertyName("action")] public required string Action { get; init; }
        [JsonPropertyName("pageURL")] public string? PageURL { get; init; }
        [JsonPropertyName("accountID")] public Guid? AccountID { get; init; }
        [JsonPropertyName("accountName")] public string? AccountName { get; init; }
        [JsonPropertyName("observedAccountName")] public string? ObservedAccountName { get; init; }
        [JsonPropertyName("observedSteamID")] public string? ObservedSteamID { get; init; }
        [JsonPropertyName("launchToken")] public string? LaunchToken { get; init; }
        [JsonPropertyName("registration")] public SteamRegistrationInput? Registration { get; init; }
        [JsonPropertyName("overlayPage")] public BrowserAutofillState.Page? OverlayPage { get; init; }
        [JsonPropertyName("commandID")] public Guid? CommandID { get; init; }
        [JsonPropertyName("success")] public bool? Success { get; init; }

        /// <summary>Never prints a token or a signup password (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<NativeRequest: redacted>";
    }

    private sealed record NativeEnvelope
    {
        [JsonPropertyName("token")] public required string Token { get; init; }
        [JsonPropertyName("request")] public required NativeRequest Request { get; init; }

        /// <summary>Never prints the token (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<NativeEnvelope: redacted>";
    }

    /// <summary>Called only by the private named pipe, never the HTTP capture listener.</summary>
    public Task<byte[]> HandleNativeMessageAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Task.FromResult(HandleNativeMessage(data));
    }

    private byte[] HandleNativeMessage(byte[] data)
    {
        try
        {
            var input = VaultJson.Decode<NativeEnvelope>(data);
            var request = input.Request;
            if (GrantedAccount(RegistrationGrants, input.Token) is { } registrationID)
            {
                try
                {
                    return HandleRegistrationMessage(registrationID, request.Action, request.AccountID, request.PageURL, request.LaunchToken,
                        request.Registration, request.ObservedAccountName, request.ObservedSteamID);
                }
                catch (SteamWebError error)
                {
                    if (!disposed)
                        model.BrowserCaptureNotices = model.BrowserCaptureNotices.SetItem(registrationID, new BrowserCaptureNotice(error.Message, Successful: false));
                    throw;
                }
            }
            var id = CredentialGrants.AccountID(input.Token);
            if (disposed || !model.Unlocked || model.Accounts.FirstOrDefault(candidate => candidate.Id == id) is not { } account
                || account.Archived || !BrowserPagePolicy.ValidAccountName(account.Login)) throw AssistError.Denied;
            RequireBrowserRoute(id);
            var result = new JsonObject
            {
                ["ok"] = true, ["accountID"] = id.UuidString(), ["accountName"] = account.Login,
                ["displayName"] = account.DisplayName, ["steamid64"] = account.SteamID ?? "",
                ["hasPassword"] = account.Password.Length > 0, ["hasGuard"] = account.HasGuard,
            };
            if (request.Action == "overlayPoll")
            {
                if (!(request.AccountID == id && request.AccountName == account.Login
                    && request.OverlayPage is { } page
                    && (page.PageURL?.CharacterCount() ?? 0) <= 4096 && (page.DocumentID?.CharacterCount() ?? 0) <= 128
                    && (page.Screen is null || OverlayScreens.Contains(page.Screen)))) throw AssistError.Denied;
                if (page.Screen is "login" or "guard")
                {
                    if (!(page.PageURL is { } url && BrowserPagePolicy.IsLoginPage(url)
                        && page.TabID is not null && page.DocumentID is { Length: > 0 })) throw AssistError.Denied;
                }
                if (!autofillStates.TryGetValue(id, out var state))
                {
                    state = new BrowserAutofillState();
                    autofillStates[id] = state;
                }
                state.Update(account, page);
                ShowAutofill(account, state);
                // A click is valid only while this exact account browser stays in front.
                if (overlayAccountID == id && ReceiptOverlay.Panel?.IsVisible == true
                    && (executables.GetValueOrDefault(id) ?? ChromeExecutable) is { } executable
                    && ReceiptOverlay.IsFront(AccountBrowser.ProfileDirectory(ProfileRoot, id), executable))
                {
                    // An optional assigned to a dictionary value: no command, no key.
                    if (state.TakeCommand() is { } command) result["command"] = command;
                }
            }
            else if (request.Action == "overlayResult")
            {
                if (!(request.AccountID == id && request.AccountName == account.Login
                    && request.CommandID is { } commandID && request.Success is { } success)) throw AssistError.Denied;
                if (autofillStates.TryGetValue(id, out var state)) state.Complete(commandID, success);
            }
            else if (request.Action == "captureReceipts")
            {
                if (!(request.AccountID == id && request.AccountName == account.Login)) throw AssistError.Denied;
                var receipts = new JsonArray();
                foreach (var receipt in model.BrowserCaptureReceipts.Get(id) ?? ValueList<BrowserCaptureReceipt>.Empty)
                {
                    var proposed = (JsonArray)receipts.DeepClone();
                    proposed.Add(receipt.Json);
                    if (!(VaultJson.Serialize(proposed).Length < 48_000)) break;
                    receipts = proposed;
                }
                result["receipts"] = receipts;
                if (model.BrowserCaptureNotices.Get(id) is { } notice)
                    result["notice"] = new JsonObject { ["message"] = notice.Message, ["successful"] = notice.Successful };
            }
            else if (request.Action == "prepareLogin")
            {
                if (!(request.AccountID == id && request.AccountName == account.Login
                    && request.LaunchToken is { } token)) throw AssistError.Denied;
                LaunchGrants.Consume(token, id);
                result["fillToken"] = AutomaticFillGrants.Issue(id, lifetime: 120);
                result["expiresAt"] = NowMilliseconds() + 120_000;
            }
            else if (request.Action != "context")
            {
                if (!(request.PageURL is { } pageURL && BrowserPagePolicy.IsLoginPage(pageURL)
                    && request.AccountID == id && request.AccountName == account.Login
                    && (request.ObservedSteamID is null || request.ObservedSteamID.Length == 0 || request.ObservedSteamID == account.SteamID)
                    && (request.ObservedAccountName is null || request.ObservedAccountName.Length == 0
                        || AccountImporter.SameIgnoringCase(request.ObservedAccountName, account.Login)))) throw AssistError.Denied;
                if (request.Action is "login" or "autoLogin")
                {
                    if (account.Password.Length == 0) throw AssistError.Unavailable;
                    if (request.Action == "autoLogin")
                    {
                        if (request.LaunchToken is not { } token) throw AssistError.Denied;
                        AutomaticFillGrants.Consume(token, id);
                    }
                    result["password"] = account.Password;
                }
                else if (request.Action == "guardCode")
                {
                    if (!(request.ObservedAccountName is { } observed && AccountImporter.SameIgnoringCase(observed, account.Login)
                        && account.GuardSecrets?.SharedSecretData is { } secret)) throw AssistError.Denied;
                    try
                    {
                        var time = SteamTime.Shared.Now();
                        if (!(model.Unlocked && GrantedAccount(CredentialGrants, input.Token) == id
                            && model.Accounts.FirstOrDefault(candidate => candidate.Id == id) == account)) throw AssistError.Denied;
                        var remaining = SteamGuard.SecondsRemaining(time);
                        if (!(remaining > 3))
                        {
                            return BrowserHTTPResponse.Json(new JsonObject
                            {
                                ["ok"] = false,
                                ["error"] = "The Guard code is about to change. Wait a few seconds, then click Autofill code again.",
                            }).Body;
                        }
                        result["code"] = SteamGuard.Code(secret, time);
                        result["expiresAt"] = NowMilliseconds() + (double)remaining * 1000;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(secret);
                    }
                }
                else
                {
                    throw AssistError.Denied;
                }
            }
            return BrowserHTTPResponse.Json(result).Body;
        }
        catch (Exception error) when (IsThrown(error))
        {
            return BrowserHTTPResponse.Json(new JsonObject
            {
                ["ok"] = false,
                ["error"] = "Unlock Vault and reopen this account’s browser from Vault. Check that the Steam login belongs to this account.",
            }).Body;
        }
    }

    /// <summary><c>try? grants.accountID(for: token)</c>.</summary>
    private static Guid? GrantedAccount(BrowserCredentialGrants grants, string token)
    {
        try { return grants.AccountID(token); }
        catch (AssistError) { return null; }
    }

    private byte[] HandleRegistrationMessage(Guid id, string action, Guid? requestedID, string? page, string? launchToken,
        SteamRegistrationInput? values, string? observedName, string? steamID)
    {
        if (disposed || !model.Unlocked || model.Accounts.FirstOrDefault(candidate => candidate.Id == id) is not { } account
            || account.Archived || account.SteamRegistration is not { Pending: true }
            || account.Login.Length != 0 || account.Password.Length != 0 || account.SteamID is not null) throw AssistError.Denied;
        RequireBrowserRoute(id);
        if (action == "prepareSignup")
        {
            if (!(requestedID == id && launchToken is not null)) throw AssistError.Denied;
            LaunchGrants.Consume(launchToken, id);
            _ = activeRegistrations.Add(id);
        }
        else
        {
            if (!activeRegistrations.Contains(id)) throw AssistError.Denied;
            if (action == "captureReceipts")
            {
                if (requestedID != id) throw AssistError.Denied;
                return BrowserHTTPResponse.Json(new JsonObject
                {
                    ["ok"] = true, ["accountID"] = id.UuidString(), ["accountName"] = "",
                    ["displayName"] = account.DisplayName, ["receipts"] = new JsonArray(),
                    ["notice"] = new JsonObject
                    {
                        ["successful"] = false,
                        ["message"] = model.BrowserCaptureNotices.Get(id)?.Message ?? "Signup capture is active. Review the encrypted draft in Vault.",
                    },
                }).Body;
            }
            else if (action != "context")
            {
                if (!(requestedID == id && page is not null && BrowserPagePolicy.IsSteamPage(page))) throw AssistError.Denied;
                if (action == "signupCapture")
                {
                    if (!(SteamRegistrationPolicy.IsSignupPage(page) && values is not null)) throw AssistError.Denied;
                    model.CaptureSteamRegistration(id, values);
                    model.BrowserCaptureNotices = model.BrowserCaptureNotices.Remove(id);
                }
                else if (action == "signupComplete")
                {
                    if (steamID is null) throw AssistError.Denied;
                    model.FinishSteamRegistration(id, observedName, steamID);
                    var reply = new JsonObject { ["ok"] = true, ["complete"] = true };
                    // Saving the new login revoked every grant of this browser. Give it the
                    // capture grant a reopen from Vault would, so a details page opened right
                    // after signup is saved too. The signup itself is saved either way.
                    var target = BrowserAction.Steam.Url();
                    if (model.Accounts.FirstOrDefault(candidate => candidate.Id == id) is { SteamID: { } createdSteamID } created
                        && Server.Port is { } port && TryCaptureGrant(created, createdSteamID, target, port) is { } capture)
                    {
                        capture["accountID"] = id.UuidString();
                        capture["accountName"] = created.Login;
                        capture["targetUrl"] = target.OriginalString;
                        reply["capture"] = capture;
                    }
                    return BrowserHTTPResponse.Json(reply).Body;
                }
                else if (action != "signupContext")
                {
                    throw AssistError.Denied;
                }
            }
        }
        // Never send draft credentials back to a content script or popup.
        return BrowserHTTPResponse.Json(new JsonObject
        {
            ["ok"] = true, ["accountID"] = id.UuidString(), ["accountName"] = "",
            ["displayName"] = account.DisplayName, ["signup"] = true, ["hasPassword"] = false, ["hasGuard"] = false,
            ["expiresAt"] = NowMilliseconds() + BrowserCredentialGrants.Lifetime * 1000,
        }).Body;
    }

    /// <summary><c>try? captureGrant(…)</c>.</summary>
    private JsonObject? TryCaptureGrant(Account account, string steamID, Uri target, ushort port)
    {
        try { return CaptureGrant(account, steamID, target, port); }
        catch (AssistError) { return null; }
    }

    // Legacy credential endpoints intentionally no longer exist.
    private BrowserHTTPResponse Handle(BrowserHTTPRequest request)
    {
        if (request.Path is "/api/browser/capture" or "/api/browser/capture/status") return HandleCapture(request);
        if (request.Method == "GET" && request.Path == "/browser/capture")
        {
            return new BrowserHTTPResponse(headers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Content-Type"] = "text/html; charset=utf-8",
                ["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'",
            }, body: Encoding.UTF8.GetBytes(BootstrapHTML));
        }
        return BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Rejected" }, status: 403);
    }

    private sealed record CaptureRequest
    {
        [JsonPropertyName("token")] public required string Token { get; init; }
        [JsonPropertyName("accountID")] public required Guid AccountID { get; init; }
        [JsonPropertyName("accountName")] public required string AccountName { get; init; }
        [JsonPropertyName("steamid64")] public required string Steamid64 { get; init; }
        [JsonPropertyName("observedSteamid64")] public required string ObservedSteamid64 { get; init; }
        [JsonPropertyName("targetUrl")] public required string TargetUrl { get; init; }
        [JsonPropertyName("pageUrl")] public required string PageUrl { get; init; }
        [JsonPropertyName("detail")] public required SteamDetail Detail { get; init; }
        [JsonPropertyName("value")] public string? Value { get; init; }
        [JsonPropertyName("status")] public BrowserCaptureStatus? Status { get; init; }
        [JsonPropertyName("redemptionConfirmed")] public bool? RedemptionConfirmed { get; init; }

        /// <summary>Never prints the token or the captured value (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<CaptureRequest: redacted>";
    }

    public BrowserHTTPResponse HandleCapture(BrowserHTTPRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CaptureTokens is not { } captureTokens || request.Headers.GetValueOrDefault("origin") != captureTokens.ExtensionOrigin)
            return BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Rejected" }, status: 403);
        var cors = new Dictionary<string, string>(StringComparer.Ordinal) { ["Access-Control-Allow-Origin"] = captureTokens.ExtensionOrigin, ["Vary"] = "Origin" };
        if (request.Method == "OPTIONS")
        {
            return new BrowserHTTPResponse(status: 204, headers: Merging(cors, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Access-Control-Allow-Methods"] = "POST", ["Access-Control-Allow-Headers"] = "content-type", ["Access-Control-Allow-Private-Network"] = "true",
            }));
        }
        BrowserHTTPResponse response;
        try
        {
            if (!(request.Method == "POST" && request.Headers.GetValueOrDefault("content-type") is { } contentType
                && ModelText.Lowercased(contentType) == "application/json")) throw AssistError.Denied;
            var input = VaultJson.Decode<CaptureRequest>(request.Body);
            var binding = new AssistBinding(input.AccountID, input.AccountName, input.Steamid64, input.TargetUrl);
            var statusOnly = request.Path.EndsWith("/status", StringComparison.Ordinal);
            captureTokens.Validate(input.Token, binding, request.Headers.GetValueOrDefault("origin") ?? "",
                statusOnly ? input.Steamid64 : input.ObservedSteamid64, input.PageUrl);
            if (disposed || !model.Unlocked || model.Accounts.FirstOrDefault(candidate => candidate.Id == input.AccountID) is not { } account
                || account.Login != input.AccountName || account.SteamID != input.Steamid64 || account.Archived
                || !SteamCapturePolicy.Allows(input.Detail, input.PageUrl)) throw AssistError.Denied;
            RequireBrowserRoute(account.Id);
            if (statusOnly)
            {
                if (input.Status is not { } status) throw AssistError.Denied;
                model.ReportBrowserCaptureStatus(status, account.Id, input.Detail, input.ObservedSteamid64);
                response = BrowserHTTPResponse.Json(new JsonObject { ["ok"] = true });
            }
            else
            {
                if (input.Value is not { } value) throw AssistError.Denied;
                var result = model.CaptureSteamDetail(input.AccountID, input.Steamid64, input.PageUrl, input.Detail, value,
                    redemptionConfirmed: input.RedemptionConfirmed == true);
                response = BrowserHTTPResponse.Json(new JsonObject { ["ok"] = true, ["outcome"] = result.Outcome.RawValue() });
            }
        }
        catch (Exception error) when (IsThrown(error))
        {
            var message = error is SteamWebError ? error.Message : "Auto-save is unavailable. Unlock Vault and reopen this account’s page from Vault.";
            response = BrowserHTTPResponse.Json(new JsonObject { ["error"] = message }, status: error is SteamWebError ? 503 : 403);
        }
        return response with { Headers = Merging(response.Headers, cors) };
    }

    /// <summary><c>first.merging(second) { _, new in new }</c>.</summary>
    private static Dictionary<string, string> Merging(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second)
    {
        var merged = new Dictionary<string, string>(first, StringComparer.Ordinal);
        foreach (var (key, value) in second) merged[key] = value;
        return merged;
    }

    /// <summary>
    /// Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: <see cref="Lock"/>, then
    /// stops both servers, every relay and the overlay for good. Account browsers keep running.
    /// </summary>
    public void Dispose()
    {
        if (disposed) return;
        Lock();
        disposed = true;
        NativeServer.Handler = null;
        Server.Handler = null;
        ReceiptOverlay.Dispose();
    }

    /// <summary><c>value as? String</c>.</summary>
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary><c>FileManager.default.isExecutableFile(atPath:)</c>: a file that is there. Windows has no executable bit.</summary>
    private static bool IsExecutableFile(string path) => path.Length > 0 && File.Exists(path);

    /// <summary>The product a program says it is ("Google Chrome for Testing"), or null when the file cannot be read or does not say.</summary>
    internal static string? ReadProductName(string executable)
    {
        try { return FileVersionInfo.GetVersionInfo(executable).ProductName is { Length: > 0 } name ? name : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// Whether Swift's <c>catch</c> would see this failure: an error that was thrown, not what a programming
    /// mistake raises in .NET (a trap in Swift), a part another package has not written yet, or a cancelled task.
    /// </summary>
    private static bool IsThrown(Exception error) => error is not (OperationCanceledException or NotImplementedException
        or NullReferenceException or InvalidCastException or IndexOutOfRangeException or ArgumentException or OverflowException
        or OutOfMemoryException or StackOverflowException or AccessViolationException);

    // Swift writes the pattern with `$`, which also matches before a final "\n"; a file name never ends in one.
    [GeneratedRegex(@"^background(?:-[a-f0-9]+)?\.js\z", RegexOptions.CultureInvariant)]
    private static partial Regex WorkerName();

    internal const string BootstrapHTML =
        """
        <!doctype html><html><head><meta charset="utf-8"><meta name="referrer" content="no-referrer"><title>Vault · Steam browser</title>
        <style>body{background:#191b1f;color:#eee;font:15px system-ui;max-width:520px;margin:12vh auto;padding:24px}h1{font-size:24px}p{color:#aeb6c1;line-height:1.6}button{background:#1678ee;color:white;border:0;border-radius:8px;padding:12px 18px;cursor:pointer}</style></head>
        <body><h1>Opening your Steam account…</h1><p id="status">Connecting your account’s autofill and autosave.</p><button id="continue" hidden>Continue without autofill or autosave</button>
        <script>(()=>{const status=document.getElementById('status');const button=document.getElementById('continue');try{const payload=JSON.parse(decodeURIComponent(location.hash.slice(1)));history.replaceState(null,'',location.pathname);
        const target=new URL(payload.targetUrl);const passwords=payload.purpose==='passwords'&&target.href==='chrome://password-manager/passwords';const backpack=['https://backpack.tf','https://next.backpack.tf'].includes(target.origin)&&/^\/account\/api-access\/?$/.test(target.pathname)&&!target.search&&!target.hash;if((!passwords&&!backpack&&!['https://steamcommunity.com','https://store.steampowered.com'].includes(target.origin))||target.username||target.password)throw Error('Invalid destination');if(passwords){status.textContent='Opening Chrome Password Manager…';button.textContent='Open Chrome and enter chrome://password-manager/passwords';}
        const fail=()=>{if(passwords){status.textContent='The Vault extension is not ready. Enter chrome://password-manager/passwords in this tab’s address bar to open Chrome’s password manager. Restart the account browser after updating the extension.';button.hidden=true;return;}status.textContent='The Vault extension is not ready. Close the account browser and reopen it from Vault after updating. Use Chrome for Testing for automatic setup, or load Vault’s extension from chrome://extensions in this account profile, then reopen the browser from Vault.';button.hidden=payload.purpose==='signup';button.onclick=()=>location.replace(target.href)};
        const deadline=Math.min(payload.expiresAt,Date.now()+12000);
        const branded=()=>!payload.brand||!navigator.userAgentData||navigator.userAgentData.brands.some(entry=>entry.brand==='Google Chrome');
        const go=()=>{const until=Date.now()+3000;const wait=()=>{if(branded()||Date.now()>=until)location.replace(target.href);else setTimeout(wait,25)};wait()};
        let loginReady=false;
        const attempt=()=>{if(Date.now()>=deadline){fail();return;}if(!globalThis.chrome?.runtime?.sendMessage){setTimeout(attempt,250);return;}
        if(payload.purpose==='signup'){chrome.runtime.sendMessage(payload.extensionId,{type:'VAULT_PREPARE_SIGNUP',...payload},response=>{if(!chrome.runtime.lastError&&response?.ok){go();return;}setTimeout(attempt,250)});return;}
        if(payload.launchToken&&!loginReady){chrome.runtime.sendMessage(payload.extensionId,{type:'VAULT_PREPARE_LOGIN',...payload},response=>{if(!chrome.runtime.lastError&&response?.ok)loginReady=true;setTimeout(attempt,loginReady?0:250)});return;}
        if(payload.purpose==='login'){if(loginReady)go();else fail();return;}
        chrome.runtime.sendMessage(payload.extensionId,{type:passwords?'VAULT_OPEN_PASSWORDS':'VAULT_PREPARE',...payload},response=>{if(chrome.runtime.lastError||!response?.ok||(!passwords&&!response.captureReady)||response.protocolVersion!==2){setTimeout(attempt,250);return;}if(!passwords)go()});};attempt();
        }catch{status.textContent='This launch has expired. Reopen the account browser from Vault.'}})();</script></body></html>
        """;
}
