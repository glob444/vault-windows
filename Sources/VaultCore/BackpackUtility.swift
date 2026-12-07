import Foundation

public struct BackpackSnapshot: Codable, Equatable, Sendable {
    public let steamID: String
    public let slots: Int
    public let occupied: Int
    public let premium: Bool
    public let expanders: [String]
    public let beforeSlots: Int?
    public var freeSlots: Int { max(0, slots - occupied) }
    /// Owned expanders that still add capacity: each adds 100 slots, up to 4,000.
    public var usableExpanders: Int { min(expanders.count, max(0, (Self.maxSlots - slots + 99) / 100)) }
    public var canExpand: Bool { usableExpanders > 0 }
    public static let maxSlots = 4000
    /// Slots after using `count` expanders.
    public func slots(afterUsing count: Int) -> Int { min(Self.maxSlots, slots + 100 * max(0, count)) }
}

public struct BackpackWorkerEvent: Decodable, Sendable {
    public let event: String
    public let phase: String?
    public let code: String?
    public let waitForNext: Bool?
    /// Batch use: the item being sent (0-based) out of `total`.
    public let index: Int?
    public let total: Int?
    /// Batch use: expanders confirmed used so far, and the capacity after them.
    public let used: Int?
    public let slots: Int?
}

/// The helper's only transport is inherited pipes. Secrets never enter process
/// arguments, environment variables, URLs, or persistent helper configuration.
@MainActor
public final class BackpackWorker {
    private let helper: NodeHelperProcess
    public var isRunning: Bool { helper.isRunning }
    /// Helper time limit for a run that uses `count` expanders (0 for a check).
    /// It outlasts the helper's own 90-second setup and 30-second-per-item
    /// limits, so the helper reports how far it got before it is stopped.
    public static func timeout(using count: Int) -> TimeInterval { 100 + 30 * TimeInterval(max(0, count)) }
    public init(runtime: URL, script: URL, proxyEndpoint: ProxyEndpoint? = nil, timeout: TimeInterval = 100,
                receive: @escaping (Data) -> Void, stopped: @escaping () -> Void) throws {
        helper = try NodeHelperProcess(runtime: runtime, script: script, proxyEndpoint: proxyEndpoint, timeout: timeout,
                                       receive: receive, stopped: stopped)
    }
    public func send(_ object: [String: Any]) throws { try helper.send(object) }
    public func cancel() { helper.cancel() }
}
