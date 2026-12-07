import Foundation
import VaultCore

/// Finds where each saved proxy exits as soon as it is saved, so an account
/// browser opens with the right timezone and language without waiting.
@MainActor final class ProxyLocationService: ObservableObject {
    enum State: Equatable { case checking, found(BrowserLocale), failed }

    @Published private(set) var states: [String: State] = [:]
    /// Routes with a check running, including a recheck of a known country.
    @Published private(set) var busy: Set<String> = []
    private let cache: ProxyLocationCache
    private var saved: [String: BrowserLocale]
    private var checks: [String: Task<BrowserLocale?, Never>] = [:]
    private var relays: [String: BrowserProxy] = [:]
    private var generation = UUID()
    /// Replaceable for tests; production asks the geo-IP services through the relay.
    var lookup: (UInt16) async -> BrowserLocale? = { await BrowserLocale.lookup(relayPort: $0) }
    var makeRelay: (ProxyEndpoint) throws -> BrowserProxy = { try BrowserProxy(endpoint: $0, allowedHosts: BrowserLocale.lookupHosts) }

    init(file: URL) {
        cache = ProxyLocationCache(file: file)
        saved = cache.load()
        states = saved.mapValues { .found($0) }
    }

    func state(for endpoint: ProxyEndpoint) -> State? { states[BrowserLocale.routeKey(endpoint)] }
    func isChecking(_ endpoint: ProxyEndpoint) -> Bool { busy.contains(BrowserLocale.routeKey(endpoint)) }

    /// The proxies these settings actually route through.
    static func endpoints(_ settings: ProxySettings) -> [ProxyEndpoint] {
        var list: [ProxyEndpoint] = []
        if settings.enabled { list.append(settings.endpoint) }
        list += settings.accounts.keys.sorted().compactMap { key in
            let rule = settings.accounts[key]!
            return rule.mode == .custom ? rule.endpoint : nil
        }
        var seen = Set<String>()
        return list.filter { (try? $0.validatedURL()) != nil && seen.insert(BrowserLocale.routeKey($0)).inserted }
    }

    /// Checks every saved proxy that has no location yet. `force` checks again
    /// even when one is known, for example after "Test saved proxy".
    func refresh(_ settings: ProxySettings, force: [ProxyEndpoint] = []) {
        let forced = Set(force.map(BrowserLocale.routeKey))
        // A forced proxy may be an account's own port, which is not in the saved list.
        var seen = Set<String>()
        for endpoint in Self.endpoints(settings) + force {
            let key = BrowserLocale.routeKey(endpoint)
            guard seen.insert(key).inserted, checks[key] == nil else { continue }
            if case .found = states[key], !forced.contains(key) { continue }
            start(endpoint, key: key)
        }
    }

    @discardableResult private func start(_ endpoint: ProxyEndpoint, key: String) -> Task<BrowserLocale?, Never>? {
        let relay: BrowserProxy
        do { relay = try makeRelay(endpoint) } catch { states[key] = saved[key].map { .found($0) } ?? .failed; return nil }
        relays[key] = relay; busy.insert(key)
        if saved[key] == nil { states[key] = .checking }
        let current = generation, lookup = lookup, port = relay.port
        let task = Task { [weak self] () -> BrowserLocale? in
            let found = await lookup(port)
            guard let self else { return found }
            relay.stop()
            guard self.generation == current else { return nil }
            self.relays[key] = nil; self.checks[key] = nil; self.busy.remove(key)
            if let found {
                self.checked[key] = Date()
                self.saved[key] = found; self.cache.save(self.saved)
                self.states[key] = .found(found)
            } else {
                // Keep a location found earlier; the proxy may just be busy.
                self.states[key] = self.saved[key].map { .found($0) } ?? .failed
            }
            return found ?? self.saved[key]
        }
        checks[key] = task
        return task
    }

    /// The location for a browser launch. Uses the saved result, or waits for a
    /// check already running. Otherwise returns nothing at once and checks in
    /// the background for next time, so opening the browser never waits on it.
    func locale(for endpoint: ProxyEndpoint) async -> BrowserLocale? {
        let key = BrowserLocale.routeKey(endpoint)
        if let known = saved[key] { return known }
        if let running = checks[key] { return await running.value }
        start(endpoint, key: key)
        return nil
    }

    /// For an account's own port, whose exit IP changes every so often: checks
    /// now and waits, so the browser opens with the timezone of the IP it will
    /// use. A check from the last few minutes is reused.
    func currentLocale(for endpoint: ProxyEndpoint) async -> BrowserLocale? {
        let key = BrowserLocale.routeKey(endpoint), current = generation
        func fresh() -> BrowserLocale? {
            guard let known = saved[key], let date = checked[key], Date().timeIntervalSince(date) < Self.freshFor else { return nil }
            return known
        }
        // A slow exit can miss one check, so try a second time before settling for an older answer.
        for _ in 0..<2 where fresh() == nil && generation == current {
            _ = await (checks[key] ?? start(endpoint, key: key))?.value
        }
        return fresh() ?? saved[key]
    }
    static let freshFor: TimeInterval = 300
    private var checked: [String: Date] = [:]

    /// Stops check relays when Vault locks; results already found stay saved.
    func lock() {
        generation = UUID()
        for relay in relays.values { relay.stop() }
        relays.removeAll(); checks.removeAll(); busy.removeAll()
        states = saved.mapValues { .found($0) }
    }
}
