import Foundation

public struct BackpackSnapshot: Codable, Equatable, Sendable {
    public let steamID: String
    public let slots: Int
    public let occupied: Int
    public let premium: Bool
    public let expanders: [String]
    public let beforeSlots: Int?
    public var freeSlots: Int { max(0, slots - occupied) }
    public var canExpand: Bool { slots < 4000 && !expanders.isEmpty }
}

public struct BackpackWorkerEvent: Decodable, Sendable {
    public let event: String
    public let phase: String?
    public let code: String?
    public let waitForNext: Bool?
}

/// The helper's only transport is inherited pipes. Secrets never enter process
/// arguments, environment variables, URLs, or persistent helper configuration.
@MainActor
public final class BackpackWorker {
    private let helper: NodeHelperProcess
    public var isRunning: Bool { helper.isRunning }
    public init(runtime: URL, script: URL, proxyEndpoint: ProxyEndpoint? = nil,
                receive: @escaping (Data) -> Void, stopped: @escaping () -> Void) throws {
        helper = try NodeHelperProcess(runtime: runtime, script: script, proxyEndpoint: proxyEndpoint,
                                       receive: receive, stopped: stopped)
    }
    public func send(_ object: [String: Any]) throws { try helper.send(object) }
    public func cancel() { helper.cancel() }
}
