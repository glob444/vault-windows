using System.Windows;
using System.Windows.Automation;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct TradeHoldBadge: View` in Sources/VaultApp/SteamGuardClock.swift.
//
// Swift's body is empty once the hold is over. Here the view collapses itself then (Visibility, set as a
// current value), so a Margin its parent gave it for spacing goes away with it. Do not bind its Visibility.

/// <summary>Yellow countdown for Steam's trade hold after a new authenticator. Hidden once the hold ends; the end date is in the tooltip. Observes the Guard clock.</summary>
public partial class TradeHoldBadge : VaultView
{
    public static readonly DependencyProperty StartProperty = Parameter<TradeHoldBadge, DateTimeOffset?>(nameof(Start));
    public static readonly DependencyProperty DetailedProperty = Parameter<TradeHoldBadge, bool>(nameof(Detailed), false);

    public TradeHoldBadge()
    {
        InitializeComponent();
        // Swift: @ObservedObject var clock. The model's other changes reach the view through VaultView.
        Observe(() => Model.GuardClock);
    }

    public DateTimeOffset? Start
    {
        get => (DateTimeOffset?)GetValue(StartProperty);
        set => SetValue(StartProperty, value);
    }

    public bool Detailed
    {
        get => (bool)GetValue(DetailedProperty);
        set => SetValue(DetailedProperty, value);
    }

    /// <summary>Swift: <c>TradeHold.remaining(from: start, now: Date(timeIntervalSince1970: TimeInterval(clock.now)))</c>.</summary>
    private double? Remaining =>
        Start is { } start ? TradeHold.Remaining(start, DateTimeOffset.FromUnixTimeSeconds(Model.GuardClock.Now)) : null;

    /// <summary>Whether the hold is still running: the badge shows only then.</summary>
    public bool IsActive => Remaining is not null;

    /// <summary>Swift's <c>short</c>: "15d", "5h", "12m".</summary>
    public string Short => Remaining is { } left ? TradeHold.ShortLabel(left) : "";

    /// <summary>Swift's <c>ends</c>: <c>end.formatted(date: .abbreviated, time: .shortened)</c>.</summary>
    public string Ends => Start is { } start ? AccountDateText.AbbreviatedShortTime(start.AddSeconds(TradeHold.Duration)) : "";

    public string Label => !IsActive ? "" : Detailed ? $"Trade hold · {Short} left · ends {Ends}" : Short;

    public string HelpText => IsActive ? $"Trade hold ends {Ends}" : "";

    public string AccessibilityName => IsActive ? $"Trade hold, {Short} left, ends {Ends}" : "";

    /// <summary><c>.font(.ui(detailed ? 11 : 10, .bold))</c>, padding 8 or 5, min height 20 or 16: the capsule's Large size is the detailed one.</summary>
    public UiControlSize CapsuleSize => Detailed ? UiControlSize.Large : UiControlSize.Regular;

    protected override void OnRefresh()
    {
        var active = IsActive;
        SetCurrentValue(VisibilityProperty, active ? Visibility.Visible : Visibility.Collapsed);
        // .help and .accessibilityLabel belong to the whole badge.
        Ui.SetHelp(this, active ? HelpText : null);
        AutomationProperties.SetName(this, AccessibilityName);
    }
}
