using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ProxySettingsPane: View` in Sources/VaultApp/ProxySettingsView.swift.

/// <summary>
/// The network settings: for the whole vault, or with <c>AccountID</c> for one account.
/// The same editor serves global settings and an account's Network tab.
/// </summary>
public partial class ProxySettingsPane : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<ProxySettingsPane, Guid?>(nameof(AccountID));

    /// <summary>The protocol picker: <c>ForEach(ProxyEndpoint.Kind.allCases)</c> with <c>$0.title</c>.</summary>
    public static IReadOnlyList<ProxyKindOption> Kinds { get; } =
        [.. SwiftEnum.AllCases<ProxyEndpointKind>().Select(kind => new ProxyKindOption(kind, kind.Title()))];

    /// <summary>The account route picker.</summary>
    public static IReadOnlyList<ProxyRouteOption> RouteModes { get; } =
    [
        new(AccountProxyRuleMode.Inherit, "Use global"),
        new(AccountProxyRuleMode.Direct, "Direct / off"),
        new(AccountProxyRuleMode.Custom, "Custom proxy"),
    ];

    private ProxySettings draft = new();
    private ProxySettings baseline = new();
    private string? feedback;
    private bool failed;
    private bool testing;
    private ProxyExitLocationRow? exitRow;

    public ProxySettingsPane()
    {
        InitializeComponent();
        OnChange(() => AccountID, Reload);
        OnChange(() => Model.Unlocked, Reload);
        OnChange(() => Model.ProxySettings, () =>
        {
            if (!Dirty) Reload();
            else
            {
                Feedback = "Network settings changed in another window. Revert to load the latest settings.";
                Failed = true;
            }
        });
        // The exit location row exists exactly while Swift's `if !dirty, let saved = savedEndpoint` holds, so
        // that its onAppear (find where the proxy exits) runs when it comes on screen; a new saved endpoint
        // is handed to the row that is there, as SwiftUI keeps the view and passes the new value.
        OnChange(() => ExitEndpoint, (_, current) =>
        {
            if (current is null) Row = null;
            else if (Row is null) Row = new ProxyExitLocationRow { Endpoint = current };
            else Row.Endpoint = current;
        }, initial: true);
    }

    public Guid? AccountID
    {
        get => (Guid?)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    // MARK: State

    public ProxySettings Draft
    {
        get => draft;
        private set => SetState(ref draft, value);
    }

    private ProxySettings Baseline
    {
        get => baseline;
        set => SetState(ref baseline, value);
    }

    public string? Feedback
    {
        get => feedback;
        private set => SetState(ref feedback, value);
    }

    public bool Failed
    {
        get => failed;
        private set => SetState(ref failed, value);
    }

    public bool Testing
    {
        get => testing;
        private set => SetState(ref testing, value);
    }

    // MARK: Swift's computed properties

    private AccountProxyRule Rule => AccountID is { } id ? Draft.Rule(id) : new AccountProxyRule();

    public bool Active => AccountID is { } id ? Draft.RequiresProxy(id) : Draft.Enabled;

    public bool SavedActive => AccountID is { } id ? Model.ProxySettings.RequiresProxy(id) : Model.ProxySettings.Enabled;

    public bool Dirty => Draft != Baseline;

    /// <summary>The proxy this pane's saved settings route through, if any.</summary>
    public ProxyEndpoint? SavedEndpoint
    {
        get
        {
            var settings = Model.ProxySettings;
            if (AccountID is { } id)
            {
                if (!settings.RequiresProxy(id)) return null;
                // Swift: (try? settings.route(for: accountID)) ?? nil. Route throws only ProxyError.
                try { return settings.Route(id); }
                catch (ProxyError) { return null; }
            }
            return settings.Enabled ? settings.Endpoint : null;
        }
    }

    public bool Custom => AccountID is null || Rule.Mode == AccountProxyRuleMode.Custom;

    private ProxyEndpoint Endpoint
    {
        get => AccountID is null ? Draft.Endpoint : Rule.Endpoint;
        set
        {
            if (AccountID is { } id) Draft = Draft with { Accounts = Draft.Accounts.SetItem(id.UuidString(), Rule with { Endpoint = value }) };
            else Draft = Draft with { Endpoint = value };
        }
    }

    // MARK: What the XAML shows

    public bool Unlocked => Model.Unlocked;

    public bool IsGlobal => AccountID is null;

    public bool IsAccount => AccountID is not null;

    public string HeroTitle => $"{(AccountID is null ? "Global" : "Account")} connection";

    /// <summary>The colour of the status dot: <c>dirty ? .orange : savedActive ? accent : .secondary</c>.</summary>
    public string StatusDot => Dirty ? "dirty" : SavedActive ? "active" : "direct";

    public string StatusText => Dirty ? "Unsaved changes" : SavedActive ? "Proxy required" : "Direct connection";

    public string MiddleNodeTitle => Active ? "Proxy" : "Direct";

    public string MiddleNodeIcon => Active ? "server.rack" : "network";

    public AccountProxyRuleMode RouteMode
    {
        get => Rule.Mode;
        set
        {
            if (AccountID is not { } id) return;
            Draft = Draft with { Accounts = Draft.Accounts.SetItem(id.UuidString(), Rule with { Mode = value }) };
        }
    }

    public IReadOnlyList<ProxyRouteOption> RouteModeOptions => RouteModes;

    public IReadOnlyList<ProxyKindOption> KindOptions => Kinds;

    public string RouteDescription
    {
        get
        {
            if (AccountID is not { } id) return "";
            return Rule.Mode switch
            {
                AccountProxyRuleMode.Inherit => $"Follows the global default, currently {(Draft.Enabled ? "proxy enabled" : "direct")}.{OwnPortNote(id)}",
                AccountProxyRuleMode.Direct => "Proxy is disabled for this account. Steam will see your direct connection’s IP, even if the global proxy is on.",
                _ => "A dedicated proxy for this account. It stays enabled even when the global proxy is off.",
            };
        }
    }

    public bool GlobalEnabled
    {
        get => Draft.Enabled;
        set => Draft = Draft with { Enabled = value };
    }

    public bool HasOverrides => IsGlobal && Draft.Accounts.Values.Any(rule => rule.Mode != AccountProxyRuleMode.Inherit);

    public string OverridesText
    {
        get
        {
            var direct = Draft.Accounts.Values.Count(rule => rule.Mode == AccountProxyRuleMode.Direct);
            var custom = Draft.Accounts.Values.Count(rule => rule.Mode == AccountProxyRuleMode.Custom);
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{custom} custom · {direct} explicitly direct");
        }
    }

    public ProxyEndpointKind Kind
    {
        get => Endpoint.Kind;
        set => Endpoint = Endpoint with { Kind = value };
    }

    public string Host
    {
        get => Endpoint.Host;
        set => Endpoint = Endpoint with { Host = value ?? "" };
    }

    public string Port
    {
        get => Endpoint.Port;
        set => Endpoint = Endpoint with { Port = value ?? "" };
    }

    public string Username
    {
        get => Endpoint.Username;
        set => Endpoint = Endpoint with { Username = value ?? "" };
    }

    public string Password
    {
        get => Endpoint.Password;
        set => Endpoint = Endpoint with { Password = value ?? "" };
    }

    public bool ShowsServer => Unlocked && Custom;

    public bool ShowsOwnPorts => Unlocked && IsGlobal;

    /// <summary><c>Binding(get: { draft.accountPorts != nil }, set: { on in draft.accountPorts = on ? baseline.accountPorts ?? AccountPorts() : nil })</c>.</summary>
    public bool OwnPortsOn
    {
        get => Draft.AccountPorts is not null;
        set => Draft = Draft with { AccountPorts = value ? Baseline.AccountPorts ?? new AccountPorts() : null };
    }

    public string FirstPort
    {
        get => PortText(Draft.AccountPorts?.First);
        set
        {
            if (Draft.AccountPorts is { } ports) Draft = Draft with { AccountPorts = ports with { First = ParsePort(value) } };
        }
    }

    public string LastPort
    {
        get => PortText(Draft.AccountPorts?.Last);
        set
        {
            if (Draft.AccountPorts is { } ports) Draft = Draft with { AccountPorts = ports with { Last = ParsePort(value) } };
        }
    }

    public string AssignedText => Draft.AccountPorts is { } ports
        ? ports.Assigned.IsEmpty ? "Ports are given when you apply" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{ports.Assigned.Count} accounts have a port")
        : "";

    public string SharedPortText =>
        $"New accounts get the next free port by themselves, before their first connection. Requests that belong to no account, such as Steam’s clock, keep port {(Draft.Endpoint.Port.Length == 0 ? "above" : Draft.Endpoint.Port)}.";

    public bool HasFeedback => Unlocked && Feedback is not null;

    public string FeedbackIcon => Failed ? "exclamationmark.circle" : "checkmark.circle";

    public string TestTitle => Testing ? "Testing…" : "Test saved proxy";

    /// <summary><c>.disabled(testing || dirty || !savedActive)</c>.</summary>
    public bool CanTest => !Testing && !Dirty && SavedActive;

    /// <summary><c>.disabled(!dirty || testing)</c>.</summary>
    public bool CanApply => Dirty && !Testing;

    private ProxyEndpoint? ExitEndpoint => Unlocked && !Dirty ? SavedEndpoint : null;

    /// <summary>The exit location row: <c>if !dirty, let saved = savedEndpoint</c>. Made when it appears, as SwiftUI does.</summary>
    public FrameworkElement? ExitRow => exitRow;

    private ProxyExitLocationRow? Row
    {
        get => exitRow;
        set => SetState(ref exitRow, value);
    }

    // MARK: Lifetime

    protected override void OnAppear() => Reload();

    // MARK: Actions

    private void Reload()
    {
        Draft = Model.ProxySettings;
        Baseline = Draft;
        Feedback = null;
        Failed = false;
    }

    private void Apply()
    {
        if (Model.ProxySettings != Baseline)
        {
            Feedback = "Settings changed in another window. Revert before editing again.";
            Failed = true;
            return;
        }
        try
        {
            Model.SaveProxySettings(Draft);
            Baseline = Draft;
            Feedback = "Saved. New Steam requests use this route.";
            Failed = false;
        }
        // Swift catches every error here and shows it. These are the errors saving can report: the
        // proxy checks, the store, the file system and Windows.
        catch (Exception error) when (error is ProxyError or VaultStoreError or IOException or UnauthorizedAccessException or Win32Exception)
        {
            Feedback = error.Message;
            Failed = true;
        }
    }

    private void Test()
    {
        if (!SavedActive || Dirty) return;
        Testing = true;
        Feedback = null;
        var connection = Model.SteamNetwork.Connection(AccountID);
        // Swift's Task { } is not cancelled when the view goes away; neither is this request.
        _ = StartTask(async _ =>
        {
            try
            {
                var request = new URLRequest("https://api.steampowered.com/ITwoFactorService/QueryTime/v1/")
                {
                    HttpMethod = "POST",
                    HttpBody = Encoding.UTF8.GetBytes("steamid=0"),
                };
                request.SetValue("application/x-www-form-urlencoded", "Content-Type");
                var (data, response) = await connection.SendAsync(request, CancellationToken.None);
                // Swift: JSONSerialization.jsonObject(with: data) as? [String: Any] (throws on invalid JSON).
                var json = VaultJson.Parse(data) as JsonObject;
                // body["server_time"] != nil: a JSON null is NSNull in Swift, which is not nil.
                if (response.StatusCode != 200 || json?["response"] is not JsonObject body || !body.ContainsKey("server_time"))
                {
                    throw SteamWebError.BadResponse;
                }
                Feedback = "Steam replied through the saved proxy. No direct route was used.";
                Failed = false;
                if (SavedEndpoint is { } saved) Model.ProxyLocations.Refresh(Model.ProxySettings, [saved]);
            }
            // Swift shows every error. These are what the request can report: the route (ProxyError), Steam's
            // answer (SteamWebError), its JSON, and a transfer stopped by a lock.
            catch (Exception error) when (error is ProxyError or SteamWebError or JsonException or OperationCanceledException)
            {
                Feedback = error.Message;
                Failed = true;
            }
            finally
            {
                Testing = false;
            }
        });
    }

    private string OwnPortNote(Guid id)
    {
        if (!Draft.Enabled || Draft.AccountPorts is null) return "";
        if (Model.ProxySettings.OwnPort(id) is { } port)
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $" This account connects to its own port {port}, so it has its own IP.");
        return " This account gets its own port when you apply.";
    }

    private static string PortText(int? port) =>
        port is { } value && value > 0 ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";

    /// <summary>
    /// Swift: <c>Int($0.filter(\.isNumber).prefix(5)) ?? 0</c>. <c>isNumber</c> keeps every numeric
    /// character (other scripts' digits, fractions); <c>Int(...)</c> then accepts only ASCII digits, so any
    /// other numeral makes the whole value 0, as on the Mac.
    /// </summary>
    internal static int ParsePort(string? text)
    {
        var kept = new StringBuilder();
        var count = 0;
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            if (!Rune.IsNumber(rune)) continue;
            if (count++ == 5) break;
            _ = kept.Append(rune.ToString());
        }
        return SwiftNumber.ParseInt(kept.ToString()) ?? 0;
    }

    private void TestClicked(object sender, RoutedEventArgs e) => Test();

    private void RevertClicked(object sender, RoutedEventArgs e) => Reload();

    private void ApplyClicked(object sender, RoutedEventArgs e) => Apply();

    private void UnlockClicked(object sender, RoutedEventArgs e) => Model.Unlock();
}

/// <summary>One choice of the proxy protocol picker.</summary>
public sealed record ProxyKindOption(ProxyEndpointKind Value, string Title)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}

/// <summary>One choice of the account route picker.</summary>
public sealed record ProxyRouteOption(AccountProxyRuleMode Value, string Title)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}
