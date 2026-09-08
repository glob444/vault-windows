import XCTest
import Darwin
@testable import VaultCore

final class NodeHelperProcessTests: XCTestCase {
    private var runtime: URL {
        URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent(".build/tf2-runtime/node")
    }
    private func fixture(_ source: String) throws -> URL {
        guard FileManager.default.isExecutableFile(atPath: runtime.path),
              FileManager.default.isExecutableFile(atPath: "/usr/bin/sandbox-exec") else {
            throw XCTSkip("Bundled Node and sandbox-exec are required")
        }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("node-helper-test-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try source.write(to: root.appendingPathComponent("test.cjs"), atomically: true, encoding: .utf8)
        return root
    }

    @MainActor func testSandboxDeniesWritesReadsAndOutsideNetworkButAllowsRelay() async throws {
        let source = #"""
        const fs = require('node:fs'), net = require('node:net');
        const rl = require('node:readline').createInterface({input:process.stdin});
        const connect = (host,port) => new Promise(resolve => {
          const socket = net.connect({host,port});
          let done = false;
          const finish = ok => {if(done)return;done=true;socket.destroy();resolve(ok);};
          socket.once('connect',()=>finish(true)); socket.once('error',()=>finish(false));
          socket.setTimeout(500,()=>finish(false));
        });
        rl.once('line',async line=>{
          const value=JSON.parse(line);
          let wrote=false,read=false;
          try {fs.writeFileSync(value.writePath,'probe');wrote=true;} catch {}
          try {fs.readFileSync(value.readPath);read=true;} catch {}
          const relay=await connect('127.0.0.1',value.relayPort);
          const outside=await connect('1.1.1.1',443);
          process.stdout.write(JSON.stringify({wrote,read,relay,outside,environment:Object.keys(process.env),
            argv:process.argv.slice(2), matches:value.password==='test-pipe-secret'})+'\n',()=>process.exit(0));
        });
        """#
        let root = try fixture(source)
        let outside = root.deletingLastPathComponent().appendingPathComponent("helper-unreadable-" + UUID().uuidString)
        let writePath = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".vault-helper-probe-" + UUID().uuidString)
        try Data("nonsecret read probe".utf8).write(to: outside)
        defer {
            try? FileManager.default.removeItem(at: root)
            try? FileManager.default.removeItem(at: outside)
            try? FileManager.default.removeItem(at: writePath)
        }
        let received = expectation(description: "Sandbox result")
        let stopped = expectation(description: "Helper stopped")
        let helper = try NodeHelperProcess(runtime: runtime, script: root.appendingPathComponent("test.cjs"), receive: { data in
            let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
            for name in ["wrote", "read", "outside"] { XCTAssertEqual(object?[name] as? Bool, false, name) }
            for name in ["relay", "matches"] { XCTAssertEqual(object?[name] as? Bool, true, name) }
            // CoreFoundation synthesizes this one macOS bookkeeping variable even
            // for a Node process launched with an empty envp; no caller env is inherited.
            XCTAssertEqual((object?["environment"] as? [String])?.filter { $0 != "__CF_USER_TEXT_ENCODING" }, [])
            XCTAssertEqual(object?["argv"] as? [String], [])
            received.fulfill()
        }, stopped: { stopped.fulfill() })
        try helper.send(["password":"test-pipe-secret", "writePath":writePath.path, "readPath":outside.path])
        await fulfillment(of: [received, stopped], timeout: 8)
        helper.cancel()
        XCTAssertFalse(FileManager.default.fileExists(atPath: writePath.path))
    }

    @MainActor func testReplyArrivesWhileHelperKeepsItsInputOpen() async throws {
        let root = try fixture(#"process.stdin.once('data',()=>process.stdout.write('ready\n'));setInterval(()=>{},1000);"#)
        defer { try? FileManager.default.removeItem(at: root) }
        let received = expectation(description: "Reply before helper exit")
        let helper = try NodeHelperProcess(runtime: runtime, script: root.appendingPathComponent("test.cjs"),
            receive: { data in XCTAssertEqual(data, Data("ready".utf8)); received.fulfill() }, stopped: {})
        defer { helper.cancel() }
        try helper.send(["operation":"fixture"])
        await fulfillment(of: [received], timeout: 3)
        XCTAssertTrue(helper.isRunning)
    }

    @MainActor func testDeadlineStopsSilentHelperAndNotifiesOnce() async throws {
        let root = try fixture("setInterval(()=>{},1000);")
        defer { try? FileManager.default.removeItem(at: root) }
        let startedAt = Date()
        let stopped = expectation(description: "Deadline")
        stopped.assertForOverFulfill = true
        let helper = try NodeHelperProcess(runtime: runtime, script: root.appendingPathComponent("test.cjs"),
                                           timeout: 0.3, receive: { _ in XCTFail("Silent helper produced output") },
                                           stopped: { stopped.fulfill() })
        await fulfillment(of: [stopped], timeout: 4)
        XCTAssertGreaterThanOrEqual(Date().timeIntervalSince(startedAt), 0.25)
        XCTAssertThrowsError(try helper.send(["operation":"later"]))
        helper.cancel()
    }

    @MainActor func testOversizedInputRejectedBeforePipeWrite() async throws {
        let root = try fixture("process.stdin.resume();")
        defer { try? FileManager.default.removeItem(at: root) }
        let helper = try NodeHelperProcess(runtime: runtime, script: root.appendingPathComponent("test.cjs"),
                                           receive: { _ in }, stopped: {})
        defer { helper.cancel() }
        XCTAssertThrowsError(try helper.send(["value": String(repeating: "x", count: 32768)]))
    }

    @MainActor func testOversizedOutputStopsHelperWithoutDeliveringIt() async throws {
        let root = try fixture(#"process.stdout.write('ready\n');process.stdout.write('x'.repeat(70000));setInterval(()=>{},1000);"#)
        defer { try? FileManager.default.removeItem(at: root) }
        let started = expectation(description: "Helper actually started")
        let stopped = expectation(description: "Output cap")
        let helper = try NodeHelperProcess(runtime: runtime, script: root.appendingPathComponent("test.cjs"),
                                           receive: { data in
                                               XCTAssertEqual(String(decoding: data, as: UTF8.self), "ready")
                                               started.fulfill()
                                           },
                                           stopped: { stopped.fulfill() })
        await fulfillment(of: [started, stopped], timeout: 5)
        helper.cancel()
    }

    @MainActor func testHelperUsesAccountProxyAndRejectsBlockedDestination() async throws {
        let source = #"""
        const net = require('node:net');
        require('node:readline').createInterface({input:process.stdin}).once('line', value=>{
          const request=JSON.parse(value), s=net.connect(request.relayPort,'127.0.0.1');
          let pending=Buffer.alloc(0), greeted=false;
          s.on('connect',()=>s.write(Buffer.from([5,1,0])));
          s.on('data',chunk=>{
            pending=Buffer.concat([pending,chunk]);
            if(!greeted && pending.length>=2){
              greeted=true;pending=pending.subarray(2);
              const host=Buffer.from(request.host);
              s.write(Buffer.concat([Buffer.from([5,1,0,3,host.length]),host,Buffer.from([1,187])]));
            }
            if(greeted && pending.length>=10){
              process.stdout.write(JSON.stringify({status:pending[1]})+'\n',()=>{s.destroy();process.exit(0);});
            }
          });
        });
        """#
        let root = try fixture(source), upstream = try ProxyFixture()
        defer { try? FileManager.default.removeItem(at: root) }
        for (host, status) in [("api.steampowered.com", 0), ("example.com", 2)] {
            let response = expectation(description: host)
            let stopped = expectation(description: "Stopped")
            let helper = try NodeHelperProcess(runtime: runtime, script: root.appendingPathComponent("test.cjs"),
                                               proxyEndpoint: upstream.endpoint("socks_auth"), auditDestinations: true, receive: { data in
                let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
                XCTAssertEqual(object?["status"] as? Int, status)
                response.fulfill()
            }, stopped: { stopped.fulfill() })
            try helper.send(["host":host])
            await fulfillment(of: [response, stopped], timeout: 5)
            XCTAssertEqual(helper.destinationAudit, status == 0 ? [host] : [])
            helper.cancel()
        }
        let routed = upstream.events.filter { $0["event"] as? String == "socks" }
        XCTAssertEqual(routed.count, 1)
        XCTAssertEqual(routed.first?["host"] as? String, "api.steampowered.com")
    }

    @MainActor func testBundledBackpackHelperLoadsInsideSandboxAndRejectsInvalidRequest() async throws {
        let package = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        let script = package.appendingPathComponent("Resources/TF2Utility/worker.cjs")
        let received = expectation(description: "Bundled helper rejected request")
        let stopped = expectation(description: "Bundled helper exited")
        let helper = try NodeHelperProcess(runtime: runtime, script: script, receive: { data in
            let event = try? JSONDecoder().decode(BackpackWorkerEvent.self, from: data)
            XCTAssertEqual(event?.event, "error")
            XCTAssertEqual(event?.code, "INVALID_REQUEST")
            received.fulfill()
        }, stopped: { stopped.fulfill() })
        try helper.send(["operation":"invalid"])
        await fulfillment(of: [received, stopped], timeout: 5)
        helper.cancel()
    }
}
