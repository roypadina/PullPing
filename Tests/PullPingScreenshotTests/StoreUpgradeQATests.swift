import XCTest
@testable import PullPing
@testable import PullPingCore

/// Upgrade from 0.14.1, the Store's side (scenario V-02).
@MainActor
final class StoreUpgradeQATests: StoreQACase {
    func test_V02_theFirstCheckAfterTheUpdateStartsNothingAndShowsNothingFromA014RulesFile() async throws {
        // The file 0.14.1 itself wrote (a fixture of the other test target), its folders and agents moved into the sandbox:
        // a Claude run would link a Claude session, and the next resume reads ~/.claude.
        let fixture = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("PullPingCoreTests/Fixtures/v0141-automations.json")
        let copy = sandbox.appendingPathComponent("automations.json")
        try FileManager.default.copyItem(at: fixture, to: copy)
        var old = AutomationStore(url: copy, repair: false).load()
        XCTAssertNil(old.heads, "HARNESS: 0.14.1 kept no heads")
        for i in old.automations.indices { (old.automations[i].workingDirectory, old.automations[i].agent) = (work.path, .codex) }
        for i in old.sessions.indices { (old.sessions[i].cwd, old.sessions[i].agent) = (work.path, .codex) }
        old.handler.agent = .codex
        old.repoFolders.roots = []
        XCTAssertEqual(old.automations.count, 9, "HARNESS: fixture rules")

        let store = makeStore()
        store.mutateAutomationFile { $0 = old }
        var notices: [String] = []
        store.limitSink = { title, _, _ in notices.append(title) }
        store.mutate { state in
            var asked = state.prs[Self.prID]!
            (asked.headOID, asked.headRef, asked.myReview, asked.roles, asked.isDraft, asked.state) = ("b2", nil, nil, [.reviewRequested], false, .open)
            (asked.muted, asked.hidden, asked.snoozedUntil) = (false, false, nil)
            var moved = TrackedPR(id: "PR_moved", accountID: asked.accountID, firstTrackedAt: asked.firstTrackedAt)
            (moved.repo, moved.number, moved.headOID, moved.title) = (asked.repo, 999, "d4", "Moved after my review")
            moved.myReview = MyReview(state: "COMMENTED", commitOID: "c3", submittedAt: Date(timeIntervalSinceNow: -86_400))
            state.prs = [asked.id: asked, moved.id: moved]
        }
        let nothing = PollReport(results: [:], events: [], startedAt: Date(), finishedAt: Date(), offline: false)

        await store.handle(nothing)
        let first = store.automationStore.load().heads ?? [:]
        store.mutateAutomationFile { file in for id in (file.heads ?? [:]).keys { file.heads?[id]?.since = Date(timeIntervalSinceNow: -1860) } }
        await store.handle(nothing)
        try? await Task.sleep(for: .milliseconds(200))  // a run would start from a task of its own

        let file = store.automationStore.load()
        evidence("given-rules.txt", old.automations.map { "\($0.name): \($0.mode.rawValue)" }.joined(separator: "\n"))
        evidence("then-after-two-checks.txt", "plans=\(captured.plans.count) queued=\(file.queuedRuns.count) heads="
            + (file.heads ?? [:]).sorted { $0.key < $1.key }.map { "\($0.key):\($0.value.oid):done=\($0.value.done)" }.joined(separator: ",")
            + " notices=\(notices) failures=\(failures)")
        XCTAssertEqual(Set(first.keys), [Self.prID, "PR_moved"], "HARNESS: both pull requests are seen")
        XCTAssertTrue(captured.plans.isEmpty, "a run started")
        XCTAssertEqual([file.queuedRuns.count, file.waitingRuns.count, file.stackRuns.count, file.deliveries.count], [0, 0, 0, 0])
        XCTAssertEqual(file.runs.count, old.runs.count)
        XCTAssertEqual(notices, [])
        XCTAssertEqual(captured.shown, [])
        XCTAssertEqual(failures, [])
        XCTAssertTrue((file.heads ?? [:]).values.allSatisfy(\.done), "every head done")
        XCTAssertEqual(file.automations.map(\.id), old.automations.map(\.id))

        // The same setup does start: one commit that is not a baseline, 31 minutes old.
        store.mutateAutomationFile { $0.heads?[Self.prID] = SeenHead(oid: "b2", since: Date(timeIntervalSinceNow: -1860), done: false) }
        let plans = await capture(store) { Task { await store.handle(nothing) } }
        evidence("when-not-done-head.txt", "heads[\(Self.prID)] done=false, 31 minutes old: \(plans.map(describe))")
        XCTAssertEqual(plans.count, 1, "HARNESS: these rules cannot start at all")
        assertNoFailures()
    }
}
