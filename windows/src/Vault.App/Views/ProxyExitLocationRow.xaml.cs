using System.Text;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `private struct ProxyExitLocationRow: View` in Sources/VaultApp/ProxySettingsView.swift.

/// <summary>
/// Where the saved proxy exits, found in the background after saving. Account browsers use it for their
/// timezone and language. Observes the model's proxy location service.
/// </summary>
internal sealed partial class ProxyExitLocationRow : VaultView
{
    public static readonly DependencyProperty EndpointProperty = Parameter<ProxyExitLocationRow, ProxyEndpoint>(nameof(Endpoint));

    public ProxyExitLocationRow()
    {
        InitializeComponent();
        Observe(() => Model.ProxyLocations);
    }

    public ProxyEndpoint? Endpoint
    {
        get => (ProxyEndpoint?)GetValue(EndpointProperty);
        set => SetValue(EndpointProperty, value);
    }

    private ProxyLocationService.State? State => Endpoint is { } endpoint ? Model.ProxyLocations.StateFor(endpoint) : null;

    private BrowserLocale? Locale => State is ProxyLocationService.State.Found found ? found.Locale : null;

    public bool IsFound => Locale is not null;

    /// <summary><c>case .checking, nil</c>.</summary>
    public bool IsCheckingState => State is null or ProxyLocationService.State.Checking;

    public bool IsFailed => State is ProxyLocationService.State.Failed;

    public string Flag => Locale is { } locale ? FlagFor(locale.CountryCode) : "";

    public string ExitTitle => Locale is { } locale ? $"Exits in {locale.CountryName}" : "";

    public string ExitDetail => Locale is { } locale
        ? $"Browser time {locale.TimeZone.Replace("_", " ", StringComparison.Ordinal)} · language {locale.Language}"
        : "";

    private bool Checking => Endpoint is { } endpoint && Model.ProxyLocations.IsChecking(endpoint);

    /// <summary><c>if service.isChecking(endpoint) { if service.state(for: endpoint) != .checking { ProgressView() } }</c>.</summary>
    public bool ShowsTrailingSpinner => Checking && State is not ProxyLocationService.State.Checking;

    public bool ShowsCheckAgain => !Checking;

    protected override void OnAppear()
    {
        if (Endpoint is not null && State is null) Recheck();
    }

    /// <summary>The pane's <c>recheck</c>: <c>model.proxyLocations.refresh(model.proxySettings, force: [saved])</c>.</summary>
    private void Recheck()
    {
        if (Endpoint is { } endpoint) Model.ProxyLocations.Refresh(Model.ProxySettings, [endpoint]);
    }

    /// <summary>Swift's <c>flag(_:)</c>: each scalar moved to its regional indicator symbol; invalid scalars are dropped.</summary>
    internal static string FlagFor(string country)
    {
        var flag = new StringBuilder();
        foreach (var rune in country.EnumerateRunes())
        {
            var value = 127397 + rune.Value;
            if (Rune.IsValid(value)) _ = flag.Append(new Rune(value).ToString());
        }
        return flag.ToString();
    }

    private void CheckAgainClicked(object sender, RoutedEventArgs e) => Recheck();
}
