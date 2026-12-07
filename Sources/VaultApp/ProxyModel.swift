import Foundation
import VaultCore

extension VaultModel {
    var proxySettings: ProxySettings { document?.proxySettings ?? ProxySettings() }
    func proxyProtected(_ id: UUID) -> Bool { !unlocked || proxySettings.requiresProxy(for: id) }
    func requireExternalConnection(for id: UUID) throws {
        guard unlocked else { throw ProxyError.locked }
        _ = try proxySettings.route(for: id)
    }
    func browserProxy(for id: UUID) throws -> ProxyEndpoint? {
        guard unlocked else { throw ProxyError.locked }
        return try proxySettings.route(for: id)
    }

    func saveProxySettings(_ proposed: ProxySettings) throws {
        guard unlocked, var doc = document, let key else { throw ProxyError.locked }
        var proposed = proposed
        try proposed.validate()
        // Before the browser check below, so it compares the routes that will be saved.
        try proposed.assignPorts(to: doc.accounts.map(\.id), renumber: true)
        // A browser may survive Vault or a lock. Inspect the actual process list,
        // including profiles of deleted accounts, instead of trusting UI state.
        try browser.checkProxyTransition(proposed)
        guard !backpackUtility.hasActiveConnections, !guardSetup.hasActiveOperation, !cargo.hasActiveJobs else { throw ProxyError.busy }
        doc.proxySettings = proposed
        try steamNetwork.configure(proposed) { try store.save(doc, key: key) }
        replaceDocument(doc)
        browser.lock(stopProxies: false) // Unchanged browser routes can stay alive; revoke assistance grants.
        proxyLocations.refresh(proposed) // Find each new proxy's country now, not when Chrome opens.
        timeSynced = false
        statusMessage = "Network settings saved"
    }

    func syncSteamClock() {
        guard unlocked else { return }
        let connection = steamNetwork.connection()
        Task { [weak self] in
            let ok = await SteamTime.shared.sync(connection: connection)
            guard let self, self.unlocked else { return }
            self.timeSynced = ok
        }
    }
}
