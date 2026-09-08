import Foundation
import CryptoKit

/// Steam Guard code and confirmation-key math. Pure functions, no I/O.
/// Mirrors the reference implementation used by the engine (steam-totp).
public enum SteamGuard {
    public static let alphabet: [Character] = Array("23456789BCDFGHJKMNPQRTVWXY")
    public static let period: Int64 = 30

    /// Five-character login code for `sharedSecret` at Unix `time` (seconds).
    public static func code(sharedSecret: Data, time: Int64) -> String {
        var counter = UInt64(time / period).bigEndian
        let message = Data(bytes: &counter, count: 8)
        let mac = Array(HMAC<Insecure.SHA1>.authenticationCode(for: message, using: SymmetricKey(data: sharedSecret)))
        let start = Int(mac[19] & 0x0F)
        var full = (UInt32(mac[start] & 0x7F) << 24)
            | (UInt32(mac[start + 1]) << 16)
            | (UInt32(mac[start + 2]) << 8)
            | UInt32(mac[start + 3])
        var out = ""
        for _ in 0..<5 {
            out.append(alphabet[Int(full % 26)])
            full /= 26
        }
        return out
    }

    /// Same as `code(sharedSecret:time:)` for a base64 secret as stored in a maFile.
    public static func code(sharedSecretBase64: String, time: Int64) -> String? {
        guard let secret = Data(base64Encoded: sharedSecretBase64) else { return nil }
        return code(sharedSecret: secret, time: time)
    }

    /// Seconds until the current code rolls over (1...30).
    public static func secondsRemaining(at time: Int64) -> Int {
        Int(period - (time % period))
    }

    /// Key for the mobile confirmations endpoint. `tag` is e.g. "conf", "allow", "cancel", "details".
    public static func confirmationKey(identitySecret: Data, time: Int64, tag: String) -> String {
        var t = UInt64(time).bigEndian
        var message = Data(bytes: &t, count: 8)
        message.append(Data(tag.utf8.prefix(32)))
        let mac = HMAC<Insecure.SHA1>.authenticationCode(for: message, using: SymmetricKey(data: identitySecret))
        return Data(mac).base64EncodedString()
    }

    /// Deterministic device id derived from the SteamID64, in the "android:" UUID form Steam expects.
    public static func deviceID(steamID: String) -> String {
        let hex = Insecure.SHA1.hash(data: Data(steamID.utf8)).map { String(format: "%02x", $0) }.joined()
        let h = Array(hex)
        func slice(_ a: Int, _ b: Int) -> String { String(h[a..<b]) }
        return "android:" + [slice(0, 8), slice(8, 12), slice(12, 16), slice(16, 20), slice(20, 32)].joined(separator: "-")
    }
}
