import XCTest
@testable import VaultCore

final class SteamClientLoginTests: XCTestCase {
    private let steamID = "76561198000000000"
    private var runtime: URL {
        URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent(".build/tf2-runtime/node")
    }
    private func fixture(_ source: String) throws -> URL {
        guard FileManager.default.isExecutableFile(atPath: runtime.path) else { throw XCTSkip("Bundled Node required") }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("client-login-test-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try source.write(to: root.appendingPathComponent("login.cjs"), atomically: true, encoding: .utf8)
        return root
    }
    private func token(subject: String? = nil, audience: [String] = ["client", "web"]) throws -> String {
        let data = try JSONSerialization.data(withJSONObject: ["sub":subject ?? steamID, "aud":audience, "exp":2_000_000_000])
        return "e30." + data.base64EncodedString().replacingOccurrences(of:"+",with:"-").replacingOccurrences(of:"/",with:"_").replacingOccurrences(of:"=",with:"") + ".fixture"
    }
    @MainActor private func signIn(script: URL, timeout: TimeInterval = 3) async throws -> RefreshToken {
        try await SteamClientLogin(runtime: runtime, script: script, steamID: steamID, timeout: timeout)
            .signIn(login: "testaccount", password: "synthetic-password", code: "BCDFG")
    }
    @MainActor func testCannedTokenTravelsOnlyThroughPipeAndHasValidatedClaims() async throws {
        let canned = try token()
        let root = try fixture("""
        require('node:readline').createInterface({input:process.stdin}).once('line',line=>{
          const r=JSON.parse(line);
          if(r.operation!=='login'||r.password!=='synthetic-password'||r.code!=='BCDFG'||!r.relayPort)process.exit(1);
          process.stdout.write(JSON.stringify({event:'result',refreshToken:'\(canned)'})+'\\n');
        });
        """)
        defer { try? FileManager.default.removeItem(at: root) }
        let result = try await signIn(script: root.appendingPathComponent("login.cjs"))
        XCTAssertEqual(result.steamID, steamID)
        XCTAssertEqual(result.audiences, ["client", "web"])
        XCTAssertEqual(result.expiresAt, Date(timeIntervalSince1970: 2_000_000_000))
        XCTAssertTrue(result.withBytes { $0 == Data(canned.utf8) })
        XCTAssertFalse(String(reflecting: result).contains(canned))
        XCTAssertEqual(Mirror(reflecting: result).children.count, 0)
        result.zeroize()
        XCTAssertTrue(result.withBytes { $0.isEmpty })
    }
    @MainActor func testMismatchedSubjectAndMissingClientAudienceRejected() async throws {
        for canned in [try token(subject:"76561198000000001"), try token(audience:["web"]), "malformed"] {
            let root = try fixture("process.stdin.once('data',()=>process.stdout.write(JSON.stringify({event:'result',refreshToken:'\(canned)'})+'\\n'));")
            defer { try? FileManager.default.removeItem(at: root) }
            do { _ = try await signIn(script: root.appendingPathComponent("login.cjs")); XCTFail("Invalid token accepted") }
            catch let error as SteamClientLogin.Failure { XCTAssertTrue([.accountMismatch,.invalidToken].contains(error)) }
        }
    }
    @MainActor func testHelperErrorsAreMappedAndUnknownDetailsDiscarded() async throws {
        for (code, expected) in [("ACCOUNT_MISMATCH", SteamClientLogin.Failure.accountMismatch), ("EMAIL_GUARD", .emailGuard), ("GUARD_REJECTED", .guardRejected), ("TIMEOUT", .timedOut), ("synthetic-secret", .connectionFailed)] {
            let root = try fixture("process.stdin.once('data',()=>process.stdout.write(JSON.stringify({event:'error',code:'\(code)'})+'\\n'));")
            defer { try? FileManager.default.removeItem(at: root) }
            do { _ = try await signIn(script: root.appendingPathComponent("login.cjs")); XCTFail("Error accepted") }
            catch let error as SteamClientLogin.Failure { XCTAssertEqual(error, expected); XCTAssertFalse(String(reflecting:error).contains("synthetic-secret")) }
        }
    }
    @MainActor func testRealLoginScriptLoadsInsideSandboxWithoutStartingLogin() async throws {
        let script = runtime.deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("Resources/TF2Utility/login.cjs")
        do {
            _ = try await SteamClientLogin(runtime: runtime, script: script, steamID: steamID, timeout: 5)
                .signIn(login: "", password: "", code: "")
            XCTFail("Invalid login accepted")
        } catch let error as SteamClientLogin.Failure { XCTAssertEqual(error, .invalidRequest) }
    }

    @MainActor func testSilentHelperTimesOutAndCancellationReturnsPromptly() async throws {
        let root = try fixture("process.stdin.resume();")
        defer { try? FileManager.default.removeItem(at: root) }
        let script = root.appendingPathComponent("login.cjs")
        do { _ = try await signIn(script: script, timeout: 0.2); XCTFail("Deadline ignored") }
        catch let error as SteamClientLogin.Failure { XCTAssertEqual(error,.timedOut) }
        let task = Task { try await signIn(script: script) }
        try await Task.sleep(for:.milliseconds(100)); task.cancel()
        do { _ = try await task.value; XCTFail("Cancellation ignored") }
        catch let error as SteamClientLogin.Failure { XCTAssertEqual(error,.cancelled) }
    }
    @MainActor func testMalformedAndDuplicateRepliesRejectedWithoutLeakingOutput() async throws {
        for reply in [#"{"event":"result","refreshToken":"synthetic-secret","refreshToken":"another"}"#, #"{"event":"result","refreshToken":null}"#, "synthetic-secret"] {
            let encoded = try JSONSerialization.data(withJSONObject: [reply])
            let jsArray = String(decoding: encoded, as: UTF8.self)
            let root = try fixture("process.stdin.once('data',()=>process.stdout.write(\(jsArray)[0]+'\\n'));")
            defer { try? FileManager.default.removeItem(at: root) }
            do { _ = try await signIn(script: root.appendingPathComponent("login.cjs")); XCTFail("Malformed reply accepted") }
            catch let error as SteamClientLogin.Failure { XCTAssertEqual(error,.invalidResponse) }
        }
    }
}
