import XCTest
@testable import PullPing
@testable import PullPingCore

/// Runs for a linked session, with a live folder in the sandbox and this test process as the "agent" that holds the session.
@MainActor
final class StoreDeliveryTests: StoreQACase {
    var live: URL { sandbox.appendingPathComponent("live") }
    var notices: [(title: String, text: String, actions: [PanelAction])] = []

    func linkedStore(_ configure: (inout AutomationFile) -> Void = { _ in }) -> (Store, Automation) {
        let r = rule("Re-review", target: "terminal", linked: true)
        let store = makeStore { $0.automations = [r]; configure(&$0) }
        store.mutateAutomationFile { $0.setLink(self.link(store)) }
        store.limitSink = { [weak self] in self?.notices.append(($0, $1, $2)) }
        return (store, r)
    }

    @discardableResult
    func open(connected: Bool, asking: Bool = false, conversation: String = "thread-1") throws -> LiveAgent {
        let me = try XCTUnwrap(LiveProcess(getpid()))
        let agent = LiveAgent(agent: "codex", pid: me.pid, started: me.started, conversation: conversation, name: "review of 12", cwd: work.path, asking: asking, updatedAt: Date())
        try Live.register(agent, in: live)
        if connected { try Live.write(Live.encoder.encode(me), to: Live.lock(me.pid, in: live)) }
        return agent
    }

    func event(_ id: String) -> PREvent {
        PREvent(id: id, prID: Self.prID, kind: .reviewRequested, actor: "alice", at: Date(), summary: "", url: nil, isOwn: false)
    }

    func settle(_ store: Store, looks: Int = 1) async {
        for _ in 0..<looks {
            store.followDeliveries()
            for _ in 0..<250 where store.following { try? await Task.sleep(for: .milliseconds(10)) }
        }
    }

    func start(_ store: Store, _ r: Automation, _ id: String) async {
        store.startAutomatic([AutomationMatcher.Match(automation: r, pr: pr(store), event: event(id))])
        for _ in 0..<250 where store.following { try? await Task.sleep(for: .milliseconds(10)) }
    }

    func lines(_ store: Store) async -> [String] {
        store.activityLog.flush()
        try? await Task.sleep(for: .milliseconds(50))
        return store.activity.compactMap(\.error)
    }

    func inbox() -> [LiveEvent] { Live.inbox(of: getpid(), in: live) }

    /// H8: the app quits and starts again. A second Store gets the first one's automations file, encoded and decoded as on disk; the live folder stays.
    func restart(_ old: Store) throws -> Store {
        let data = try AutomationStore.encoder.encode(old.automationStore.load())
        old.mutateAutomationFile { $0.enabled = false }  // the old process looks no more
        let saved = try StateStore.decoder.decode(AutomationFile.self, from: data)
        let store = makeStore { $0 = saved }
        store.limitSink = { [weak self] in self?.notices.append(($0, $1, $2)) }
        return store
    }

    func states(_ store: Store) -> String {
        store.automationStore.load().deliveries.map { "\($0.eventID) \($0.state) takenOver=\($0.tookOverAt != nil)" }.joined(separator: "; ")
    }

    func test_N09_aRestartWithAnEventOnItsWayDeliversItOnce() async throws {
        // A resume was launched.
        let (first, r) = linkedStore()
        await start(first, r, "rr1")
        await settle(first)
        XCTAssertEqual(captured.plans.count, 1, "HARNESS: the resume started")
        guard case .launched = first.automationStore.load().deliveries.first?.state else { return XCTFail("HARNESS: not launched: \(states(first))") }
        evidence("given-launched.txt", states(first))
        let second = try restart(first)
        await settle(second, looks: 8)
        XCTAssertEqual(captured.plans.count, 1, "no second resume")
        try open(connected: false)  // the resumed session registers
        await settle(second)
        XCTAssertTrue(second.automationStore.load().deliveries.isEmpty, states(second))
        XCTAssertTrue(inbox().isEmpty, "the resume's prompt carried it")

        // Pushed into a connected session.
        _ = try restart(second)
        try FileManager.default.removeItem(at: live)
        let (third, r2) = linkedStore()
        try open(connected: true)
        await start(third, r2, "rr2")
        XCTAssertEqual(inbox().count, 1, "HARNESS: pushed")
        evidence("given-pushed.txt", states(third))
        let fourth = try restart(third)
        await settle(fourth, looks: 8)
        XCTAssertEqual(inbox().count, 1)
        XCTAssertEqual(captured.plans.count, 1, "no resume for a pushed event")
        evidence("then-pushed.txt", "inbox \(inbox().map(\.id)); \(states(fourth))")

        // Still waiting: the second Store does deliver, once.
        _ = try restart(fourth)
        try FileManager.default.removeItem(at: live)
        let (fifth, r3) = linkedStore()
        await start(fifth, r3, "rr3")
        XCTAssertEqual(captured.plans.count, 1, "HARNESS: nothing resumed before the restart")
        evidence("given-waiting.txt", states(fifth))
        let sixth = try restart(fifth)
        await settle(sixth, looks: 8)
        XCTAssertEqual(captured.plans.count, 2, "resumed once after the restart")
        XCTAssertTrue(captured.plans.last?.script.contains("resume 'thread-1'") ?? false)
        evidence("then-waiting.txt", "plans \(captured.plans.count); \(states(sixth))")
        assertNoFailures()
    }

    func test_N12_withoutGhostexAClosedSessionResumesInTerminalAndAnOpenOneWaits() async throws {
        func terminalOnly() -> (Store, Automation) {
            let (store, rule) = linkedStore {
                $0.targets = [Self.target("terminal", .terminal)]
                $0.automations[0].focus = .show  // so a window call would happen if there were one to make
            }
            store.installed = { $0 != .ghostex }
            var r = rule
            r.focus = .show
            return (store, r)
        }
        // Closed.
        let (closed, r) = terminalOnly()
        await start(closed, r, "rr1")
        await settle(closed, looks: 3)
        XCTAssertEqual(captured.plans.count, 1)
        let plan = try XCTUnwrap(captured.plans.first)
        XCTAssertTrue(plan.launchLine.contains("Terminal"), plan.launchLine)
        XCTAssertFalse((plan.launchLine + plan.script).lowercased().contains("ghostex"), plan.launchLine + "\n" + plan.script)
        evidence("then-closed.txt", plan.launchLine + "\n\n" + plan.script)

        // Open, without a live connection, in another terminal: no registration, only a process that was started for it.
        closed.mutateAutomationFile { $0.enabled = false }
        notices = []
        let (store, r2) = terminalOnly()
        let session = Process()
        (session.executableURL, session.arguments, session.environment) = (URL(fileURLWithPath: "/bin/sh"), ["-c", "sleep 30; :", "codex", "resume", "thread-1"], [:])
        try session.run()
        defer { session.terminate() }
        await start(store, r2, "rr2")
        await settle(store, looks: 8)
        XCTAssertEqual(captured.plans.count, 1, "nothing is resumed")
        XCTAssertEqual(store.automationStore.load().deliveries.map(\.eventID), ["rr2"], "the event waits")
        XCTAssertEqual(notices.count, 1)
        XCTAssertEqual(notices.first?.actions.map(\.title), ["Retry", "Copy Resume Command", "Handle with Another Session"])
        XCTAssertEqual(captured.shown, [])
        evidence("then-open.txt", "\(states(store))\n\(notices.first?.text ?? "-")\n\(notices.first?.actions.map(\.title) ?? [])")

        // The plugin itself needs no Ghostex.
        let plugin = URL(fileURLWithPath: #filePath).deletingLastPathComponent().appendingPathComponent("../../plugin").standardizedFileURL
        let files = (FileManager.default.enumerator(at: plugin, includingPropertiesForKeys: nil)?.allObjects as? [URL] ?? []).filter { !$0.hasDirectoryPath }
        XCTAssertFalse(files.isEmpty, "HARNESS: no plugin files")
        for file in files {
            let text = String(decoding: (try? Data(contentsOf: file)) ?? Data(), as: UTF8.self)
            XCTAssertFalse(text.lowercased().contains("ghostex"), file.lastPathComponent)
        }
        assertNoFailures()
    }

    func testAConnectedSessionGetsTheEventAndNothingStarts() async throws {
        let (store, r) = linkedStore()
        let agent = try open(connected: true)
        await start(store, r, "rr1")
        await settle(store)
        let pushed = inbox()
        XCTAssertEqual(pushed.count, 1, "once")
        let one = try XCTUnwrap(pushed.first)
        XCTAssertTrue(one.line.hasPrefix("PullPing (Re-review): "), one.line)
        XCTAssertTrue(one.line.contains("pullping live show \(one.id)"))
        XCTAssertTrue(one.prompt.contains(pr(store).url.absoluteString))
        _ = Live.take(one, by: "listener", for: agent, now: Date(), in: live)
        await settle(store)
        try Live.markRead(one.id, in: live)
        await settle(store)
        XCTAssertTrue(store.automationStore.load().deliveries.isEmpty)
        XCTAssertEqual(captured.plans.count, 0)
        XCTAssertEqual(store.automationStore.load().runs.filter(\.ok).count, 1)
        let log = await lines(store)
        XCTAssertEqual(log.filter { $0.contains("its session") }, ["sent to its session", "read by its session"])
        XCTAssertEqual(notices.count, 0)
        assertNoFailures()
    }

    func testAQuestionShowsANoticeAtOnce() async throws {
        let (store, r) = linkedStore()
        let agent = try open(connected: true, asking: true)
        await start(store, r, "rr1")
        _ = Live.take(try XCTUnwrap(inbox().first), by: "listener", for: agent, now: Date(), in: live)
        await settle(store, looks: 2)
        XCTAssertEqual(notices.count, 1)
        XCTAssertTrue(notices[0].text.contains("has a question open for you"), notices[0].text)
    }

    func testAnOpenSessionWithoutAConnectionIsNeverResumed() async throws {
        let (store, r) = linkedStore()
        try open(connected: false)
        await start(store, r, "rr1")
        await settle(store, looks: 8)
        XCTAssertEqual(captured.plans.count, 0)
        XCTAssertEqual(notices.count, 1)
        XCTAssertTrue(notices[0].title.contains("#12") || notices[0].title.contains("#"), notices[0].title)
        XCTAssertTrue(notices[0].text.contains("id thread-1") && notices[0].text.contains("no live connection") && notices[0].text.contains("process \(getpid())"), notices[0].text)
        XCTAssertEqual(notices[0].actions.map(\.title), ["Retry", "Copy Resume Command", "Handle with Another Session"], "Terminal can't show a window")
        // The listener comes back: the same event, not another one.
        try open(connected: true)
        await settle(store)
        XCTAssertEqual(inbox().count, 1)
        // It closes instead: taken back, then resumed after the second look.
        unlink(Live.registry(getpid(), in: live).path)
        await settle(store, looks: 4)
        XCTAssertTrue(inbox().isEmpty)
        XCTAssertEqual(captured.plans.count, 1)
        XCTAssertEqual(captured.plans.first?.cwd, work.path)
        assertNoFailures()
    }

    func testTwoEventsStartOneResumeAndTheSecondIsPushedWhenItIsUp() async throws {
        let (store, r) = linkedStore()
        await start(store, r, "rr1")
        store.mutateAutomationFile { $0.runs = [] }  // no cooldown here: only the router is under test
        await start(store, r, "rr2")
        await settle(store, looks: 3)
        XCTAssertEqual(captured.plans.count, 1)
        XCTAssertTrue(captured.plans[0].script.contains("resume 'thread-1'"))
        try open(connected: true)
        await settle(store, looks: 2)
        XCTAssertEqual(captured.plans.count, 1)
        XCTAssertEqual(inbox().count, 1)
        XCTAssertEqual(store.automationStore.load().deliveries.map(\.eventID), ["rr2"])
    }

    func testAFailedResumeSaysWhyAndRetryStartsOneMore() async throws {
        let (store, r) = linkedStore()
        let log = captured
        store.launcher = { plan in log.plans.append(plan); return (log.plans.count == 1 ? "no such app" : nil, "") }
        await start(store, r, "rr1")
        await settle(store, looks: 6)
        XCTAssertEqual(captured.plans.count, 1, "no second try by itself")
        XCTAssertEqual(store.automationStore.load().runs.map(\.ok), [false], "a failed start of the rule")
        XCTAssertEqual(notices.count, 1)
        XCTAssertTrue(notices[0].text.contains("the terminal command failed: no such app"), notices[0].text)
        XCTAssertEqual(notices[0].actions.map(\.title), ["Retry", "Resume Session", "Copy Resume Command", "Handle with Another Session"])
        notices[0].actions[0].run()
        for _ in 0..<100 where captured.plans.count < 2 { await settle(store); try? await Task.sleep(for: .milliseconds(20)) }
        XCTAssertEqual(captured.plans.count, 2)
        XCTAssertEqual(captured.plans[1].promptText, captured.plans[0].promptText)
    }

    /// Two events for one session that is open without a connection, both waiting, the notice showing.
    private func twoPending() async throws -> Store {
        let (store, r) = linkedStore()
        try open(connected: false)
        await start(store, r, "rr1")
        store.mutateAutomationFile { $0.runs = [] }  // no cooldown here
        await start(store, r, "rr2")
        await settle(store, looks: 8)
        XCTAssertEqual(store.automationStore.load().deliveries.map(\.eventID), ["rr1", "rr2"], "HARNESS: two pending")
        XCTAssertFalse(notices.isEmpty, "HARNESS: no notice")
        return store
    }

    func test_N10_handleWithAnotherSessionNeverLetsTheOldSessionRunASecondEventBesideTheNewOne() async throws {
        // Without the press both events go to the old session.
        let untouched = try await twoPending()
        try open(connected: true)
        await settle(untouched, looks: 2)
        XCTAssertEqual(inbox().count, 2, "HARNESS: both reach the old session")
        _ = try restart(untouched)
        try FileManager.default.removeItem(at: live)
        notices = []

        let store = try await twoPending()
        evidence("given-pending.txt", states(store))
        try XCTUnwrap(notices.last?.actions.last).run()
        for _ in 0..<100 where captured.plans.isEmpty { try? await Task.sleep(for: .milliseconds(20)) }
        let plan = try XCTUnwrap(captured.plans.first)
        XCTAssertFalse(plan.script.contains("resume 'thread-1'"), "a new session")
        XCTAssertTrue(plan.promptText.contains("thread-1") && plan.promptText.contains("no live connection") && plan.promptText.contains("pullping live retry"), plan.promptText)
        XCTAssertFalse(plan.promptText.contains("{lost_"))
        XCTAssertTrue(plan.promptText.contains("PullPing automation \"Re-review\""), "the rule's own prompt")
        evidence("when-take-over-prompt.txt", plan.promptText)

        // The old session gets its connection back: neither event goes to it.
        try open(connected: true)
        await settle(store, looks: 4)
        XCTAssertTrue(inbox().isEmpty, "the old session: \(inbox().map(\.id))")
        XCTAssertEqual(store.automationStore.load().link(for: pr(store).ref)?.sessionID, "thread-1")
        evidence("then-before-link.txt", states(store))

        // The new session links itself.
        let child = Process()
        (child.executableURL, child.arguments, child.environment) = (URL(fileURLWithPath: "/bin/sleep"), ["60"], [:])
        try child.run()
        defer { child.terminate() }
        let process = try XCTUnwrap(LiveProcess(child.processIdentifier))
        try Live.register(LiveAgent(agent: "codex", pid: process.pid, started: process.started, conversation: "thread-2", cwd: work.path, updatedAt: Date()), in: live)
        try Live.write(Live.encoder.encode(process), to: Live.lock(process.pid, in: live))
        store.mutateAutomationFile { $0.setLink(self.link(store, session: "thread-2")) }
        await settle(store, looks: 4)
        XCTAssertEqual(Live.inbox(of: process.pid, in: live).map(\.conversation), ["thread-2"], "once, into the new conversation")
        XCTAssertTrue(inbox().isEmpty)
        XCTAssertEqual(store.automationStore.load().deliveries.count, 1, states(store))
        XCTAssertEqual(captured.plans.count, 1)
        evidence("then-after-link.txt", "new inbox \(Live.inbox(of: process.pid, in: live).map(\.id)); \(states(store))")
    }

    func test_N14_aWaitingEventHoldsDuringAPauseAndGoesWhenItsPullRequestIsMuted() async throws {
        let (store, r) = linkedStore()
        try open(connected: false)
        await start(store, r, "rr1")
        XCTAssertEqual(store.automationStore.load().deliveries.count, 1, "HARNESS: one waits")
        try FileManager.default.removeItem(at: live)  // its session closes
        store.settings.pausedUntil = Date(timeIntervalSinceNow: 3600)
        await settle(store, looks: 4)
        XCTAssertTrue(captured.plans.isEmpty, "nothing opens while paused")
        XCTAssertEqual(store.automationStore.load().deliveries.count, 1, "and it is kept")

        store.settings.pausedUntil = nil
        store.setMuted([Self.prID], true)
        for _ in 0..<100 where store.tracked.prs[Self.prID]?.muted != true { try? await Task.sleep(for: .milliseconds(10)) }
        XCTAssertEqual(store.tracked.prs[Self.prID]?.muted, true, "HARNESS: muted")
        await settle(store, looks: 4)
        XCTAssertTrue(captured.plans.isEmpty && store.automationStore.load().deliveries.isEmpty, "muted: dropped")
        let said = await lines(store)
        XCTAssertTrue(said.contains { $0.contains("it is muted") }, "\(said)")
    }

    func testATakeOverThatDoesNotStartGivesTheEventBack() async throws {
        let (store, r) = linkedStore()
        try open(connected: false)
        await start(store, r, "rr1")
        await settle(store, looks: 8)
        let log = captured
        store.launcher = { plan in log.plans.append(plan); return ("no such app", "") }
        store.failureSink = { _, _ in }
        try XCTUnwrap(notices.first?.actions.last).run()
        for _ in 0..<100 where captured.plans.isEmpty || store.following { try? await Task.sleep(for: .milliseconds(20)) }
        await settle(store, looks: 3)
        XCTAssertNil(store.automationStore.load().deliveries.first?.tookOverAt)
        XCTAssertEqual(inbox().count, 1, "it waits for the old session again")
    }

    /// The new session's `live retry`: a session that was told and never reads (a usage limit) is not "delivered".
    func testRetryBelievesOnlyAReader() async throws {
        let (store, r) = linkedStore()
        let agent = try open(connected: true)
        await start(store, r, "rr1")
        let told = try XCTUnwrap(inbox().first)
        _ = Live.take(told, by: "listener", for: agent, now: Date(), in: live)
        store.mutateAutomationFile { $0.deliveries[0].tookOverAt = Date() }
        let desk = DeliveryDesk(store: store.automationStore, env: store.liveEnvironment), waiting = store.automationStore.load().deliveries[0]
        let answer = await desk.reach(waiting, retry: true, confirm: true, runsDir: work, home: work.path, installed: { _ in true }, readLimit: 1) { _ in "no launch expected" }
        guard case .unreachable = answer else { return XCTFail("\(answer)") }
        XCTAssertTrue(desk.takeOver(waiting, since: Date()))
        let late = try LiveCLI.run(["show", told.id, "--any"], store: store.automationStore, env: store.liveEnvironment, now: Date())
        XCTAssertTrue(late.output.contains("another session handles this event now"), late.output)
        XCTAssertNotNil(store.automationStore.load().deliveries.first?.tookOverAt)
    }

    func testAHeadsUpGoesToTheConnectedSessionOnly() async throws {
        let (store, r) = linkedStore()
        let match = AutomationMatcher.Match(automation: r, pr: pr(store), event: event("push"))
        store.sendHeadsUps([match], agents: [try open(connected: false)])
        XCTAssertTrue(inbox().isEmpty)
        store.sendHeadsUps([match], agents: [try open(connected: true)])
        XCTAssertEqual(inbox().map(\.prompt), [""])
        XCTAssertTrue(inbox()[0].line.contains("while your first review is not posted yet"))
        let log = await lines(store)
        XCTAssertEqual(log.count, 2)
    }

    func testALinkTakesItsSessionsName() async throws {
        let (store, _) = linkedStore()
        try open(connected: true)
        store.lookAtSessions()
        for _ in 0..<100 where store.automationFile.sessions.first?.name == nil { try? await Task.sleep(for: .milliseconds(10)) }
        XCTAssertEqual(store.automationStore.load().sessions.first?.name, "review of 12")
    }

    func testARuleTurnedOffDeliversNothingMore() async throws {
        let (store, r) = linkedStore()
        await start(store, r, "rr1")
        store.mutateAutomationFile { $0.automations[0].enabled = false }
        await settle(store, looks: 3)
        XCTAssertEqual(captured.plans.count, 0)
        XCTAssertTrue(store.automationStore.load().deliveries.isEmpty)
    }
}
