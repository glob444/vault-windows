import Foundation
import Network

/// Private per-launch local socket. Lock closes every connection and removes
/// the socket directory, so stale browser profiles cannot reconnect.
@MainActor public final class BrowserNativeServer {
    private var listener: NWListener?
    private var connections: [UUID: NWConnection] = [:]
    private var directory: URL?
    private var continuation: CheckedContinuation<String, Error>?
    public private(set) var socketPath: String?
    public var handler: ((Data) async -> Data)?
    public init() {}
    public func start() async throws -> String {
        if let socketPath { return socketPath }
        guard listener == nil else { throw AssistError.unavailable }
        // /tmp is intentionally short enough for sockaddr_un; mkdtemp creates
        // an unpredictable, owner-only directory atomically.
        var template = Array("/tmp/vault-native-XXXXXX".utf8CString)
        guard let path = mkdtemp(&template) else { throw AssistError.unavailable }
        let directory = URL(fileURLWithPath: String(cString: path), isDirectory: true)
        self.directory = directory
        let pathString = directory.appendingPathComponent("bridge.sock").path
        do {
            let parameters = NWParameters.tcp
            parameters.requiredLocalEndpoint = .unix(path: pathString)
            let listener = try NWListener(using: parameters)
            self.listener = listener
            return try await withCheckedThrowingContinuation { continuation in
                self.continuation = continuation
                listener.stateUpdateHandler = { [weak self, weak listener] state in
                    Task { @MainActor in
                        guard let self, let listener, self.listener === listener else { return }
                        switch state {
                        case .ready:
                            self.socketPath = pathString
                            self.continuation?.resume(returning: pathString); self.continuation = nil
                        case .failed(let error):
                            self.continuation?.resume(throwing: error); self.continuation = nil; self.stop()
                        default: break
                        }
                    }
                }
                listener.newConnectionHandler = { [weak self] connection in
                    Task { @MainActor in self?.accept(connection) }
                }
                listener.start(queue: .main)
            }
        } catch { stop(); throw error }
    }
    public func stop() {
        listener?.cancel(); listener = nil; socketPath = nil
        continuation?.resume(throwing: AssistError.unavailable); continuation = nil
        connections.values.forEach { $0.cancel() }; connections.removeAll()
        if let directory { try? FileManager.default.removeItem(at: directory) }
        directory = nil
    }
    private func accept(_ connection: NWConnection) {
        guard listener != nil, connections.count < 16 else { connection.cancel(); return }
        let id = UUID(); connections[id] = connection
        connection.start(queue: .main); receive(id, buffer: Data())
        Task { [weak self] in
            try? await Task.sleep(for: .seconds(5))
            self?.connections.removeValue(forKey: id)?.cancel()
        }
    }
    private func receive(_ id: UUID, buffer: Data) {
        guard let connection = connections[id] else { return }
        connection.receive(minimumIncompleteLength: 1, maximumLength: 8192) { [weak self] data, _, complete, error in
            Task { @MainActor in
                guard let self, self.connections[id] != nil else { return }
                do {
                    let accumulated = buffer + (data ?? Data())
                    if let request = try BrowserNativeFrame.decode(accumulated) {
                        let response = await self.handler?(request) ?? Data("{\"ok\":false}".utf8)
                        guard self.connections[id] != nil else { return }
                        connection.send(content: try BrowserNativeFrame.encode(response), completion: .contentProcessed { [weak self] _ in
                            Task { @MainActor in self?.connections.removeValue(forKey: id)?.cancel() }
                        })
                    } else if complete || error != nil { self.connections.removeValue(forKey: id)?.cancel() }
                    else { self.receive(id, buffer: accumulated) }
                } catch { self.connections.removeValue(forKey: id)?.cancel() }
            }
        }
    }
}
