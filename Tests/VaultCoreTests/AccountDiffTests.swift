import XCTest
@testable import VaultCore

final class AccountDiffTests: XCTestCase {
    func testPasswordAndGuardSummariesDoNotContainSecrets() {
        let before = Account(displayName: "Alice", login: "alice", password: "old-password")
        var after = before
        after.password = "new-password"
        XCTAssertEqual(AccountDiff.changedFields(from: before, to: after), ["Password"])
        XCTAssertEqual(AccountDiff.summary(from: before, to: after), "Password changed")
        after.guardSecrets = GuardSecrets(sharedSecret: "shared-secret", identitySecret: "identity-secret")
        let summary = AccountDiff.summary(from: before, to: after)
        XCTAssertTrue(summary.contains("Steam Guard changed"))
        for value in [before.password, after.password, "shared-secret", "identity-secret"] { XCTAssertFalse(summary.contains(value)) }
    }

    func testLoginSummaryContainsOldAndNewNames() {
        let before = Account(displayName: "Alice", login: "alice")
        var after = before
        after.login = "newalice"
        XCTAssertEqual(AccountDiff.changedFields(from: before, to: after), ["Login"])
        XCTAssertEqual(AccountDiff.summary(from: before, to: after), "Login changed from alice to newalice")
    }

    func testDatesAndSessionsDoNotCountAsEdits() {
        let before = Account(displayName: "Alice", login: "alice")
        var after = before
        after.updatedAt = .distantFuture
        after.webSession = WebSession(steamID: "1", accessToken: "access", refreshToken: "refresh")
        XCTAssertEqual(AccountDiff.changedFields(from: before, to: after), [])
        XCTAssertEqual(AccountDiff.summary(from: before, to: before), "")
    }

    func testFieldsAreComparedByIDAndSecretKindsStayRedacted() {
        let before = Account(displayName: "Alice", login: "alice", fields: [
            Field(label: "Email", value: "a@example.com"), Field(label: "Recovery", value: "hidden-before", kind: .secret)
        ])
        var after = before
        after.fields[0].value = "b@example.com"
        after.fields[1].value = "hidden-after"
        after.fields[1].kind = .text
        let summary = AccountDiff.summary(from: before, to: after)
        XCTAssertTrue(summary.contains("a@example.com to b@example.com"))
        XCTAssertFalse(summary.contains("hidden-before"))
        XCTAssertFalse(summary.contains("hidden-after"))
        after.fields[0] = Field(label: "Email", value: "a@example.com")
        XCTAssertTrue(AccountDiff.summary(from: before, to: after).contains("Field Email removed"))
        XCTAssertTrue(AccountDiff.summary(from: before, to: after).contains("Field Email added"))
    }

    func testAccountFlagsNotesAndAttachmentsAreReported() {
        let before = Account(displayName: "Alice", login: "alice", attachments: [
            Attachment(filename: "a.png", label: "A", byteCount: 1), Attachment(filename: "b.png", label: "B", byteCount: 2)
        ])
        var after = before
        after.archived = true; after.agentVisible = true; after.notes = "private notes"
        after.attachments.removeAll()
        XCTAssertEqual(AccountDiff.changedFields(from: before, to: after), ["Archived", "Agent visibility", "Notes", "Attachments"])
        XCTAssertTrue(AccountDiff.summary(from: before, to: after).contains("2 attachments removed"))
        XCTAssertFalse(AccountDiff.summary(from: before, to: after).contains("private notes"))
    }
}
