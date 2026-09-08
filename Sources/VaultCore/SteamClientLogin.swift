import Foundation

/// Owns one grant token in memory. It cannot be serialized or revealed by reflection.
public final class RefreshToken: CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    private var bytes: Data
    public let steamID: String
    public let audiences: [String]
    public let expiresAt: Date?
    public var description: String { "RefreshToken(redacted)" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: [:]) }

    fileprivate init(bytes: Data, steamID: String) throws {
        guard let claims = JWT.payload(bytes), let subject = claims["sub"] as? String,
              let audiences = claims["aud"] as? [String], audiences.contains("client") else {
            throw SteamClientLogin.Failure.invalidToken
        }
        guard subject == steamID else { throw SteamClientLogin.Failure.accountMismatch }
        self.bytes = bytes; self.steamID = steamID; self.audiences = audiences
        expiresAt = (claims["exp"] as? NSNumber).map { Date(timeIntervalSince1970: $0.doubleValue) }
    }
    /// Only internal credential consumers should use this scoped buffer access.
    public func withBytes<T>(_ body: (Data) throws -> T) rethrows -> T { try body(bytes) }
    public func zeroize() { bytes.resetBytes(in: 0..<bytes.count); bytes.removeAll(keepingCapacity: false) }
    deinit { bytes.resetBytes(in: 0..<bytes.count) }
}

/// A client login is independent of Vault's saved mobile session.
@MainActor
public struct SteamClientLogin {
    public enum Failure: Error, Equatable, LocalizedError {
        case unavailable, invalidRequest, invalidResponse, invalidToken, accountMismatch
        case emailGuard, guardRejected, badPassword, signedInElsewhere, rateLimited
        case connectionFailed, timedOut, cancelled
        public var errorDescription: String? {
            switch self {
            case .unavailable: return "The Steam login helper is unavailable."
            case .invalidRequest: return "The account's login details are incomplete or invalid."
            case .invalidResponse, .invalidToken: return "Steam returned an invalid client session."
            case .accountMismatch: return "Steam signed in a different account. No session was accepted."
            case .emailGuard: return "This account requires email Steam Guard."
            case .guardRejected: return "Steam rejected the Guard code."
            case .badPassword: return "Steam rejected the password."
            case .signedInElsewhere: return "This account signed in elsewhere."
            case .rateLimited: return "Steam is limiting sign-in attempts. Try again later."
            case .connectionFailed: return "The Steam sign-in connection failed."
            case .timedOut: return "Steam did not finish signing in in time."
            case .cancelled: return "Steam sign-in was cancelled."
            }
        }
        fileprivate init(code: String) {
            switch code {
            case "INVALID_REQUEST": self = .invalidRequest
            case "ACCOUNT_MISMATCH": self = .accountMismatch
            case "EMAIL_GUARD": self = .emailGuard
            case "GUARD_REJECTED": self = .guardRejected
            case "BAD_PASSWORD": self = .badPassword
            case "SIGNED_IN_ELSEWHERE": self = .signedInElsewhere
            case "RATE_LIMITED": self = .rateLimited
            case "TIMEOUT": self = .timedOut
            case "CANCELLED": self = .cancelled
            default: self = .connectionFailed
            }
        }
    }
    private let runtime: URL
    private let script: URL
    private let steamID: String
    private let proxyEndpoint: ProxyEndpoint?
    private let timeout: TimeInterval
    private let destinationAudit: (([String]?) -> Void)?

    public init(runtime: URL, script: URL, steamID: String, proxyEndpoint: ProxyEndpoint? = nil, timeout: TimeInterval = 95, destinationAudit: (([String]?) -> Void)? = nil) {
        self.runtime = runtime; self.script = script; self.steamID = steamID
        self.proxyEndpoint = proxyEndpoint; self.timeout = timeout; self.destinationAudit = destinationAudit
    }
    public func signIn(login: String, password: String, code: String) async throws -> RefreshToken {
        guard timeout.isFinite, timeout > 0, timeout <= 100 else { throw Failure.invalidRequest }
        let attempt = Attempt(steamID: steamID, destinationAudit: destinationAudit)
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                attempt.continuation = continuation
                if Task.isCancelled { attempt.finish(.failure(.cancelled)); return }
                do {
                    attempt.helper = try NodeHelperProcess(runtime: runtime, script: script, proxyEndpoint: proxyEndpoint, auditDestinations: destinationAudit != nil,
                        receive: { [weak attempt] in attempt?.receive($0) },
                        stopped: { [weak attempt] in attempt?.finish(.failure(.connectionFailed)) })
                    attempt.timer = Task { [weak attempt] in
                        try? await Task.sleep(for: .seconds(timeout))
                        guard !Task.isCancelled else { return }
                        attempt?.finish(.failure(.timedOut))
                    }
                    try attempt.helper?.send(["operation":"login", "login":login, "password":password, "code":code, "steamID":steamID])
                } catch NodeHelperProcess.Failure.invalidRequest { attempt.finish(.failure(.invalidRequest)) }
                catch { attempt.finish(.failure(.unavailable)) }
            }
        } onCancel: {
            Task { @MainActor in attempt.finish(.failure(.cancelled)) }
        }
    }

    @MainActor private final class Attempt {
        let steamID: String
        var helper: NodeHelperProcess?
        var timer: Task<Void, Never>?
        var continuation: CheckedContinuation<RefreshToken, Error>?
        let destinationAudit: (([String]?) -> Void)?
        init(steamID: String, destinationAudit: (([String]?) -> Void)?) { self.steamID = steamID; self.destinationAudit = destinationAudit }
        func finish(_ result: Result<RefreshToken, Failure>) {
            guard let continuation else { return }
            self.continuation = nil
            timer?.cancel(); timer = nil
            destinationAudit?(helper?.destinationAudit)
            helper?.cancel(); helper = nil
            continuation.resume(with: result.mapError { $0 as Error })
        }
        func receive(_ data: Data) {
            do {
                var fields = try Self.fields(data)
                defer { for key in Array(fields.keys) { let count = fields[key]?.count ?? 0; fields[key]?.resetBytes(in: 0..<count) } }
                switch fields["event"] {
                case Data("result".utf8):
                    guard fields.count == 2, let bytes = fields["refreshToken"] else { throw Failure.invalidResponse }
                    finish(.success(try RefreshToken(bytes: bytes, steamID: steamID)))
                case Data("error".utf8):
                    guard fields.count == 2, let code = fields["code"] else { throw Failure.invalidResponse }
                    finish(.failure(Failure(code: String(decoding: code, as: UTF8.self))))
                default: throw Failure.invalidResponse
                }
            } catch let failure as Failure { finish(.failure(failure)) }
            catch { finish(.failure(.invalidResponse)) }
        }
        /// The helper emits a flat ASCII object. Parse its token as bytes, reject
        /// duplicate keys/escapes/extra fields, and never form a token String.
        private static func fields(_ data: Data) throws -> [String: Data] {
            guard data.count <= 32768 else { throw Failure.invalidResponse }
            var index = data.startIndex
            func whitespace() { while index < data.endIndex && [9, 10, 13, 32].contains(data[index]) { index += 1 } }
            func consume(_ byte: UInt8) throws {
                whitespace()
                guard index < data.endIndex, data[index] == byte else { throw Failure.invalidResponse }
                index += 1
            }
            func string() throws -> Data {
                try consume(34)
                let start = index
                while index < data.endIndex && data[index] != 34 {
                    guard data[index] >= 32, data[index] <= 126, data[index] != 92 else { throw Failure.invalidResponse }
                    index += 1
                }
                guard index < data.endIndex else { throw Failure.invalidResponse }
                let value = Data(data[start..<index]); index += 1; return value
            }
            var values = [String: Data]()
            do {
                try consume(123)
                while true {
                    let keyBytes = try string()
                    guard [Data("event".utf8), Data("refreshToken".utf8), Data("code".utf8)].contains(keyBytes) else { throw Failure.invalidResponse }
                    let key = String(decoding: keyBytes, as: UTF8.self)
                    guard values[key] == nil else { throw Failure.invalidResponse }
                    try consume(58); values[key] = try string()
                    whitespace()
                    if index < data.endIndex && data[index] == 44 { index += 1; continue }
                    try consume(125); whitespace()
                    guard index == data.endIndex else { throw Failure.invalidResponse }
                    return values
                }
            } catch {
                for key in Array(values.keys) { let count = values[key]?.count ?? 0; values[key]?.resetBytes(in: 0..<count) }
                throw Failure.invalidResponse
            }
        }
    }
}
