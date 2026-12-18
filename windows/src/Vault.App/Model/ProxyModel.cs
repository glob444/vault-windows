using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/ProxyModel.swift.
public sealed partial class VaultModel
{
    public ProxySettings ProxySettings => Document?.ProxySettings ?? new ProxySettings();

    public bool ProxyProtected(Guid id) => !Unlocked || ProxySettings.RequiresProxy(id);

    /// <summary>Throws <see cref="ProxyError"/> when locked or when the account has no route.</summary>
    public void RequireExternalConnection(Guid id)
    {
        if (!Unlocked) throw ProxyError.Locked;
        _ = ProxySettings.Route(id);
    }

    /// <summary>
    /// Swift's <c>browserProxy(for:)</c>. Not named <c>BrowserProxy</c>: inside this class that name would
    /// hide the type. Throws <see cref="ProxyError"/> when locked or when the account has no route.
    /// </summary>
    public ProxyEndpoint? BrowserProxyFor(Guid id)
    {
        if (!Unlocked) throw ProxyError.Locked;
        return ProxySettings.Route(id);
    }

    /// <summary>Throws <see cref="ProxyError"/> (locked, busy, invalid settings) or <see cref="SteamWebError"/> (a browser still uses a changed route).</summary>
    public void SaveProxySettings(ProxySettings proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (!Unlocked || Document is not { } doc || Key is not { } key) throw ProxyError.Locked;
        proposed.Validate();
        // Before the browser check below, so it compares the routes that will be saved.
        proposed = proposed.AssignPorts(doc.Accounts.Select(account => account.Id), renumber: true);
        // A browser may survive Vault or a lock. Inspect the actual process list,
        // including profiles of deleted accounts, instead of trusting UI state.
        Browser.CheckProxyTransition(proposed);
        if (BackpackUtility.HasActiveConnections || GuardSetup.HasActiveOperation || Cargo.HasActiveJobs) throw ProxyError.Busy;
        doc = doc with { ProxySettings = proposed };
        SteamNetwork.Configure(proposed, () => Store.Save(doc, key));
        ReplaceDocument(doc);
        Browser.Lock(stopProxies: false); // Unchanged browser routes can stay alive; revoke assistance grants.
        ProxyLocations.Refresh(proposed); // Find each new proxy's country now, not when Chrome opens.
        TimeSynced = false;
        StatusMessage = "Network settings saved";
    }

    public void SyncSteamClock()
    {
        if (!Unlocked) return;
        var connection = SteamNetwork.Connection();
        _ = VaultTask.Run(async cancellation =>
        {
            var ok = await SteamTime.Shared.SyncAsync(connection, cancellation);
            if (!Unlocked) return;
            TimeSynced = ok;
        });
    }
}
