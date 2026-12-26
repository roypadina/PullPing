import XCTest
@testable import PullPingCore

/// QA area A: when an automatic run starts, waits or is skipped (dismissed reviews, missed commits, several holds at once).
final class AutomationsQATests: QACase {
    let account = Account(id: UUID(), login: me)
    var first = Automation(name: "First review", kinds: [.reviewRequested, .readyForReview], workingDirectory: "/tmp", createdAt: t0)
    var after = Automation(name: "After my review", kinds: [.newCommits, .reviewRequested, .comment], workingDirectory: "/tmp", createdAt: t0)
    var approved = Automation(name: "After my approval", kinds: [.newCommits], workingDirectory: "/tmp", createdAt: t0)

    override func setUp() {
        super.setUp()
        (first.mode, first.myReview, first.scope) = (.auto, .notReviewed, .others)
        (after.mode, after.myReview, after.sessionID) = (.auto, .notApproved, Automation.linkedSession)
        (approved.mode, approved.myReview, approved.sessionID) = (.auto, .approved, Automation.linkedSession)
    }

    func minutes(_ n: Double) -> Date { t0.addingTimeInterval(n * 60) }

    func pr(_ head: String, id: String = "PR_1", number: Int = 12, repo: String = "octo-org/widgets", roles: Set<Role> = [.reviewRequested],
            _ change: (inout TrackedPR) -> Void = { _ in }) -> TrackedPR {
        var pr = TrackedPR(id: id, accountID: account.id, firstTrackedAt: t0)
        (pr.repo, pr.number, pr.authorLogin, pr.headOID, pr.roles) = (repo, number, "alice", head, roles)
        change(&pr)
        return pr
    }

    func byID(_ prs: [TrackedPR]) -> [String: TrackedPR] { Dictionary(uniqueKeysWithValues: prs.map { ($0.id, $0) }) }

    func event(_ kind: EventKind, _ id: String = "PR_1", at: Date, _ name: String = "e") -> PREvent {
        PREvent(id: "\(name):\(id):\(kind.rawValue)", prID: id, kind: kind, actor: "alice", at: at, summary: "", url: nil, isOwn: false)
    }

    func record(_ rule: Automation, _ id: String = "PR_1", at: Date, head: String = "a1", eventID: String = "old") -> RunRecord {
        RunRecord(automationID: rule.id, prID: id, eventID: eventID, at: at, ok: true, detail: "", head: head)
    }

    func names(_ matches: [AutomationMatcher.Match], _ rules: [Automation]) -> String {
        matches.map { m in "\(rules.first { $0.id == m.automation.id }?.name ?? "?") on \(m.pr.id)" }.joined(separator: ", ")
    }

    // MARK: A-01, A-02

    /// The push that dismissed my approval, then a look 31 minutes later with what the first one queued and ran.
    private func dismissed(linked: Bool) {
        let rules = [first, after, approved]
        let pr = pr("b2", roles: [.reviewer]) { $0.myReview = MyReview(state: "DISMISSED", commitOID: "a1", submittedAt: minutes(5)) }
        let sessions = linked ? [SessionLink(pr: pr.ref, agent: .codex, sessionID: "thread-1", cwd: "/tmp", setAt: t0, source: "qa", by: "")] : []
        var runs = [record(first, at: t0)]
        func check(_ events: [PREvent], at now: Date, queue: [QueuedRun]) -> (auto: [AutomationMatcher.Match], queued: [QueuedRun]) {
            let p = AutomationMatcher.plan(events: events, prs: byID([pr]), automations: rules, runs: runs, settingsEnabled: true, paused: false,
                                           accounts: [account], now: now, sessions: sessions, queue: queue)
            runs += p.auto.map { record($0.automation, at: now, head: "b2", eventID: $0.event.id) }
            return (p.auto, p.queued)
        }
        let one = check([event(.newCommits, at: minutes(60)), event(.reviewDismissed, at: minutes(60))], at: minutes(60), queue: [])
        let two = check([], at: minutes(91), queue: one.queued)

        evidence("given-state.txt", "first-review run at t0 (a1); my approval at t0+5m, DISMISSED by a push to b2; link: \(linked)")
        evidence("then-plans.txt", """
            t0+60m: runs [\(names(one.auto, rules))], first-review waits \(one.queued.filter { $0.firstReview != nil }.count)
            t0+91m: runs [\(names(two.auto, rules))], still queued \(two.queued.count)
            """)
        XCTAssertEqual(one.auto.map(\.automation.id), [approved.id], "one re-review run at once, the approved rule first")
        XCTAssertTrue(one.queued.allSatisfy { $0.firstReview == nil }, "no wait for a first review")
        XCTAssertTrue(two.auto.isEmpty && two.queued.isEmpty, "nothing later, and no first-review run")

        // A first review that started after the dismissed one is still running: the push waits for it.
        let again = minutes(50)
        let held = AutomationMatcher.plan(events: [event(.newCommits, at: minutes(60))], prs: byID([pr]), automations: rules,
                                          runs: [record(first, at: again)], settingsEnabled: true, paused: false, accounts: [account],
                                          now: minutes(60), sessions: sessions)
        XCTAssertTrue(held.auto.isEmpty, "a running first review holds the push")
        XCTAssertEqual(held.queued.map(\.firstReview), [again])
    }

    func test_A01_aPushAfterMyReviewWasDismissedGoesToTheReReviewRuleAtOnce() {
        dismissed(linked: true)
    }

    func test_A02_aPushAfterMyReviewWasDismissedStartsOneReReviewWithoutALink() {
        XCTAssertTrue(approved.startsNewWithoutLink, "HARNESS: the rule starts a new session without a link")
        dismissed(linked: false)
    }

    func test_A08_aPushThatDismissedMyApprovalStartsOneRunWhenAFirstReviewRuleListensToPushes() {
        var any = first
        any.kinds = [.reviewRequested, .newCommits]
        let pr = pr("b2", roles: [.reviewer]) { $0.myReview = MyReview(state: "DISMISSED", commitOID: "a1", submittedAt: minutes(5)) }
        func started(_ rules: [Automation]) -> [UUID] {
            AutomationMatcher.plan(events: [event(.newCommits, at: minutes(60))], prs: byID([pr]), automations: rules, runs: [], settingsEnabled: true,
                                   paused: false, accounts: [account], now: minutes(60)).auto.map(\.automation.id)
        }
        evidence("then-started.txt", "both rules: \(started([any, approved]).count); the approved rule alone: \(started([approved]).count)")
        XCTAssertEqual(started([any, approved]), [any.id], "as in 0.14.1: the rule that took it before, once")
        XCTAssertEqual(started([approved, any]), [any.id], "whatever the order")
        XCTAssertEqual(started([approved]), [approved.id])
    }

    func test_A09_aRequestThatArrivesDuringAPauseOnANewPullRequestIsCaughtUpOnce() {
        var heads: [String: SeenHead]? = ["PR_1": SeenHead(oid: "a1", since: t0, done: true)]
        let prs = byID([pr("a1"), pr("x1", id: "PR_2", number: 13)])
        func check(_ n: Double, paused: Bool, _ events: [PREvent] = []) -> [String] {
            CatchUp.missed(heads: &heads, prs: prs, automations: [first], runs: [], busy: [], events: events, accounts: [account], sessions: [],
                           now: minutes(n), paused: paused).map(\.event.prID)
        }
        XCTAssertEqual(check(1, paused: true, [event(.reviewRequested, "PR_2", at: minutes(1))]), [])
        XCTAssertEqual(check(60, paused: true), [], "nothing while paused")
        XCTAssertEqual(check(61, paused: false), ["PR_2"], "after the pause")
        XCTAssertEqual(check(120, paused: false), [], "once")
    }

    /// Catch-up over a known pull request that got a new commit at minute 1: how many runs each check queues.
    private func after(_ rules: [Automation], _ checks: [Double], runs: [RunRecord] = [], events: [PREvent] = [], roles: Set<Role> = [.reviewRequested]) -> [Int] {
        var heads: [String: SeenHead]? = ["PR_1": SeenHead(oid: "a1", since: t0, done: true)]
        return checks.map { n in
            CatchUp.missed(heads: &heads, prs: byID([pr("b2", roles: roles)]), automations: rules, runs: runs, busy: [], events: n == checks[0] ? events : [],
                           accounts: [account], sessions: [], now: minutes(n)).count
        }
    }

    func test_A10_aRuleForSomePeoplesEventsIsNeverCaughtUp() {
        var some = first
        some.actors = ["alice"]
        XCTAssertEqual(after([some], [1, 32, 90]), [0, 0, 0], "who pushed is not known, and the rule asks")
        XCTAssertEqual(after([first], [1, 32, 90]), [0, 1, 0], "the same rule for everyone")
    }

    func test_A11_myOwnPushIsNoMissedRun() {
        var push = event(.newCommits, at: minutes(1))
        push.isOwn = true
        XCTAssertEqual(after([first], [1, 32, 90], events: [push]), [0, 0, 0])
        XCTAssertEqual(after([first], [1, 32, 90]), [0, 1, 0], "a push nobody told about")
    }

    func test_A12_aPushRightAfterAFirstReviewStartedWaitsForThatReview() {
        let running = [record(first, at: minutes(0.5))]
        XCTAssertEqual(after([first], [1, 29, 32, 58, 60, 120], runs: running), [0, 0, 0, 0, 1, 0], "30 minutes for the review, then 30 for the push")
        XCTAssertEqual(after([first], [1, 29, 32]), [0, 0, 1], "without a run, 30 minutes after the push")
    }

    // MARK: A-03, A-04

    private func catchUp(_ heads: inout [String: SeenHead]?, _ prs: [TrackedPR], _ rules: [Automation], at now: Date,
                         events: [PREvent] = [], account: Account? = nil) -> [QueuedRun] {
        CatchUp.missed(heads: &heads, prs: byID(prs), automations: rules, runs: [], busy: [], events: events,
                       accounts: [account ?? self.account], sessions: [], now: now)
    }

    func test_A03_aPullRequestSeenFirstWithoutAnEventIsABaseline() {
        var heads: [String: SeenHead]? = ["PR_1": SeenHead(oid: "a1", since: t0, done: true)]
        let prs = [pr("b2"), pr("x1", id: "PR_2", number: 13), pr("y1", id: "PR_3", number: 14), pr("z1", id: "PR_4", number: 15)]
        let request = event(.reviewRequested, "PR_4", at: minutes(1))
        var missed = catchUp(&heads, prs, [first], at: minutes(1), events: [request]).map(\.event.prID)
        XCTAssertEqual(missed, [], "nothing at once")
        for n in [32.0, 90] { missed += catchUp(&heads, prs, [first], at: minutes(n)).map(\.event.prID) }

        evidence("given-state.txt", "heads {PR_1: a1 done}; first check: PR_1 now b2, PR_2 and PR_3 new without an event, PR_4 new with a review request")
        evidence("then-caught-up.txt", missed.joined(separator: " "))
        XCTAssertFalse(missed.contains("PR_2") || missed.contains("PR_3"), "no event of its own: a baseline")
        XCTAssertEqual(missed.filter { $0 == "PR_1" }.count, 1, "a new commit on a known one is caught up once")
        XCTAssertEqual(missed.filter { $0 == "PR_4" }.count, 1, "a new one with its own request is caught up once")
    }

    func test_A04_aCommitNoRuleCouldTakeWhenItsThirtyMinutesWereOverStartsNothingLater() throws {
        var off = first, elsewhere = first
        off.enabled = false
        elsewhere.repos = ["octo-org/other"]
        var disabled = account
        disabled.enabled = false
        let cases: [(String, Automation, Account, (inout TrackedPR) -> Void)] = [
            ("rule off", off, account, { _ in }),
            ("repository not in the rule", elsewhere, account, { _ in }),
            ("muted", first, account, { $0.muted = true }),
            ("hidden", first, account, { $0.hidden = true }),
            ("snoozed", first, account, { $0.snoozedUntil = t0.addingTimeInterval(86400) }),
            ("account disabled", first, disabled, { _ in }),
            ("draft", first, account, { $0.isDraft = true }),
        ]
        var lines: [String] = [], late: [String] = []
        for (what, rule, who, change) in cases {
            var heads: [String: SeenHead]? = ["PR_1": SeenHead(oid: "a1", since: t0, done: true)]
            let blocked = [pr("b2", change)], clear = [pr("b2")]
            XCTAssertEqual(catchUp(&heads, blocked, [rule], at: minutes(1), account: who).count, 0, what)
            XCTAssertEqual(catchUp(&heads, blocked, [rule], at: minutes(32), account: who).count, 0, "HARNESS: \(what): the obstacle holds it")
            var runs = catchUp(&heads, clear, [first], at: minutes(33)).count
            var file = AutomationFile()
            file.heads = heads
            heads = try JSONDecoder().decode(AutomationFile.self, from: JSONEncoder().encode(file)).heads
            runs += catchUp(&heads, clear, [first], at: minutes(93)).count
            lines.append("\(what): \(runs) run(s) after the obstacle was removed")
            if runs > 0 { late.append(what) }
        }
        evidence("given-cases.txt", "commit b2 seen at t0+1m; obstacle still there at t0+32m; removed, checks at t0+33m and t0+93m\n" + cases.map(\.0).joined(separator: ", "))
        evidence("then-runs.txt", lines.joined(separator: "\n"))
        XCTAssertEqual(late, [], "a commit that was over its 30 minutes is done")

        // Turned on before the 30 minutes are over: one run.
        var heads: [String: SeenHead]? = ["PR_1": SeenHead(oid: "a1", since: t0, done: true)]
        var counts = [catchUp(&heads, [pr("b2")], [off], at: minutes(1)).count]
        for n in [21.0, 32, 60] { counts.append(catchUp(&heads, [pr("b2")], [first], at: minutes(n)).count) }
        XCTAssertEqual(counts, [0, 0, 1, 0], "rule turned on 20 minutes after the commit")
    }

    // MARK: A-07

    func test_A07_aDelayedStackACooldownWaitAndAFirstReviewWaitSurviveARestart() throws {
        var delayed = Automation(name: "Delayed stack", kinds: [.newCommits], workingDirectory: "/tmp", createdAt: t0)
        (delayed.mode, delayed.delayMinutes, delayed.repos) = (.auto, 30, ["octo-org/stack"])
        var (firstRule, reReview) = (first, after)
        (firstRule.repos, reReview.repos) = (["!octo-org/stack"], ["!octo-org/stack"])
        let rules = [delayed, firstRule, reReview]
        func stacked(_ id: String, _ number: Int, _ head: String, _ base: String) -> TrackedPR {
            pr("b2", id: id, number: number, repo: "octo-org/stack", roles: [.reviewer]) { ($0.headRef, $0.baseRef, $0.defaultBranch) = (head, base, "main") }
        }
        let low = stacked("S_1", 1, "part-1", "main"), high = stacked("S_2", 2, "part-2", "part-1")
        let cooling = pr("b2", id: "PR_cool", number: 3, roles: [.reviewer]) { $0.myReview = MyReview(state: "COMMENTED", commitOID: "a1", submittedAt: t0) }
        var waiting = pr("b2", id: "PR_first", number: 4)
        var file = AutomationFile()
        file.runs = [record(reReview, "PR_cool", at: minutes(-2)), record(firstRule, "PR_first", at: minutes(-5))]
        var started: [(at: Double, rule: UUID, prs: [String])] = []
        var sizes: [String] = []
        for n in stride(from: 0.0, through: 90, by: 3) {
            if n >= 20 { waiting.myReview = MyReview(state: "COMMENTED", commitOID: "a1", submittedAt: minutes(20)) }
            let prs = byID([low, high, cooling, waiting]), now = minutes(n)
            file = try JSONDecoder().decode(AutomationFile.self, from: JSONEncoder().encode(file))  // a restart
            let events = n == 0 ? ["S_1", "S_2", "PR_cool", "PR_first"].map { event(.newCommits, $0, at: t0, "push") } : []
            let p = AutomationMatcher.plan(events: events, prs: prs, automations: rules, runs: file.runs, settingsEnabled: true, paused: false,
                                           accounts: [account], now: now, queue: file.queuedRuns, stacked: Set(Stacks.keys(prs).keys))
            file.queuedRuns = p.queued
            var go: [AutomationMatcher.Match] = []
            for m in p.auto {
                if prs[m.pr.id]?.repo == "octo-org/stack" {
                    file.stackRuns = Stacks.adding(WaitingRun(automationID: m.automation.id, event: m.event, sessionID: "", since: now), to: file.stackRuns)
                } else { go.append(m) }
            }
            let released = Stacks.release(held: file.stackRuns, prs: prs, automations: rules, runs: file.runs, settingsEnabled: true, paused: false,
                                          accounts: [account], now: now, sessions: [], count: 3)
            XCTAssertTrue(released.dropped.isEmpty && p.skipped.isEmpty, "nothing dropped at \(n): \(released.dropped.map(\.1)) \(p.skipped.map(\.1))")
            file.stackRuns = released.keep
            for m in go + released.start {
                let all = [m] + m.also
                started.append((n, m.automation.id, all.map(\.pr.id).sorted()))
                file.runs += all.map { record($0.automation, $0.pr.id, at: now, head: "b2", eventID: $0.event.id) }
            }
            sizes.append("t+\(Int(n))m queued=\(file.queuedRuns.count) held=\(file.stackRuns.count) runs=\(started.count)")
        }
        evidence("given-state.txt", "30-minute delayed rule on a stack of two; re-review inside the 10-minute cooldown; push waiting for a first review posted at t0+20m")
        evidence("then-runs.txt", started.map { s in "t+\(Int(s.at))m \(rules.first { $0.id == s.rule }!.name): \(s.prs.joined(separator: " + "))" }.joined(separator: "\n"))
        evidence("then-queue.txt", sizes.joined(separator: "\n"))

        XCTAssertEqual(started.count, 3)
        for (prs, rule, earliest) in [(["S_1", "S_2"], delayed, 30.0), (["PR_cool"], reReview, 8), (["PR_first"], reReview, 20)] {
            let mine = started.filter { $0.prs == prs }
            XCTAssertEqual(mine.map(\.rule), [rule.id], "\(prs)")
            XCTAssertGreaterThanOrEqual(mine.first?.at ?? -1, earliest, "\(prs)")
        }
        XCTAssertTrue(file.queuedRuns.isEmpty && file.stackRuns.isEmpty, "nothing left")
    }
}
