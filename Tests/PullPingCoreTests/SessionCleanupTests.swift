import XCTest
@testable import PullPingCore

final class SessionCleanupTests: XCTestCase {
    let day: TimeInterval = 86_400

    func link(_ repo: String, _ number: Int, session: String = "s-1") -> SessionLink {
        SessionLink(pr: PRRef(repo: repo, number: number), agent: .claude, sessionID: session, cwd: "/tmp", setAt: t0, source: "cli", by: "")
    }

    func tracked(_ repo: String, _ number: Int, state: PRState, closedAt: Date?, account: UUID = UUID()) -> TrackedPR {
        var pr = TrackedPR(id: "\(repo)#\(number)", accountID: account, firstTrackedAt: t0)
        (pr.repo, pr.number, pr.state, pr.closedAt) = (repo, number, state, closedAt)
        return pr
    }

    /// `GraphQL.items` replies: per alias a state ("MERGED", "CLOSED", "OPEN"), an issue state ("issue:CLOSED"), nil = not found.
    func reply(_ items: [String?]) -> Data {
        let data = items.enumerated().map { i, item -> String in
            guard let item else { return "\"i\(i)\": null" }
            let closed = "\"closedAt\": \"\(t0.addingTimeInterval(-20 * day).ISO8601Format())\""
            let node = item.hasPrefix("issue:") ? "{\"issueState\": \"\(item.dropFirst(6))\", \(closed)}"
                : "{\"state\": \"\(item)\", \(closed), \"mergedAt\": \(item == "MERGED" ? "\"\(t0.addingTimeInterval(-20 * day).ISO8601Format())\"" : "null")}"
            return "\"i\(i)\": {\"issueOrPullRequest\": \(node)}"
        }
        return Data(#"{"data": {\#(data.joined(separator: ", "))}, "errors": [{"type": "NOT_FOUND", "message": "Could not resolve"}]}"#.utf8)
    }

    func testDecision() {
        let known: [String: SessionCleanup.Item] = [
            "o/r#1": .init(state: .merged, closedAt: t0.addingTimeInterval(-20 * day)),  // merged long ago: drop
            "o/r#2": .init(state: .merged, closedAt: t0.addingTimeInterval(-2 * day)),  // merged recently: keep
            "o/r#3": .init(state: .open, closedAt: nil),  // open: keep
            "o/r#5": .init(state: .closed, closedAt: t0.addingTimeInterval(-15 * day)),  // closed: drop
            "o/r#6": .init(state: .merged, closedAt: t0.addingTimeInterval(-14 * day)),  // exactly 14 days: drop
            "o/r#7": .init(state: .merged, closedAt: t0.addingTimeInterval(-14 * day + 1)),  // a second short: keep
            "o/r#8": .init(state: .merged, closedAt: nil),  // no date: keep
        ]
        let links = (1...8).map { link("O/R", $0) }  // any case of the repository name
        let dropped = SessionCleanup.drops(links, known: known, days: 14, now: t0).map(\.pr.number)
        XCTAssertEqual(dropped, [1, 5, 6], "#4 is unknown: kept")
    }

    /// Answers each aliased item by its number (`byNumber`; missing = not found).
    func answering(_ byNumber: [Int: String]) -> (URLRequest) -> FakeTransport.Reply {
        { request in
            let variables = FakeTransport.operation(request).variables
            return (200, [:], self.reply((0..<variables.count / 3).map { byNumber[variables["k\($0)"] as! Int] }))
        }
    }

    func testResolveAsksGitHubForUntrackedOnly() async {
        var state = TrackedState()
        let pr = tracked("o/r", 1, state: .merged, closedAt: t0)
        state.prs[pr.id] = pr
        let answer = answering([2: "MERGED", 4: "issue:CLOSED"])
        let fake = FakeTransport { request in
            request.value(forHTTPHeaderField: "Authorization") == "bearer bad" ? (401, [:], Data()) : answer(request)
        }
        let links = [link("o/r", 1), link("o/r", 2), link("gone/x", 3), link("me/issues", 4)]
        // The owner's account first; a failing one leaves them to the next; one without a token never asks.
        let readers = [SessionCleanup.Reader(login: "other", token: "good"), SessionCleanup.Reader(login: "me", token: "bad"),
                       SessionCleanup.Reader(login: "nobody", token: "")]
        let known = await SessionCleanup.resolve(links, known: SessionCleanup.tracked(state), readers: readers, transport: fake)
        XCTAssertEqual(fake.requests.map { $0.value(forHTTPHeaderField: "Authorization") }, ["bearer bad", "bearer good"])
        let asked = FakeTransport.operation(fake.requests[1])
        XCTAssertEqual(asked.name, "Items")
        XCTAssertEqual(asked.variables.count, 9, "three untracked items; the tracked one is not asked")
        XCTAssertEqual(known["o/r#1"]?.closedAt, t0, "from tracked state")
        XCTAssertEqual(known["o/r#2"], .init(state: .merged, closedAt: t0.addingTimeInterval(-20 * day)))
        XCTAssertNil(known["gone/x#3"], "not found: unknown")
        XCTAssertEqual(known["me/issues#4"]?.state, .closed)
    }

    func testRunRemovesKeepsRunningAndDryRun() async {
        let store = AutomationStore(url: nil)
        store.mutate { $0.sessions = [link("o/r", 1, session: "a"), link("o/r", 2, session: "b"), link("o/r", 3, session: "c")] }
        var state = TrackedState()
        for n in 1...3 { let pr = tracked("o/r", n, state: .merged, closedAt: t0.addingTimeInterval(-30 * day)); state.prs[pr.id] = pr }
        let none = FakeTransport { _ in XCTFail("all tracked: no GitHub call"); return (500, [:], Data()) }
        let dry = await SessionCleanup.run(store: store, state: state, readers: [], days: 14, now: t0, dryRun: true, transport: none) { _ in ["b"] }
        XCTAssertEqual(dry.removed.map(\.link.sessionID), ["a", "c"])
        XCTAssertEqual(dry.running.map(\.sessionID), ["b"])
        XCTAssertEqual(store.load().sessions.count, 3, "a dry run changes nothing")
        let real = await SessionCleanup.run(store: store, state: state, readers: [], days: 14, now: t0, dryRun: false, transport: none) { _ in ["b"] }
        XCTAssertEqual(real.removed.count, 2)
        XCTAssertEqual(store.load().sessions.map(\.sessionID), ["b"])
        XCTAssertEqual(SessionCleanup.entries(real, at: t0).map(\.automation), ["Removed o/r #1", "Removed o/r #3"])
        XCTAssertTrue(SessionCleanup.entries(real, at: t0).allSatisfy { $0.prID == nil && $0.kind == .run })
    }

    func testParsePrune() throws {
        XCTAssertTrue(try AutomationCLI.parsePrune([]) == (nil, false, false))
        XCTAssertTrue(try AutomationCLI.parsePrune(["--older-than", "7", "--dry-run", "--json"]) == (7, true, true))
        XCTAssertThrowsError(try AutomationCLI.parsePrune(["--older-than", "x"]))
        XCTAssertThrowsError(try AutomationCLI.parsePrune(["--older-than", "400"]))
        XCTAssertThrowsError(try AutomationCLI.parsePrune(["--days", "7"]))
        XCTAssertThrowsError(try AutomationCLI.parsePrune(["extra"]))
        XCTAssertTrue(AutomationCLI.run(["session", "--help"], store: AutomationStore(url: nil), env: [:], now: t0).output.contains("prune   [--older-than <days>]"))
    }

    func testPruneCommand() async throws {
        let store = AutomationStore(url: nil)
        store.mutate { $0.sessions = [link("o/r", 1, session: "aaaaaaaa-1"), link("o/r", 2, session: "bbbbbbbb-2")] }
        let account = Account(login: "o")
        let prefs = Prefs.memory([DefaultsKey.accounts: try JSONEncoder().encode([account])])
        let fake = FakeTransport(handler: answering([1: "MERGED"]))
        func prune(_ args: [String]) async -> (output: String, error: String, status: Int32) {
            await AutomationCLI.prune(args, store: store, state: TrackedState(), prefs: prefs, github: GitHubAccess(transport: fake, access: { _ in "t" }), log: nil, now: t0)
        }
        XCTAssertEqual(SessionCleanup.readers([account], state: { var s = TrackedState(); s.prs["x"] = TrackedPR(id: "x", accountID: account.id, firstTrackedAt: t0); return s }(),
                                              github: GitHubAccess(transport: fake, access: { _ in "t" })).first?.owners, [], "an item without a repository is no owner")
        let dry = await prune(["--dry-run"])
        XCTAssertEqual(dry.status, 0)
        XCTAssertTrue(dry.output.hasPrefix("Would remove 1 links (merged or closed 14+ days ago):"), dry.output)
        XCTAssertTrue(dry.output.contains("Kept 1 PullPing couldn't look up"), dry.output)
        XCTAssertEqual(store.load().sessions.count, 2)
        let late = await prune(["--older-than", "30", "--json"])
        let object = try JSONSerialization.jsonObject(with: Data(late.output.utf8)) as! [String: Any]
        XCTAssertEqual((object["removed"] as! [Any]).count, 0, "merged 20 days ago is not 30")
        XCTAssertEqual(object["days"] as? Int, 30)
        let real = await prune([])
        XCTAssertTrue(real.output.hasPrefix("Removed 1 links"), real.output)
        XCTAssertEqual(store.load().sessions.map(\.sessionID), ["bbbbbbbb-2"])
        let bad = await prune(["--older-than", "-1"])
        XCTAssertEqual(bad.status, 2)
    }

    func testSettingValidation() {
        let prefs = Prefs.memory()
        func run(_ line: [String]) -> Int32 { AutomationCLI.run(line, store: AutomationStore(url: nil), env: [:], now: t0, prefs: prefs).status }
        XCTAssertEqual(AppSettings().sessionCleanupDays, 14)
        XCTAssertTrue(AppSettings().sessionCleanup)
        XCTAssertEqual(run(["settings", "set", "sessionCleanupDays", "5"]), 1, "only the Settings window's choices")
        XCTAssertEqual(run(["settings", "set", "sessionCleanupDays", "30"]), 0)
        XCTAssertEqual(run(["settings", "set", "sessionCleanup", "false"]), 0)
        let saved = prefs.data(DefaultsKey.settings).flatMap { try? JSONDecoder().decode(AppSettings.self, from: $0) }
        XCTAssertEqual(saved?.sessionCleanupDays, 30)
        XCTAssertEqual(saved?.sessionCleanup, false)
        XCTAssertEqual(run(["settings", "reset", "sessionCleanupDays"]), 0)
        XCTAssertTrue(Setting.byKey["sessionCleanupDays"] != nil && Setting.byKey["sessionCleanup"] != nil)
    }
}
