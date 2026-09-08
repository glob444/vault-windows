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
}
