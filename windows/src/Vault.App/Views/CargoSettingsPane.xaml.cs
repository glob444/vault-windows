using System.Globalization;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct CargoSettingsPane: View` in Sources/VaultApp/CargoSettingsPane.swift.

/// <summary>The Cargo page of Settings. Observes the service.</summary>
public partial class CargoSettingsPane : VaultView
{
    public static readonly DependencyProperty ServiceProperty = Parameter<CargoSettingsPane, CargoGrantService>(nameof(Service));

    /// <summary>The destination picker's choices: <c>ForEach(CargoDestination.allCases)</c>.</summary>
    public static IReadOnlyList<CargoDestinationOption> Destinations { get; } =
        [.. SwiftEnum.AllCases<CargoDestination>().Select(destination => new CargoDestinationOption(destination, destination.DisplayName()))];

    public CargoSettingsPane()
    {
        InitializeComponent();
        Observe(() => Service);
    }

    public CargoGrantService? Service
    {
        get => (CargoGrantService?)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }

    public IReadOnlyList<CargoDestinationOption> DestinationOptions => Destinations;

    public bool IsUnlocked => Service?.IsUnlocked == true;

    public bool ShowsLocked => Service is not null && !IsUnlocked;

    public bool ShowsDestination => IsUnlocked && Service!.AllowsTestDestination;

    /// <summary><c>Binding(get: { service.selectedDestination }, set: { service.selectDestination($0) })</c>.</summary>
    public CargoDestination SelectedDestination
    {
        get => Service?.SelectedDestination ?? CargoDestination.Cargo;
        set => Service?.SelectDestination(value);
    }

    public bool HasActiveJobs => Service?.HasActiveJobs == true;

    public bool HasNoActiveJobs => !HasActiveJobs;

    public string? SignerFingerprint => IsUnlocked ? Grouped(Service!.SignerFingerprint) : null;

    public bool HasSigner => IsUnlocked && Service!.SignerFingerprint is not null;

    public bool LacksSigner => IsUnlocked && Service!.SignerFingerprint is null;

    public string? PinnedFingerprint => IsUnlocked ? Grouped(Service!.PinnedFingerprint) : null;

    public string PinnedLabel => IsUnlocked ? $"Pinned {Service!.PinnedDestination.DisplayName()} fingerprint" : "";

    public string PinTitle
    {
        get
        {
            if (!IsUnlocked) return "";
            var name = Service!.SelectedDestination.DisplayName();
            return Service.PinnedFingerprint is null ? $"Pin {name}’s key…" : $"Re-pair with {name}…";
        }
    }

    /// <summary><c>.disabled(service.signerFingerprint == nil || service.hasActiveJobs)</c>.</summary>
    public bool CanPin => HasSigner && !HasActiveJobs;

    public bool HasCandidate => IsUnlocked && Service!.Candidate is not null;

    private string CandidateName => Service?.CandidateDestination?.DisplayName() ?? "Cargo";

    public string CandidatePrompt => HasCandidate ? $"Compare this fingerprint with the one shown in {CandidateName}’s Access screen." : "";

    public string CandidateFingerprint => HasCandidate ? Service!.Candidate!.DisplayFingerprint : "";

    public string MatchesTitle => HasCandidate ? $"Matches {CandidateName}" : "";

    public string HandoffDirectory => IsUnlocked ? Service!.SelectedHandoff.Directory : "";

    public string? Message => IsUnlocked ? Service!.Message : null;

    protected override void OnAppear() => Service?.Reconcile();

    protected override void OnDisappear() => Service?.CancelPin();

    /// <summary>
    /// <c>publicFingerprint</c>: the first 32 characters in groups of four, separated by spaces.
    /// </summary>
    internal static string? Grouped(string? fingerprint)
    {
        if (fingerprint is null) return null;
        // Swift's Array(fingerprint.prefix(32)) counts characters (graphemes), not UTF-16 units.
        var characters = new List<string>();
        var elements = StringInfo.GetTextElementEnumerator(fingerprint);
        while (characters.Count < 32 && elements.MoveNext()) characters.Add(elements.GetTextElement());
        var groups = new List<string>();
        for (var start = 0; start < characters.Count; start += 4)
            groups.Add(string.Concat(characters.Skip(start).Take(4)));
        return string.Join(" ", groups);
    }

    private void CreateSigningKeyClicked(object sender, RoutedEventArgs e) => Service?.CreateSigningKey();

    private void PinClicked(object sender, RoutedEventArgs e) => Service?.PreparePin();

    private void CancelPinClicked(object sender, RoutedEventArgs e) => Service?.CancelPin();

    private void ConfirmPinClicked(object sender, RoutedEventArgs e) => Service?.ConfirmPin();
}

/// <summary>One choice of the Cargo destination picker.</summary>
public sealed record CargoDestinationOption(CargoDestination Value, string Title)
{
    /// <summary>What a screen reader reads for the item.</summary>
    public override string ToString() => Title;
}
