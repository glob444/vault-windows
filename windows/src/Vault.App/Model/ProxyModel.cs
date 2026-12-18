using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/ProxyModel.swift.
public sealed partial class VaultModel
{
    public ProxySettings ProxySettings => Document?.ProxySettings ?? new ProxySettings();

    public bool ProxyProtected(Guid id) => !Unlocked || ProxySettings.RequiresProxy(id);

    /// <summary>Throws <see cref="ProxyError"/> when locked or when the account has no route.</summary>
    public void RequireExternalConnection(Guid id) => throw new NotImplementedException();

    /// <summary>
    /// Swift's <c>browserProxy(for:)</c>. Not named <c>BrowserProxy</c>: inside this class that name would
    /// hide the type. Throws <see cref="ProxyError"/> when locked or when the account has no route.
    /// </summary>
    public ProxyEndpoint? BrowserProxyFor(Guid id) => throw new NotImplementedException();

    /// <summary>Throws <see cref="ProxyError"/> (locked, busy, invalid settings) or <see cref="SteamWebError"/> (a browser still uses a changed route).</summary>
    public void SaveProxySettings(ProxySettings proposed) => throw new NotImplementedException();

    public void SyncSteamClock() => throw new NotImplementedException();
}
