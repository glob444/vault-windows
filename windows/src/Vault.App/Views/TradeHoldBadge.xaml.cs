using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct TradeHoldBadge: View` in Sources/VaultApp/SteamGuardClock.swift. The class name, base class, constructor and
// parameters are final. To port: add TradeHoldBadge.xaml (x:Class="Vault.App.Views.TradeHoldBadge"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Yellow countdown for Steam's trade hold after a new authenticator. Hidden once the hold ends; the end date is in the tooltip. Observes the Guard clock.</summary>
public partial class TradeHoldBadge : VaultView
{
    public static readonly DependencyProperty StartProperty = Parameter<TradeHoldBadge, DateTimeOffset?>(nameof(Start));
    public static readonly DependencyProperty DetailedProperty = Parameter<TradeHoldBadge, bool>(nameof(Detailed), false);

    public TradeHoldBadge()
    {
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
}
