import Foundation
import Network

/// Binds only IPv4 loopback on an ephemeral port. All connection state and the
/// credential handler run on the main actor; locking Vault cancels every socket.
@MainActor public final class BrowserHTTPServer {
    private var listener: NWListener?
    private var connections: [UUID: NWConnection] = [:]
    private var startContinuation: CheckedContinuation<UInt16, Error>?
    public private(set) var port: UInt16?
    public var handler: ((BrowserHTTPRequest) -> BrowserHTTPResponse)?

    public init() {}

    public func start() async throws -> UInt16 {
        if let port { return port }
        guard listener == nil else { throw AssistError.unavailable }
        let parameters = NWParameters.tcp
        parameters.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: .any)
        let listener = try NWListener(using: parameters)
        self.listener = listener
        return try await withCheckedThrowingContinuation { continuation in
            startContinuation = continuation
            listener.stateUpdateHandler = { [weak self, weak listener] state in
                Task { @MainActor in
                    guard let self, let listener, self.listener === listener else { return }
                    switch state {
                    case .ready:
                        guard let port = listener.port?.rawValue else { self.stop(); return }
                        self.port = port
                        self.startContinuation?.resume(returning: port); self.startContinuation = nil
                    case .failed(let error):
                        self.startContinuation?.resume(throwing: error); self.startContinuation = nil
                        self.stop()
                    default: break
                    }
                }
            }
            listener.newConnectionHandler = { [weak self] connection in
                Task { @MainActor in self?.accept(connection) }
            }
            listener.start(queue: .main)
        }
    }
    public func stop() {
        listener?.cancel(); listener = nil; port = nil
        startContinuation?.resume(throwing: AssistError.unavailable); startContinuation = nil
        for connection in connections.values { connection.cancel() }
        connections.removeAll()
    }
    private func accept(_ connection: NWConnection) {
        guard listener != nil, connections.count < 32 else { connection.cancel(); return }
        let id = UUID()
        connections[id] = connection
        connection.start(queue: .main)
        receive(id, buffer: Data())
        Task { [weak self] in
            try? await Task.sleep(for: .seconds(5))
            self?.connections.removeValue(forKey: id)?.cancel()
        }
    }
    private func receive(_ id: UUID, buffer: Data) {
        guard let connection = connections[id] else { return }
        connection.receive(minimumIncompleteLength: 1, maximumLength: 8_192) { [weak self] data, _, complete, error in
            Task { @MainActor in
                guard let self, self.connections[id] != nil else { return }
                do {
                    let accumulated = buffer + (data ?? Data())
                    if let request = try BrowserHTTPParser.parse(accumulated) {
                        guard request.headers["host"] == "127.0.0.1:\(self.port ?? 0)" else {
                            self.send(.json(["error": "Rejected"], status: 403), id: id); return
                        }
                        let response = self.handler?(request) ?? .json(["error": "Vault is locked"], status: 403)
                        self.send(response, id: id)
                    } else if complete || error != nil {
                        self.connections.removeValue(forKey: id)?.cancel()
                    } else {
                        self.receive(id, buffer: accumulated)
                    }
                } catch {
                    self.send(.json(["error": "Invalid request"], status: 400), id: id)
                }
            }
        }
    }
    private func send(_ response: BrowserHTTPResponse, id: UUID) {
        guard let connection = connections[id] else { return }
        connection.send(content: response.encoded, completion: .contentProcessed { [weak self] _ in
            Task { @MainActor in self?.connections.removeValue(forKey: id)?.cancel() }
        })
    }
}
