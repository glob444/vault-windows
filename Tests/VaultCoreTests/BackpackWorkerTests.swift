import XCTest
@testable import VaultCore

final class BackpackWorkerTests: XCTestCase {
    @MainActor
    func testPrivatePipeAndCleanEnvironment() async throws {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        let runtime = root.appendingPathComponent(".build/tf2-runtime/node")
        guard FileManager.default.isExecutableFile(atPath: runtime.path) else { throw XCTSkip("Run scripts/prepare-tf2.sh first") }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let script = folder.appendingPathComponent("pipe-test.cjs")
        try """
        require('node:readline').createInterface({input: process.stdin}).once('line', line => {
          const value = JSON.parse(line);
          process.stdout.write(JSON.stringify({matches: value.password === 'test-pipe-secret', argv: process.argv.slice(2), injected: !!process.env.NODE_OPTIONS}) + '\\n', () => process.exit(0));
        });
        """.write(to: script, atomically: true, encoding: .utf8)
        let received = expectation(description: "Received helper response")
        let stopped = expectation(description: "Observed helper exit")
        let worker = try BackpackWorker(runtime: runtime, script: script, receive: { data in
            let value = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
            XCTAssertEqual(value?["matches"] as? Bool, true)
            XCTAssertEqual(value?["argv"] as? [String], [])
            XCTAssertEqual(value?["injected"] as? Bool, false)
            received.fulfill()
        }, stopped: { stopped.fulfill() })
        try worker.send(["password": "test-pipe-secret"])
        await fulfillment(of: [received, stopped], timeout: 5)
        worker.cancel()
    }

    func testUsableExpandersStopAtTheSlotLimit() {
        func snapshot(slots: Int, owned: Int) -> BackpackSnapshot {
            BackpackSnapshot(steamID: "76561198000000000", slots: slots, occupied: 0, premium: true,
                             expanders: (0..<owned).map { String(100 + $0) }, beforeSlots: nil)
        }
        XCTAssertEqual(snapshot(slots: 300, owned: 5).usableExpanders, 5)
        XCTAssertEqual(snapshot(slots: 3800, owned: 5).usableExpanders, 2)
        XCTAssertEqual(snapshot(slots: 3950, owned: 5).usableExpanders, 1)
        XCTAssertEqual(snapshot(slots: 4000, owned: 5).usableExpanders, 0)
        XCTAssertFalse(snapshot(slots: 4000, owned: 5).canExpand)
        XCTAssertFalse(snapshot(slots: 300, owned: 0).canExpand)
        XCTAssertEqual(snapshot(slots: 50, owned: 60).usableExpanders, 40)
        XCTAssertEqual(snapshot(slots: 300, owned: 5).slots(afterUsing: 3), 600)
        XCTAssertEqual(snapshot(slots: 3950, owned: 5).slots(afterUsing: 1), 4000)
    }

    @MainActor
    func testBatchTimeoutFitsTheHelperLimitAndProgressDecodes() throws {
        XCTAssertEqual(BackpackWorker.timeout(using: 1), 130)
        XCTAssertLessThanOrEqual(BackpackWorker.timeout(using: 40), NodeHelperProcess.maxTimeout)
        let used = try JSONDecoder().decode(BackpackWorkerEvent.self, from: Data(#"{"event":"progress","phase":"used","used":2,"slots":500}"#.utf8))
        XCTAssertEqual(used.used, 2); XCTAssertEqual(used.slots, 500)
        let using = try JSONDecoder().decode(BackpackWorkerEvent.self, from: Data(#"{"event":"progress","phase":"using","index":1,"total":3}"#.utf8))
        XCTAssertEqual(using.index, 1); XCTAssertEqual(using.total, 3)
    }
}
