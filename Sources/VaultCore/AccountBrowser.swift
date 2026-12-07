import Foundation
import Darwin

public struct BrowserProcessInfo: Equatable, Sendable {
    public let pid: Int32
    public let parentPID: Int32
    public let arguments: [String]
    public init(pid: Int32, parentPID: Int32, arguments: [String]) {
        self.pid = pid; self.parentPID = parentPID; self.arguments = arguments
    }
}

public enum AccountBrowser {
    /// Chrome 158 gives a browser with its own profile folder a new cookie key and
    /// deletes every cookie saved under the old one, which signs the account out.
    /// With this feature off it keeps reading and writing the key older Chrome used.
    public static let cookieKeyFeature = "KeychainKeyProviderUserDataDirProtection"
    /// Chrome reads only one `--disable-features` switch, so every feature goes here.
    public static let disabledFeatures = ["MediaRouter", "Translate", "OptimizationHints", "InterestFeedContentSuggestions", cookieKeyFeature]
    public static let lowOverheadArguments = [
        "--disable-background-networking", "--disable-component-update", "--disable-sync",
        "--disable-default-apps", "--disable-breakpad", "--metrics-recording-only", "--mute-audio",
        "--process-per-site", "--renderer-process-limit=4",
        "--disable-features=" + disabledFeatures.joined(separator: ","),
        "--disable-background-mode",
    ]
    public static func profileDirectory(root: URL, accountID: UUID) -> URL {
        root.appendingPathComponent(accountID.uuidString.lowercased(), isDirectory: true)
    }
    /// `brandExtension` loads only next to `extensionDirectory`. It reports the
    /// Google Chrome brand through the debugger API, which shows a banner in
    /// every window unless Chrome is told to stay quiet about it.
    public static let brandFlag = "--silent-debugger-extension-api"
    /// Newer Chrome starts without the account's tabs and session cookies unless
    /// told to bring the last session back. Chrome ignores this for a new profile.
    public static let restoreFlag = "--restore-last-session"
    /// How Vault asks a browser to leave. On SIGINT Chrome quits the normal way:
    /// it saves the tabs and writes its cookies out. Chrome 158 treats SIGTERM as
    /// the Mac shutting down and saves no tabs.
    public static let closeSignal = SIGINT
    public static func arguments(profile: URL, extensionDirectory: URL?, url: URL, proxyPort: UInt16? = nil, bridgePort: UInt16? = nil, locale: BrowserLocale? = nil, brandExtension: URL? = nil) -> [String] {
        var args = ["--user-data-dir=\(profile.path)", "--profile-directory=Default", "--no-first-run", "--no-default-browser-check", restoreFlag] + lowOverheadArguments
        if let locale { args += locale.launchArguments }
        if let proxyPort {
            args += ["--proxy-server=socks5://127.0.0.1:\(proxyPort)",
                     "--proxy-bypass-list=<-loopback>" + (bridgePort.map { ";http://127.0.0.1:\($0)" } ?? ""),
                     "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
                     "--disable-quic", "--dns-prefetch-disable",
                     "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--webrtc-ip-handling-policy=disable_non_proxied_udp"]
        }
        if let extensionDirectory {
            let paths = ([extensionDirectory] + (brandExtension.map { [$0] } ?? [])).map(\.path).joined(separator: ",")
            args += ["--disable-extensions-except=\(paths)", "--load-extension=\(paths)"]
            if brandExtension != nil { args.append(brandFlag) }
        }
        // Chrome routes this URL to a new tab in the existing window for this
        // user-data directory, creating a window only when none is open.
        return args + [url.absoluteString]
    }
    /// Chrome ignores new network flags when a profile is already running. The
    /// brand counts too: it is what every request tells the site about the browser.
    public static func matchesNetwork(arguments: [String], expected: [String]) -> Bool {
        let prefixes = [brandFlag, "--proxy-", "--host-resolver-rules=", "--disable-quic", "--dns-prefetch-disable", "--force-webrtc-ip-handling-policy", "--webrtc-ip-handling-policy=", BrowserLocale.marker]
        func network(_ args: [String]) -> Set<String> { Set(args.filter { arg in prefixes.contains(where: arg.hasPrefix) }) }
        return network(arguments) == network(expected)
    }
    /// Exact argv matching avoids killing a similarly named profile or the user's
    /// personal Chrome. Include descendants even when they lack --user-data-dir.
    public static func profileProcesses(_ processes: [BrowserProcessInfo], profile: URL, executable: URL) -> [BrowserProcessInfo] {
        let flag = "--user-data-dir=\(profile.path)"
        var selected = Set(processes.filter { $0.arguments.first == executable.path && $0.arguments.contains(flag) }.map(\.pid))
        var changed = true
        while changed {
            changed = false
            for process in processes where selected.contains(process.parentPID) && !selected.contains(process.pid) {
                selected.insert(process.pid); changed = true
            }
        }
        return processes.filter { selected.contains($0.pid) }
    }
    public static func createProfile(_ directory: URL) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        guard directory.resolvingSymlinksInPath().standardizedFileURL == directory.standardizedFileURL else { throw AssistError.unavailable }
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory.path)
    }
    /// posix_spawn with an independent process group and detached stdio: Chrome
    /// remains alive after Vault exits, and no credential is put in argv or env.
    @discardableResult public static func launch(executable: URL, arguments: [String], environment extra: [String: String] = [:]) throws -> Int32 {
        var actions: posix_spawn_file_actions_t?
        var attributes: posix_spawnattr_t?
        posix_spawn_file_actions_init(&actions); posix_spawnattr_init(&attributes)
        defer { posix_spawn_file_actions_destroy(&actions); posix_spawnattr_destroy(&attributes) }
        for fd in 0...2 { posix_spawn_file_actions_addopen(&actions, Int32(fd), "/dev/null", O_RDWR, 0) }
        posix_spawnattr_setflags(&attributes, Int16(POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_CLOEXEC_DEFAULT | POSIX_SPAWN_SETSIGMASK))
        posix_spawnattr_setpgroup(&attributes, 0)
        // A browser started from a background thread would inherit that thread's
        // blocked signals and never hear Vault ask it to close.
        var noSignals = sigset_t(); sigemptyset(&noSignals)
        posix_spawnattr_setsigmask(&attributes, &noSignals)
        let strings = ([executable.path] + arguments).map { strdup($0) }
        defer { strings.forEach { free($0) } }
        var argv = strings + [nil]
        let allowedEnvironment = Set(["HOME", "USER", "LOGNAME", "TMPDIR", "PATH", "LANG", "LC_ALL"])
        let inherited = ProcessInfo.processInfo.environment.filter { allowedEnvironment.contains($0.key) }
        let environment = inherited.merging(extra) { $1 }.map { strdup("\($0.key)=\($0.value)") }
        defer { environment.forEach { free($0) } }
        var envp = environment + [nil]
        var pid: pid_t = 0
        let result = posix_spawn(&pid, executable.path, &actions, &attributes, &argv, &envp)
        guard result == 0 else { throw POSIXError(POSIXErrorCode(rawValue: result) ?? .EIO) }
        // Reap this child without retaining Vault or blocking its UI.
        let launchedPID = pid
        DispatchQueue.global(qos: .utility).async { var status: Int32 = 0; while waitpid(launchedPID, &status, 0) == -1 && errno == EINTR {} }
        return pid
    }
    public static func processArguments(pid: Int32) -> [String]? {
        var mib: [Int32] = [CTL_KERN, KERN_PROCARGS2, pid]
        var size = 0
        guard sysctl(&mib, 3, nil, &size, nil, 0) == 0, size >= 5, size <= 2_097_152 else { return nil }
        var bytes = [UInt8](repeating: 0, count: size)
        guard sysctl(&mib, 3, &bytes, &size, nil, 0) == 0 else { return nil }
        let argc = bytes.withUnsafeBytes { $0.loadUnaligned(as: Int32.self) }
        guard argc > 0, argc < 4096 else { return nil }
        var i = 4
        while i < size && bytes[i] != 0 { i += 1 } // executable path
        while i < size && bytes[i] == 0 { i += 1 }
        var args: [String] = []
        for _ in 0..<argc {
            let start = i
            while i < size && bytes[i] != 0 { i += 1 }
            guard i < size, let value = String(bytes: bytes[start..<i], encoding: .utf8) else { return nil }
            args.append(value); i += 1
        }
        return args
    }
    public static func processes() throws -> [BrowserProcessInfo] {
        let p = Process(); p.executableURL = URL(fileURLWithPath: "/bin/ps"); p.arguments = ["-axo", "pid=,ppid=,uid="]
        let pipe = Pipe(); p.standardOutput = pipe; p.standardError = FileHandle.nullDevice
        try p.run()
        let output = pipe.fileHandleForReading.readDataToEndOfFile(); p.waitUntilExit()
        guard p.terminationStatus == 0 else { throw AssistError.unavailable }
        return String(decoding: output, as: UTF8.self).split(separator: "\n").compactMap { line in
            let values = line.split(whereSeparator: \.isWhitespace)
            guard values.count == 3, let pid = Int32(values[0]), let parent = Int32(values[1]), UInt32(values[2]) == getuid(),
                  let argv = processArguments(pid: pid) else { return nil }
            return BrowserProcessInfo(pid: pid, parentPID: parent, arguments: argv)
        }
    }
    /// Returns how many processes it stopped. `grace` is how long the browser gets to leave by itself.
    @discardableResult public static func close(profile: URL, executable: URL, grace: TimeInterval = 2) throws -> Int {
        let targets = profileProcesses(try processes(), profile: profile, executable: executable)
        // Re-read each argv before signalling to reduce the chance of acting on
        // a reused PID; never use regex-based pkill.
        func alive(_ process: BrowserProcessInfo) -> Bool { processArguments(pid: process.pid) == process.arguments }
        // Ask the browser itself first and let it stop its own helpers. Stopping
        // the helpers first loses cookies Chrome has not written out yet.
        let flag = "--user-data-dir=\(profile.path)"
        let roots = targets.filter { $0.arguments.first == executable.path && $0.arguments.contains(flag) }
        var stopped = Set<Int32>()
        for root in roots where alive(root) && kill(root.pid, closeSignal) == 0 { stopped.insert(root.pid) }
        let deadline = Date().addingTimeInterval(grace)
        while Date() < deadline, roots.contains(where: alive) { usleep(50_000) }
        // Close must still close. Whatever is left of the list read above is
        // stopped the old way, helpers first; a helper that lost its parent is
        // no longer found by a new walk.
        for process in targets.reversed() where alive(process) && kill(process.pid, SIGTERM) == 0 { stopped.insert(process.pid) }
        return stopped.count
    }
}
