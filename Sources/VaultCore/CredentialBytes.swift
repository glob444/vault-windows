import Foundation

/// Independent, erasable ownership for Cargo's credential-bearing values.
/// Description and reflection deliberately expose no bytes.
public final class CredentialBytes: @unchecked Sendable, Decodable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    private let mutex = NSLock()
    private var storage: Data
    private var erased = false
    private let afterErasure: ((UnsafeRawBufferPointer) -> Void)?

    public convenience init(copying data: Data) { self.init(copying: data, afterErasure: nil) }
    public init(copying bytes: UnsafeRawBufferPointer) {
        storage = bytes.isEmpty ? Data() : Data(bytes: bytes.baseAddress!, count: bytes.count)
        afterErasure = nil
    }
    init(copying data: Data, afterErasure: ((UnsafeRawBufferPointer) -> Void)?) {
        storage = data.withUnsafeBytes { $0.isEmpty ? Data() : Data(bytes: $0.baseAddress!, count: $0.count) }
        self.afterErasure = afterErasure
    }
    public convenience init(from decoder: Decoder) throws {
        guard let decoder = decoder as? CredentialByteDecoding else { throw CredentialJSONError.requiresByteDecoder }
        var data = try decoder.credentialData()
        defer { data.resetBytes(in: 0..<data.count) }
        self.init(copying: data)
    }
    public var count: Int { mutex.lock(); defer { mutex.unlock() }; return storage.count }
    public func withBytes<T>(_ body: (UnsafeRawBufferPointer) throws -> T) rethrows -> T {
        mutex.lock(); defer { mutex.unlock() }
        return try storage.withUnsafeBytes(body)
    }
    public func zeroize() {
        mutex.lock(); defer { mutex.unlock() }
        guard !erased else { return }
        storage.resetBytes(in: 0..<storage.count)
        if let afterErasure { storage.withUnsafeBytes(afterErasure) }
        storage.removeAll(keepingCapacity: false); erased = true
    }
    deinit { zeroize() }
    public var description: String { "<CredentialBytes: redacted>" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}

protocol CredentialByteDecoding { func credentialData() throws -> Data }
