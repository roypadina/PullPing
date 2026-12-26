import XCTest
@testable import PullPingCore

/// N-11 and N-13: the packaged plugin's version, and which folders make a Claude session count as open.
final class ConnectionQATests: QACase {
    private let repo = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

    /// Runs bash with exactly this environment.
    private func bash(_ script: String, _ environment: [String: String]) throws -> (output: String, status: Int32) {
        let process = Process(), out = Pipe()
        (process.executableURL, process.arguments, process.currentDirectoryURL) = (URL(fileURLWithPath: "/bin/bash"), ["-c", script], repo)
        process.environment = environment.merging(["PATH": "/usr/bin:/bin", "HOME": sandbox.path]) { a, _ in a }
        process.standardOutput = out
        try process.run()
        let data = out.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return (String(decoding: data, as: UTF8.self), process.terminationStatus)
    }

    func test_N11_thePackagedPluginTakesTheAppsVersion() throws {
        let script = try String(contentsOf: repo.appendingPathComponent("Scripts/package_app.sh"), encoding: .utf8).components(separatedBy: "\n")
        let sed = try XCTUnwrap(script.first { $0.hasPrefix("sed ") && $0.contains("plugin.json") }, "HARNESS: no sed line")
        let version = script.filter { $0.contains("PLUGIN_VERSION=") || $0.contains("PLUGIN_VERSION+=") }
        XCTAssertEqual(version.count, 2, "HARNESS: \(version)")
        let source = try Data(contentsOf: repo.appendingPathComponent("plugin/pullping/.claude-plugin/plugin.json"))
        let original = try XCTUnwrap(JSONSerialization.jsonObject(with: source) as? [String: Any])
        let copy = sandbox.appendingPathComponent("claude-plugin/pullping/.claude-plugin/plugin.json")
        try FileManager.default.createDirectory(at: copy.deletingLastPathComponent(), withIntermediateDirectories: true)
        evidence("when-lines.txt", (version + [sed]).joined(separator: "\n"))

        var results: [String] = []
        for given in ["9.9.9", "9.9.9-dev.42"] {
            try source.write(to: copy)
            XCTAssertEqual(try bash(sed, ["PLUGIN_VERSION": given, "RESOURCES_DIR": sandbox.path]).status, 0)
            var got = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: copy)) as? [String: Any], "still JSON")
            XCTAssertEqual(got["version"] as? String, given)
            results.append(String(decoding: try Data(contentsOf: copy), as: UTF8.self))
            got["version"] = original["version"]
            XCTAssertEqual(got as NSDictionary, original as NSDictionary, "nothing else changes")
        }
        evidence("then-plugin.json.txt", results.joined(separator: "\n"))

        // Where the version comes from: Info.plist, with the build number on a development build.
        let info = try XCTUnwrap(NSDictionary(contentsOf: repo.appendingPathComponent("Info.plist")))
        let short = try XCTUnwrap(info["CFBundleShortVersionString"] as? String), build = try XCTUnwrap(info["CFBundleVersion"] as? String)
        for (release, want) in [("1", short), ("", "\(short)-dev.\(build)")] {
            let got = try bash(version.joined(separator: "\n") + "\nprintf %s \"$PLUGIN_VERSION\"", ["RELEASE": release])
            XCTAssertEqual(got.output, want, "RELEASE=\(release)")
        }
    }

    func test_N13_aSessionOpenUnderAnyClaudeProfileFolderCountsAsOpen() throws {
        let home = sandbox.appendingPathComponent("home"), id = UUID().uuidString.lowercased(), now = Date()
        let env = ["HOME": home.path, "PULLPING_LIVE_DIR": sandbox.appendingPathComponent("live").path,
                   "PULLPING_REQUESTS": sandbox.appendingPathComponent("requests").path]
        func register(under folder: String) throws -> URL {
            let file = home.appendingPathComponent("\(folder)/sessions/\(getpid()).json")
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data("{\"pid\":\(getpid()),\"sessionId\":\"\(id)\",\"status\":\"idle\"}".utf8).write(to: file)
            return file
        }
        /// Two looks, 10 seconds apart, at a fresh delivery for the session.
        func looks() -> [Delivery.Action] {
            let store = AutomationStore(url: nil)
            let record = PendingDelivery(ruleID: UUID(), ruleName: "Re-review", prID: "PR_1", url: "https://github.com/o/r/pull/12", repo: "o/r", number: 12,
                                         eventID: "e1", label: "New commits", actor: "ann", head: "0123456789abcdef", conversation: id, agent: .claude,
                                         cwd: sandbox.path, prompt: "do it", createdAt: now)
            store.mutate { $0.deliveries = [record] }
            let desk = DeliveryDesk(store: store, env: env)
            return [0.0, 10].flatMap { after in desk.current(record).flatMap { desk.look($0, now: now + after) }?.actions ?? [] }
        }
        func resumes(_ actions: [Delivery.Action]) -> Bool { actions.contains { if case .resume = $0 { true } else { false } } }

        let file = try register(under: ".claude-work")
        let open = looks()
        XCTAssertFalse(open.isEmpty, "HARNESS: no look")
        XCTAssertFalse(resumes(open), "open on another profile: \(open)")
        // Not a profile folder: the same entry counts for nothing, so the second look resumes.
        try FileManager.default.removeItem(at: file)
        _ = try register(under: ".claudex")
        let gone = looks()
        XCTAssertTrue(resumes(gone), "HARNESS: \(gone)")
        evidence("then-looks.txt", "under .claude-work: \(open)\nunder .claudex: \(gone)")
    }
}
