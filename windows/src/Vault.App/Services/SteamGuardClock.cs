using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/SteamGuardClock.swift, the class. Its three views (AccountRowGuard,
// AccountGuardPanel, TradeHoldBadge) are in Views/.

/// <summary>
/// Only Guard displays observe the second hand. Publishing it on VaultModel
/// rebuilds open context menus and repeatedly resets native submenu tracking.
/// </summary>
public sealed class SteamGuardClock : ModelObject
{
    private long now;

    /// <param name="now">Unix time in seconds; null means the PC's clock.</param>
    public SteamGuardClock(long? now = null)
    {
        this.now = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public long Now
    {
        get => now;
        private set => SetProperty(ref now, value);
    }

    public int SecondsRemaining => SteamGuard.SecondsRemaining(Now);

    /// <summary>Repeated timestamps do not publish another redraw.</summary>
    public void Update(long time) => Now = time;

    public string? Code(Account account)
    {
        var secret = account.GuardSecrets?.SharedSecretData;
        return secret is null ? null : SteamGuard.Code(secret, Now);
    }
}
