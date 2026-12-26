import XCTest
@testable import PullPing
@testable import PullPingCore

/// QA area A in the Store: what arrives while Run Automations is off or PullPing is paused. Checks carry no events, so no panel opens.
final class StoreCatchUpQATests: StoreQACase {
    /// A Store with one automatic rule, one tracked pull request at head a1 and the baseline check done.
    private func baseline() async -> Store {
        var a = rule("Review")
        a.maxRunsPerPR = 10
        let store = makeStore { $0.automations = [a] }
        store.mutate { state in
            state.prs = state.prs.filter { $0.key == Self.prID }
            guard var p = state.prs[Self.prID] else { return }
            (p.headOID, p.myReview, p.roles, p.isDraft, p.state, p.muted, p.hidden, p.snoozedUntil) = ("a1", nil, [.reviewRequested], false, .open, false, false, nil)
            state.prs[Self.prID] = p
        }
        await check(store)
        XCTAssertEqual(store.automationStore.load().heads?[Self.prID]?.done, true, "HARNESS: no baseline")
        return store
    }

    /// One check, and time for a run it started to reach the launcher.
    private func check(_ store: Store) async {
        await store.handle(PollReport(results: [:], events: [], startedAt: Date(), finishedAt: Date(), offline: false))
        try? await Task.sleep(for: .milliseconds(300))
    }

    private func push(_ store: Store, _ head: String) { store.mutate { $0.prs[Self.prID]?.headOID = head } }

    /// 31 minutes pass for the catch-up, then a check.
    private func later(_ store: Store) async {
        store.mutateAutomationFile { $0.heads?[Self.prID]?.since = Date(timeIntervalSinceNow: -1860) }
        await check(store)
    }

    /// The new commit arrives while `stop` holds, is looked at twice, then `go` and twice more. Returns the plans before and after `go`.
    private func offAndOn(_ store: Store, _ stop: () -> Void, _ go: () -> Void) async -> (stopped: Int, after: Int) {
        stop()
        push(store, "b2")
        await check(store)
        await later(store)
        let stopped = captured.plans.count
        go()
        await check(store)
        await later(store)
        await check(store)
        return (stopped, captured.plans.count - stopped)
    }

    func test_A05_turningRunAutomationsBackOnStartsNoBacklog() async {
        let store = await baseline()
        let plans = await offAndOn(store, { store.mutateAutomationFile { $0.enabled = false } }, { store.mutateAutomationFile { $0.enabled = true } })
        evidence("given-rule.txt", "one automatic review rule, baseline at a1; Run Automations off, head b2, on again")
        evidence("then-plans.txt", "while off: \(plans.stopped), after on: \(plans.after)")
        XCTAssertEqual(plans.stopped, 0, "nothing starts while off")
        XCTAssertEqual(plans.after, 0, "a commit from the off time starts nothing")

        // A commit that arrives after it is on again is caught up. Any run above is moved out of the cooldown.
        store.mutateAutomationFile { file in for i in file.runs.indices { file.runs[i].at = Date(timeIntervalSinceNow: -3600) } }
        let before = captured.plans.count
        push(store, "c3")
        await check(store)
        await later(store)
        await check(store)
        evidence("then-new-commit.txt", "c3 after on again: \(captured.plans.count - before) plan(s)")
        XCTAssertEqual(captured.plans.count - before, 1)
        assertNoFailures()
    }

    func test_A06_whatArrivesWhilePausedIsCaughtUpAfterThePause() async {
        let store = await baseline()
        let plans = await offAndOn(store, { store.pause(until: Date(timeIntervalSinceNow: 3600)) }, { store.pause(until: nil) })
        evidence("given-rule.txt", "one automatic review rule, baseline at a1; paused for an hour, head b2, pause ended")
        evidence("then-plans.txt", "while paused: \(plans.stopped), after the pause: \(plans.after)")
        XCTAssertEqual(plans.stopped, 0, "nothing starts while paused")
        XCTAssertEqual(plans.after, 1, "caught up once after the pause")
        assertNoFailures()
    }
}
