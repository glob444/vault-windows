import XCTest
@testable import VaultCore

private actor AuthenticatorResponses {
    var replies: [Data]
    var requests: [URLRequest] = []
    let result: String
    init(_ replies: [[String: Any]], result: String = "1") throws {
        self.replies = try replies.map { try JSONSerialization.data(withJSONObject: ["response": $0]) }
        self.result = result
    }
    func send(_ request: URLRequest) throws -> (Data, HTTPURLResponse) {
        requests.append(request)
        guard !replies.isEmpty else { throw SteamWebError.badResponse }
        return (replies.removeFirst(), HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: ["x-eresult": result])!)
    }
}

final class SteamAuthenticatorTests: XCTestCase {
    private let session = WebSession(steamID: "76561198000000001", accessToken: "fixture-access", refreshToken: "fixture-refresh")
    private var added: [String: Any] {
        ["status": 1, "account_name": "fixture", "shared_secret": Data(repeating: 1, count: 20).base64EncodedString(),
         "identity_secret": Data(repeating: 2, count: 20).base64EncodedString(), "revocation_code": "R12345",
         "serial_number": "123", "token_gid": "fixture-token", "server_time": "1800000000"]
    }
    private func fields(_ request: URLRequest) -> [String: String] {
        let query = String(decoding: request.httpBody ?? Data(), as: UTF8.self)
        return Dictionary(uniqueKeysWithValues: (URLComponents(string: "https://fixture.test/?" + query)?.queryItems ?? []).map { ($0.name, $0.value ?? "") })
    }

    func testEnrollmentSavesCompleteExportAndFinalizesWithServerClock() async throws {
        let fixture = try AuthenticatorResponses([added, ["success": true, "want_more": true, "server_time": "1800000030"], ["success": true]])
        let api = SteamAuthenticator(send: { try await fixture.send($0) })
        let initial = SteamGuardSetupRecord()
        let pending = try await api.add(session: session, login: "fixture", record: initial)
        XCTAssertEqual(pending.deviceID, initial.deviceID)
        XCTAssertEqual(pending.stage, .activation)
        XCTAssertEqual(pending.secrets?.revocationCode, "R12345")
        let secrets = try await api.finalize(session: session, record: pending, activationCode: "123456")
        let raw = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(XCTUnwrap(secrets.maFileJSON).utf8)) as? [String: Any])
        XCTAssertEqual(raw["fully_enrolled"] as? Bool, true)
        XCTAssertEqual(raw["serial_number"] as? String, "123")
        let parsed = try MaFile.parse(Data(try XCTUnwrap(secrets.maFileJSON).utf8))
        XCTAssertEqual(parsed.steamID, session.steamID)
        let requests = await fixture.requests
        XCTAssertEqual(requests.count, 3)
        for request in requests {
            XCTAssertNil(request.url?.query)
            XCTAssertEqual(request.url?.host, "api.steampowered.com")
            XCTAssertEqual(request.httpMethod, "POST")
            XCTAssertEqual(fields(request)["access_token"], session.accessToken)
        }
        XCTAssertEqual(fields(requests[0])["device_identifier"], initial.deviceID)
        XCTAssertEqual(fields(requests[2])["authenticator_time"], "1800000060")
        XCTAssertEqual(fields(requests[2])["authenticator_code"], SteamGuard.code(sharedSecret: Data(repeating: 1, count: 20), time: 1800000060))
    }

    func testEnrollmentRejectsWrongIdentityAndIncompleteSecrets() async throws {
        for (key, value) in [("account_name", "someone_else"), ("shared_secret", "AQ=="), ("identity_secret", "invalid"), ("revocation_code", "")] {
            var response = added; response[key] = value
            let fixture = try AuthenticatorResponses([response])
            let api = SteamAuthenticator(send: { try await fixture.send($0) })
            do { _ = try await api.add(session: session, login: "fixture", record: SteamGuardSetupRecord()); XCTFail("Accepted malformed enrollment") }
            catch { XCTAssertEqual(error as? SteamWebError, .badResponse) }
        }
    }

    func testRejectedOrExistingEnrollmentDoesNotRetry() async throws {
        for (status, expected) in [(2, SteamAuthenticatorError.phoneRequired), (29, .alreadyPresent), (84, .rejected(84))] {
            let fixture = try AuthenticatorResponses([["status": status]])
            let api = SteamAuthenticator(send: { try await fixture.send($0) })
            do { _ = try await api.add(session: session, login: "fixture", record: SteamGuardSetupRecord()); XCTFail("Accepted rejected enrollment") }
            catch { XCTAssertEqual(error as? SteamAuthenticatorError, expected) }
            let requests = await fixture.requests
            XCTAssertEqual(requests.count, 1)
        }
    }

    func testPendingMaterialCannotBeEnrolledAgainOrActivatedForAnotherAccount() async throws {
        let fixture = try AuthenticatorResponses([added])
        let api = SteamAuthenticator(send: { try await fixture.send($0) })
        let pending = try await api.add(session: session, login: "fixture", record: SteamGuardSetupRecord())
        do { _ = try await api.add(session: session, login: "fixture", record: pending); XCTFail("Duplicated authenticator") }
        catch { XCTAssertEqual(error as? SteamWebError, .badResponse) }
        var other = session; other.steamID = "76561198000000002"
        do { _ = try await api.finalize(session: other, record: pending, activationCode: "123456"); XCTFail("Activated wrong account") }
        catch { XCTAssertEqual(error as? SteamWebError, .badResponse) }
        let requests = await fixture.requests
        XCTAssertEqual(requests.count, 1)
    }

    func testActivationRejectionAndClockChecksAreBounded() async throws {
        for responses in [[["status": 89, "success": false]], Array(repeating: ["success": true, "want_more": true], count: 10)] {
            let fixture = try AuthenticatorResponses([added] + responses)
            let api = SteamAuthenticator(send: { try await fixture.send($0) })
            let pending = try await api.add(session: session, login: "fixture", record: SteamGuardSetupRecord())
            do { _ = try await api.finalize(session: session, record: pending, activationCode: "123456"); XCTFail("Unexpected activation") }
            catch { if responses.count == 1 { XCTAssertEqual(error as? SteamAuthenticatorError, .invalidCode) } }
            let requests = await fixture.requests
            XCTAssertEqual(requests.count, responses.count + 1)
            XCTAssertNotNil(pending.secrets)
        }
    }

    func testEmailSignInCodeUsesBoundProtobufChallengeAndPropagatesRejection() async throws {
        for result in ["1", "65"] {
            let auth = SteamAuth(send: { request in
                XCTAssertNil(request.url?.query)
                XCTAssertEqual(request.url?.path, "/IAuthenticationService/UpdateAuthSessionWithSteamGuardCode/v1")
                let encoded = URLComponents(string: "https://fixture.test/?" + String(decoding: request.httpBody!, as: UTF8.self))!.queryItems!.first!.value!
                let body = try ProtobufReader(XCTUnwrap(Data(base64Encoded: encoded)))
                XCTAssertEqual(body.uint64(1), 42)
                XCTAssertEqual(body.uint64(2), 76561198000000001)
                XCTAssertEqual(body.string(3), "AB123")
                XCTAssertEqual(body.uint64(4), 2)
                return (Data(), HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: ["x-eresult": result])!)
            })
            do {
                try await auth.completeEmailChallenge(clientID: 42, steamID: 76561198000000001, hint: "f***@example.test") { hint in
                    XCTAssertEqual(hint, "f***@example.test"); return "AB123"
                }
                XCTAssertEqual(result, "1")
            } catch { XCTAssertEqual(result, "65"); XCTAssertTrue(error.localizedDescription.contains("email sign-in code")) }
        }
        let blocked = SteamAuth(send: { _ in XCTFail("Unexpected request"); throw SteamWebError.badResponse })
        do { try await blocked.completeEmailChallenge(clientID: 1, steamID: 1, hint: nil, emailCode: nil); XCTFail("No code provided") }
        catch { XCTAssertEqual(error as? SteamWebError, .needsEmailCode(nil)) }
    }
}
