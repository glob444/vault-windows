using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct CargoAccountStatus: View` in Sources/VaultApp/CargoSettingsPane.swift.

/// <summary>One account's Cargo grant status. Observes the service.</summary>
public partial class CargoAccountStatus : VaultView
{
    public static readonly DependencyProperty ServiceProperty = Parameter<CargoAccountStatus, CargoGrantService>(nameof(Service));
    public static readonly DependencyProperty AccountProperty = Parameter<CargoAccountStatus, Account>(nameof(Account));

    /// <summary>Swift: <c>grant.tokenExpiresAt.timeIntervalSinceNow &lt; 30 * 24 * 3600</c>.</summary>
    private const double RegrantSoonSeconds = 30 * 24 * 3600;

    public CargoAccountStatus()
    {
        InitializeComponent();
        Observe(() => Service);
    }

    public CargoGrantService? Service
    {
        get => (CargoGrantService?)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    /// <summary>The grant line, or null when the account has no grant.</summary>
    public string? GrantText
    {
        get
        {
            if (Account?.CargoGrant is not { } grant) return null;
            var destination = grant.Destination.DisplayName();
            if (grant.RevokedAt is not null) return $"{destination} access revoked";
            if (RegrantSoon(grant)) return $"{destination} · re-grant soon";
            return $"Granted to {destination}";
        }
    }

    /// <summary>The "re-grant soon" line, which Swift shows in orange.</summary>
    public bool GrantIsWarning => Account?.CargoGrant is { RevokedAt: null } grant && RegrantSoon(grant);

    public string? Message => Account is { } account && Service is { } service ? service.Messages.Get(account.Id) : null;

    private static bool RegrantSoon(CargoGrant grant) => (grant.TokenExpiresAt - DateTimeOffset.UtcNow).TotalSeconds < RegrantSoonSeconds;
}
