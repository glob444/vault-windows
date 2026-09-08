import Foundation
import VaultCore
import Darwin

// Chromium starts a fresh helper for sendNativeMessage. This executable has no
// vault/Keychain access: it only relays one request over the running app's socket.
signal(SIGPIPE, SIG_IGN)
alarm(8)
do {
    let executable = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
    let configurationURL = executable.deletingLastPathComponent().appendingPathComponent("binding.json")
    let attributes = try FileManager.default.attributesOfItem(atPath: configurationURL.path)
    guard attributes[.type] as? FileAttributeType == .typeRegular,
          (attributes[.ownerAccountID] as? NSNumber)?.uint32Value == getuid(),
          (attributes[.posixPermissions] as? NSNumber)?.intValue == 0o600,
          (attributes[.size] as? NSNumber)?.intValue ?? Int.max < 4096 else { throw AssistError.denied }
    let configuration = try JSONDecoder().decode(BrowserNativeConfiguration.self, from: Data(contentsOf: configurationURL))
    guard CommandLine.arguments.count >= 2,
          CommandLine.arguments[1] == configuration.extensionOrigin + "/",
          configuration.extensionOrigin.range(of: "^chrome-extension://[a-p]{32}$", options: .regularExpression) != nil,
          configuration.socketPath.range(of: "^/tmp/vault-native-[A-Za-z0-9]{6}/bridge\\.sock$", options: .regularExpression) != nil else { throw AssistError.denied }
    let message = try BrowserNativeFrame.read(from: .standardInput)
    guard message.count <= 8192,
          let request = try JSONSerialization.jsonObject(with: message) as? [String: Any],
          let action = request["action"] as? String, ["context", "overlayPoll", "overlayResult", "captureReceipts", "login", "guardCode", "prepareLogin", "autoLogin", "prepareSignup", "signupContext", "signupCapture", "signupComplete"].contains(action) else { throw AssistError.denied }
    let envelope = try JSONSerialization.data(withJSONObject: ["token": configuration.token, "request": request])
    let socket = try BrowserNativeFrame.connect(path: configuration.socketPath)
    defer { try? socket.close() }
    try socket.write(contentsOf: BrowserNativeFrame.encode(envelope))
    let response = try BrowserNativeFrame.read(from: socket)
    try FileHandle.standardOutput.write(contentsOf: BrowserNativeFrame.encode(response))
} catch {
    let response = Data("{\"ok\":false,\"error\":\"Unlock Vault and reopen this account’s browser from Vault to connect.\"}".utf8)
    if let frame = try? BrowserNativeFrame.encode(response) { try? FileHandle.standardOutput.write(contentsOf: frame) }
}
