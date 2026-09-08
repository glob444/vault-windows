import Foundation
import Security

let app = URL(fileURLWithPath: CommandLine.arguments[1]).standardizedFileURL
let node = app.appendingPathComponent("Contents/Resources/TF2Runtime/node")
for executable in [app, app.appendingPathComponent("Contents/MacOS/VaultBrowserBridge"), node] {
    var code: SecStaticCode?
    guard SecStaticCodeCreateWithPath(executable as CFURL, [], &code) == errSecSuccess, let code,
          SecStaticCodeCheckValidityWithErrors(code, SecCSFlags(rawValue: kSecCSStrictValidate | kSecCSCheckNestedCode), nil, nil) == errSecSuccess else {
        fatalError("Code signature verification failed.")
    }
    var information: CFDictionary?
    guard SecCodeCopySigningInformation(code, SecCSFlags(rawValue: kSecCSSigningInformation), &information) == errSecSuccess,
          let values = information as? [String:Any], let flags = values[kSecCodeInfoFlags as String] as? NSNumber,
          flags.uint32Value & 0x10000 != 0 else { fatalError("Hardened runtime is missing.") }
    let entitlements = values[kSecCodeInfoEntitlementsDict as String] as? [String:Any] ?? [:]
    if executable == node {
        guard entitlements.count == 1, entitlements["com.apple.security.cs.allow-jit"] as? Bool == true else {
            fatalError("Node must have only allow-jit.")
        }
    } else if !entitlements.isEmpty { fatalError("App and browser helper must have no entitlements.") }
}
let process = Process()
process.executableURL = node; process.arguments = ["-e", "0"]; process.environment = [:]
process.standardInput = FileHandle.nullDevice; process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
try process.run(); process.waitUntilExit()
guard process.terminationStatus == 0 else { fatalError("Node failed its no-data startup check.") }
print("Hardened signatures verified; Node starts with allow-jit only.")
