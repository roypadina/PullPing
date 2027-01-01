import AppKit
import PullPingCore
import SwiftUI
import XCTest
@testable import PullPing

@MainActor
final class PopupHistoryTests: XCTestCase {
    private let item = "PR_12"
    private let other = "PR_23"

    private func makeStore() -> Store {
        let login = Account(login: "octocat")
        let state = StateStore(url: nil)
        let panel = NotificationPanels()
        panel.present = { _ in }
        var settings = AppSettings()
        settings.playSound = false
        settings.reminderMinutes = -1
        state.update { state in
            for (id, number) in [(item, 12), (other, 23)] {
                var pr = TrackedPR(id: id, accountID: login.id, firstTrackedAt: Date())
                pr.repo = "octo-org/widgets"
                pr.number = number
                pr.title = number == 12 ? "Preserve the widget cache" : "Simplify the widget build"
                pr.url = URL(string: "https://github.com/\(pr.repo)/pull/\(pr.number)")!
                pr.roles = [.reviewRequested, .author]
                state.prs[id] = pr
            }
        }
        let store = Store(state: state, accounts: [login], settings: settings, persist: false, panels: panel)
        store.openURL = { _ in }
        store.failureSink = { _, _ in }
        return store
    }

    @discardableResult
    private func news(_ store: Store, item: String? = nil, id: String = "review", kind: EventKind = .reviewRequested,
                      show: Bool = true) -> PREvent {
        let prID = item ?? self.item
        let event = PREvent(id: id, prID: prID, kind: kind, actor: "fixture-actor", at: Date(), summary: "fixture-body",
                            url: URL(string: "https://example.invalid/fixture-link"), isOwn: false)
        store.mutate { $0.prs[prID]?.events.append(event) }
        if show { store.show([event]) }
        return event
    }

    private func entry(_ store: Store, _ id: UUID) throws -> NoticeEntry {
        try XCTUnwrap(store.history.file.loadNow().entries.first { $0.id == id })
    }

    private func visible(_ store: Store, _ pr: String? = nil) throws -> UUID {
        try XCTUnwrap(store.panels.model(showing: pr ?? item)?.notice)
    }

    private func assert(_ entry: NoticeEntry, _ expected: [String], file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertEqual(entry.steps.map { [$0.what.rawValue, $0.who.rawValue, $0.code].compactMap { $0 }.joined(separator: "/") },
                       expected, file: file, line: line)
    }

    func testItemGesturesFromLonePopupAndGroupRow() throws {
        let cases: [(String, String, (Store, String) -> Void)] = [
            ("open", "acted/you/opened", { $0.open($1) }),
            ("close", "closed/you", { $0.panels.dismiss(prID: $1, reason: $0.history.gesture(.closed)) }),
            ("dismiss", "dismissed/you", { $0.setDismissed([$1], true) }),
            ("snooze", "acted/you/snoozedItem", { $0.snooze([$1], .hour1) }),
            ("until change", "dismissed/you/untilChange", { $0.snoozePopup($1, nil, events: []) }),
            ("mute", "acted/you/muted", { $0.setMuted([$1], true) }),
            ("mute repository", "acted/you/mutedRepo", { store, _ in store.setReposMuted(["octo-org/widgets"], true) }),
            ("reminder", "acted/you/reminder", { $0.setReminder([$1], Date().addingTimeInterval(60)) }),
            ("stop tracking", "acted/you/untracked", { $0.stopTracking([$1]) })
        ]
        for grouped in [false, true] {
            for (name, step, act) in cases {
                let store = makeStore()
                defer { store.panels.dismissAll() }
                news(store)
                let id = try visible(store)
                if grouped { news(store, item: other) }
                act(store, item)
                let result = try entry(store, id)
                assert(result, ["shown/app", step])
                XCTAssertNil(store.panels.model(showing: item), name)
                if name == "snooze" { XCTAssertNotNil(result.steps.last?.until) }
            }
        }
    }

    func testFoldPreviewHoverAndCloseAllPreserveRowIdentity() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let first = news(store)
        let id = try visible(store)
        store.show([first])
        assert(try entry(store, id), ["shown/app"])
        store.panels.setHovering(true)
        let second = news(store, id: "comment", kind: .comment)
        news(store, item: other)
        XCTAssertEqual(store.history.file.loadNow().entries.count, 1)
        assert(try entry(store, id), ["shown/app"])
        store.panels.setHovering(false)
        assert(try entry(store, id), ["shown/app", "joined/app"])
        XCTAssertTrue(store.history.known(try entry(store, id)).contains(PopupHistory.key(second)))
        let secondID = try visible(store, other)
        store.panels.showPreview(.review, style: .island)
        XCTAssertNil(store.panels.visible(notice: id))
        XCTAssertEqual(try visible(store), id)
        store.panels.dismissAll()
        assert(try entry(store, id), ["shown/app", "joined/app", "closed/you"])
        assert(try entry(store, secondID), ["shown/app", "closed/you"])
        XCTAssertEqual(store.history.file.loadNow().entries.count, 2)
    }

    func testHeldRowsThatNeverAppearedWriteNoEntryAndActivityIsKept() async throws {
        let store = makeStore()
        news(store)
        store.panels.setHovering(true)
        news(store, item: other)
        store.panels.dismissAll()
        XCTAssertEqual(store.history.file.loadNow().entries.count, 1)
        store.activityLog.flush()
        await Task.yield()
        await settle { store.activity.count == 2 }
        XCTAssertNotNil(store.activity.first { $0.prID == self.item }?.notice)
        XCTAssertNil(store.activity.first { $0.prID == self.other }?.notice)
    }

    func testScreenAndQuietGates() throws {
        for (code, configure) in [
            ("screen", { (store: Store) in store.panels.chooseScreen = { nil } }),
            ("paused", { (store: Store) in store.settings.pausedUntil = Date().addingTimeInterval(120) }),
            ("off", { (store: Store) in store.settings.notificationsEnabled = false }),
            ("muted", { (store: Store) in store.setMuted([self.item], true) }),
            ("snoozed", { (store: Store) in store.snooze([self.item], .hour1) }),
            ("dismissed", { (store: Store) in store.setDismissed([self.item], true) })
        ] {
            let store = makeStore()
            configure(store)
            news(store)
            let result = try XCTUnwrap(store.history.file.loadNow().entries.first)
            assert(result, ["notShown/app/\(code)"])
            XCTAssertEqual(result.outcome(showing: false), code == "paused" ? .missed : .quiet)
            XCTAssertTrue(store.panels.isEmpty)
        }
        let store = makeStore()
        store.settings.needStyles[.toReview] = .off
        store.settings.pausedUntil = Date().addingTimeInterval(120)
        news(store)
        XCTAssertTrue(store.history.file.loadNow().entries.isEmpty)
    }

    func testSnoozeReturnsOnSameEntryThenCanBeHeldOrLoseItsItem() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let id = try visible(store)
        store.snoozePopup(item, .minutes15, events: [event])
        XCTAssertEqual(store.tracked.prs[item]?.snoozedPopup?.notice, id)
        store.snooze([item], .hour1)
        assert(try entry(store, id), ["shown/app", "snoozed/you", "snoozed/you"])
        store.mutate { $0.prs[item]?.snoozedUntil = .distantPast }
        store.tick()
        XCTAssertEqual(try visible(store), id)
        assert(try entry(store, id), ["shown/app", "snoozed/you", "snoozed/you", "shownAgain/app"])
        store.snoozePopup(item, .minutes15, events: [event])
        store.settings.pausedUntil = Date().addingTimeInterval(120)
        store.mutate { $0.prs[item]?.snoozedUntil = .distantPast }
        store.tick()
        XCTAssertEqual(try entry(store, id).steps.last?.code, "paused")
        store.snoozePopup(item, .minutes15, events: [event], notice: id)
        store.stopTracking([item])
        XCTAssertEqual(try entry(store, id).steps.last, try entry(store, id).outcomeStep)
        XCTAssertEqual(try entry(store, id).steps.last?.code, "untracked")
        XCTAssertEqual(try entry(store, id).steps.last?.who, .app)
        XCTAssertEqual(store.history.file.loadNow().entries.count, 1)
    }

    func testASnoozedReviewRequestStaysAwayOnceTheReviewIsGiven() throws {
        for withMention in [false, true] {
            let store = makeStore()
            defer { store.panels.dismissAll() }
            store.mutate { $0.prs[item]?.roles = [.reviewRequested] }
            let request = news(store), mention = news(store, id: "mention", kind: .mentioned)
            let id = try visible(store)
            store.snoozePopup(item, .hour1, events: withMention ? [request, mention] : [request])
            store.mutate {
                $0.prs[item]?.roles = [.reviewer]
                $0.prs[item]?.snoozedUntil = .distantPast
            }
            store.tick()
            XCTAssertEqual(store.panels.model(showing: item)?.events.map(\.id), withMention ? [mention.id] : nil)
            XCTAssertEqual(try entry(store, id).steps.last?.what, withMention ? .shownAgain : .notShown)
        }
    }

    func testReturningNewsJoinsAnAlreadyShowingRowWithoutChangingItsIdentity() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let snoozed = try visible(store)
        store.snoozePopup(item, .minutes15, events: [event])
        store.mutate { $0.prs[item]?.snoozedUntil = .distantPast }
        news(store, id: "reminder", kind: .reminder)
        let current = try visible(store)
        store.tick()
        XCTAssertEqual(try visible(store), current)
        assert(try entry(store, snoozed), ["shown/app", "snoozed/you", "replaced/app/newer"])
        assert(try entry(store, current), ["shown/app", "joined/app"])
    }

    func testRestartInterruptsOnlyEntriesWithoutSavedSnoozesAndRestoresIndex() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("notices.jsonl")
        let store = makeStore()
        let event = news(store)
        let first = try visible(store)
        let otherEvent = news(store, item: other)
        let second = try visible(store, other)
        store.snoozePopup(other, .hour1, events: [otherEvent])
        let ids = Set(store.tracked.prs.values.compactMap { $0.snoozedPopup?.notice })
        let original = PopupHistory(url: url)
        for entry in store.history.file.loadNow().entries { original.file.beginNow(entry) }
        let restarted = PopupHistory(url: url)
        restarted.start(days: 30, keeping: ids, activity: nil)
        let lookup = restarted.ticket(prID: item, event: event, live: nil)
        let early = UUID()
        restarted.begin(PullNotices.note(id: early, kind: "notice", title: "Shown during startup"), NoticeStep(what: .shown, who: .app))
        await settle { lookup?.id == first }
        let entries = restarted.file.loadNow().entries
        XCTAssertEqual(entries.first { $0.id == early }?.steps.last?.what, .shown)
        XCTAssertEqual(entries.first { $0.id == first }?.steps.last?.what, .interrupted)
        XCTAssertEqual(entries.first { $0.id == second }?.steps.last?.what, .snoozed)
        store.panels.dismissAll()
    }

    func testDismissUndoCLIAndResolvedSteps() throws {
        let store = makeStore()
        news(store)
        let first = try visible(store)
        store.history.fromCLI = true
        store.setDismissed([item], true)
        store.history.fromCLI = false
        store.undoManager.undo()
        assert(try entry(store, first), ["shown/app", "dismissed/elsewhere", "acted/you/undone"])
        news(store, id: "back")
        let second = try visible(store)
        store.mutate { $0.prs[item]?.state = .merged }
        store.panels.dropStaleReviews(store.tracked.prs)
        assert(try entry(store, second), ["shown/app", "resolved/elsewhere/merged"])
    }

    func testNoteReplacementAndPhoneResultPrivacy() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let key = UUID(), label = "note:\(key)", marker = "PRIVATE_MARKER"
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        store.liveEnvironment = ["HOME": directory.path, "CLAUDE_CONFIG_DIR": directory.path, "PULLPING_LIVE_DIR": directory.path]
        store.mutate {
            $0.prs[item]?.headRef = marker
            $0.prs[item]?.authorLogin = marker
        }
        let pr = try XCTUnwrap(store.tracked.prs[item])
        var event = news(store, id: "review-\(marker)", show: false)
        event.actor = marker
        event.summary = marker
        event.excerpt = marker
        event.path = marker
        event.url = URL(string: "https://example.invalid/\(marker)")
        let ticket = PopupHistory.Ticket()
        store.history.phone(ticket, event: event, sent: false)
        store.panels.show(pr: pr, events: [event], alert: true, account: marker, autoHide: 5, ticket: ticket)
        let eventID = try visible(store)
        assert(try entry(store, eventID), ["shown/app", "phoneFailed/app"])

        store.panels.show(note: marker, title: marker, id: key, actions: [], history: .init("delivery", title: "Session delivery", pr: pr))
        let id = try visible(store, label)
        store.panels.show(note: marker, title: marker, id: key, actions: [], history: .init("delivery", title: "Session delivery", pr: pr))
        store.panels.show(note: marker + " changed", title: marker, id: key, actions: [], history: .init("delivery", title: "Session delivery", pr: pr))
        assert(try entry(store, id), ["shown/app", "joined/app"])
        store.panels.show(note: marker, title: "Another", id: key, actions: [], history: .init("notice"))
        assert(try entry(store, id), ["shown/app", "joined/app", "replaced/app/newer"])
        XCTAssertNotEqual(try visible(store, label), id)

        var delivery = PendingDelivery(ruleID: UUID(), ruleName: "Review", prID: pr.id, url: pr.url.absoluteString, repo: pr.repo,
                                       number: pr.number, eventID: event.id, label: event.kind.label, actor: marker, head: marker,
                                       conversation: marker, agent: .claude, cwd: directory.appendingPathComponent(marker).path,
                                       prompt: marker, createdAt: Date(), name: marker, event: event)
        delivery.failure = .command(marker)
        delivery.notice = .notResumed
        store.mutateAutomationFile { $0.deliveries = [delivery] }
        await store.perform(.notice(.notResumed), delivery)
        let url = directory.appendingPathComponent("notices.jsonl")
        let disk = NoticeHistory(url: url)
        store.history.file.loadNow().entries.forEach(disk.beginNow)
        XCTAssertFalse(try String(contentsOf: url, encoding: .utf8).contains(marker))
    }

    func testOldEntryCannotAffectNewerNewsAndClickIsCheckedAgain() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        news(store)
        let id = try visible(store)
        let old = try entry(store, id)
        let earlierButtons = ActivityNotices.live(old, store: store).buttons
        let earlierSnooze = try XCTUnwrap(earlierButtons.first { $0.id == "snooze" }?.menu?.first)
        store.panels.dismissAll()
        news(store, id: "next", kind: .comment)
        let newer = try visible(store)
        XCTAssertNotEqual(id, newer)
        earlierSnooze.run()
        XCTAssertNil(store.tracked.prs[item]?.snoozedPopup)
        let live = ActivityNotices.live(old, store: store)
        XCTAssertEqual(live.why, "Newer news on it is on screen.")
        XCTAssertTrue(Set(live.buttons.map(\.id)).isDisjoint(with: ["snooze", "mute", "dismiss", "agent"]))
        var opened: URL?
        store.openURL = { opened = $0 }
        let read = store.tracked.prs[item]?.lastReadAt
        try XCTUnwrap(live.buttons.first { $0.id == "open" }?.run)()
        XCTAssertEqual(opened, store.tracked.prs[item]?.url)
        XCTAssertEqual(store.tracked.prs[item]?.lastReadAt, read)
        XCTAssertEqual(try visible(store), newer)
        assert(try entry(store, id), ["shown/app", "closed/you", "interrupted/app/refused", "acted/you/opened"])
    }

    func testActivityRowIsWrittenWhileThePointerHoldsThePopup() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        news(store)
        store.panels.setHovering(true)
        news(store, item: other)
        await settle { store.activity.count == 2 }
        let row = try XCTUnwrap(store.activity.first { $0.prID == other })
        XCTAssertNil(store.history.notice(of: row))
        store.panels.setHovering(false)
        XCTAssertEqual(store.history.notice(of: row), try visible(store, other))
    }

    func testWhatHappensWhileAnAgentMenuIsOpenIsNotItsEntrys() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.mutateAutomationFile { $0.enabled = true; $0.handler.enabled = true }
        news(store)
        news(store, item: other)
        let id = try visible(store), otherID = try visible(store, other)
        let model = try XCTUnwrap(store.panels.model(showing: item))
        let buttons = NotificationContent.itemButtons(model, event: model.events.first, store: store, onOpen: {}, onSnooze: { _ in }, onMute: {},
                                                      onDismissItem: {}, onDismiss: {}, presentAgentMenu: { menu in
            XCTAssertEqual((menu as? HandlerAppMenu)?.notice, id)
            store.setMuted([self.other], true)
            return false
        })
        try XCTUnwrap(buttons.actions.first { $0.id == "agent" }?.action.run)()
        XCTAssertNil(store.panels.model(showing: other))
        assert(try entry(store, id), ["shown/app"])
        assert(try entry(store, otherID), ["shown/app", "acted/you/muted"])
    }

    func testReviewReminderKeepsItsButtonsAndComesBackFromASnooze() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.mutateAutomationFile { $0.enabled = true; $0.handler.enabled = true }
        let login = try XCTUnwrap(store.accounts.first?.login)
        store.mutate { state in
            state.prs[self.item]?.roles = [.reviewRequested]
            state.prs[self.item]?.reviewers = [ReviewSummary(login: login, state: "", submittedAt: nil, requested: true)]
        }
        let pr = try XCTUnwrap(store.tracked.prs[item])
        XCTAssertNotNil(Reminders.reason(pr))
        store.show([Reminders.event(for: pr, now: Date())])
        let id = try visible(store)
        store.panels.dismissAll()
        let buttons = ActivityNotices.live(try entry(store, id), store: store).buttons
        XCTAssertTrue(buttons.contains { $0.title == "Handle with Agent" })
        try XCTUnwrap(buttons.first { $0.id == "snooze" }?.menu?.first).run()
        XCTAssertEqual(store.tracked.prs[item]?.snoozedPopup?.notice, id)
        XCTAssertEqual(store.tracked.prs[item]?.snoozedPopup?.events.map(\.kind), [.reviewReminder])
        news(store, id: "later", kind: .comment, show: false)
        XCTAssertEqual(ActivityNotices.live(try entry(store, id), store: store).why, "Something newer happened on it.")
        XCTAssertFalse(ActivityNotices.live(try entry(store, id), store: store).buttons.contains { $0.id == "snooze" })
    }

    func testAReturningSnoozeStartsAgainAfterTheHistoryWasCleared() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let id = try visible(store)
        store.snoozePopup(item, .hour1, events: [event])
        try store.history.file.clear()
        store.mutate { $0.prs[self.item]?.snoozedUntil = nil }
        store.show([event], snoozedAt: Date(), returning: id)
        assert(try entry(store, id), ["shown/app"])
    }

    func testAButtonThatBecameAnotherActionIsRefused() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.mutateAutomationFile { $0.enabled = true; $0.handler.enabled = true }
        news(store)
        let id = try visible(store)
        store.panels.dismissAll()
        let handle = try XCTUnwrap(ActivityNotices.live(try entry(store, id), store: store).buttons.first { $0.title == "Handle with Agent" })
        let ref = try XCTUnwrap(store.tracked.prs[item]?.ref)
        store.mutateAutomationFile { $0.setLink(SessionLink(pr: ref, agent: .claude, sessionID: "fixture", cwd: "/tmp", setAt: Date(), source: "app", by: "")) }
        handle.run?()
        XCTAssertTrue(store.launching.isEmpty)
        XCTAssertTrue(store.automationFile.runs.isEmpty)
        assert(try entry(store, id), ["shown/app", "closed/you", "interrupted/app/refused"])
    }

    func testBuildingHistoryButtonsStartsNothing() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        var presentations = 0
        store.panels.present = { _ in presentations += 1 }
        let event = news(store)
        let id = try visible(store)
        store.panels.dismissAll()
        store.mutateAutomationFile {
            $0.enabled = true
            $0.handler.enabled = true
            $0.findSessions = true
        }
        let before = store.tracked
        let saved = store.automationFile
        let persisted = store.history.file.loadNow().entries
        let live = ActivityNotices.live(try entry(store, id), store: store)
        XCTAssertTrue(live.buttons.contains { $0.title == "Handle with Agent" })
        XCTAssertTrue(store.finding.isEmpty)
        XCTAssertTrue(store.found.isEmpty)
        XCTAssertEqual(store.tracked, before)
        XCTAssertEqual(store.automationFile, saved)
        XCTAssertEqual(store.history.file.loadNow().entries, persisted)
        XCTAssertEqual(presentations, 1)
        XCTAssertTrue(store.panels.isEmpty)
        XCTAssertTrue(store.history.known(try entry(store, id)).contains(PopupHistory.key(event)))
    }

    func testAutoRunCanFinishBeforeItsPopupAndLauncherErrorRecordsOnce() async throws {
        for error in [nil, "PRIVATE_MARKER launcher output"] as [String?] {
            let store = makeStore()
            defer { store.panels.dismissAll() }
            let event = news(store, show: false)
            let rule = ruleFor(event)
            store.mutateAutomationFile { $0.enabled = true; $0.automations = [rule] }
            store.installed = { _ in true }
            store.launcher = { _ in (error, "") }
            store.history.reserve([event])
            store.run(rule, prID: item, event: event, auto: true)
            await settle { !store.automationFile.runs.isEmpty }
            XCTAssertTrue(store.history.file.loadNow().entries.isEmpty)
            store.show([event])
            let id = try visible(store)
            assert(try entry(store, id), error == nil ? ["shown/app", "runStarted/rule/new"] : ["shown/app", "runFailed/rule/launcher"])
            store.activityLog.flush()
            await settle { store.activity.count == 2 }
            XCTAssertTrue(store.activity.allSatisfy { store.history.notice(of: $0) == id })
        }
    }

    func testHistoryRunUsesOldEntryAfterCloseAndDoesNotConsumeSnooze() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let id = try visible(store)
        store.panels.dismissAll()
        let rule = ruleFor(event)
        store.mutateAutomationFile { $0.enabled = true; $0.automations = [rule] }
        store.installed = { _ in true }
        var finish: CheckedContinuation<(error: String?, note: String), Never>?
        store.launcher = { _ in await withCheckedContinuation { finish = $0 } }
        let old = try entry(store, id)
        try XCTUnwrap(ActivityNotices.live(old, store: store).buttons.first { $0.title == "Run Test review" }?.run)()
        await settle { finish != nil }
        let live = ActivityNotices.live(try entry(store, id), store: store)
        try XCTUnwrap(live.buttons.first { $0.id == "snooze" }?.menu?.first).run()
        let saved = store.tracked.prs[item]?.snoozedPopup
        XCTAssertEqual(saved?.notice, id)
        finish?.resume(returning: (nil, ""))
        await settle { !store.automationFile.runs.isEmpty }
        XCTAssertEqual(store.tracked.prs[item]?.snoozedPopup, saved)
        assert(try entry(store, id), ["shown/app", "closed/you", "snoozed/you", "runStarted/you/ran"])
    }

    func testDeliveryPushAndResumeReportOneResultPerAttempt() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let id = try visible(store)
        let rule = ruleFor(event)
        let pr = try XCTUnwrap(store.tracked.prs[item])
        var delivery = PendingDelivery(ruleID: rule.id, ruleName: rule.name, prID: pr.id, url: pr.url.absoluteString, repo: pr.repo,
                                       number: pr.number, eventID: event.id, label: event.kind.label, actor: event.actor, head: "",
                                       conversation: "fixture-session", agent: .claude, cwd: FileManager.default.temporaryDirectory.path,
                                       prompt: "PRIVATE_MARKER", createdAt: Date(), focus: .keep, event: event)
        store.installed = { _ in true }
        store.launcher = { _ in (nil, "") }
        let agent = LiveAgent(agent: "claude", pid: 123, started: 0, conversation: delivery.conversation, cwd: delivery.cwd,
                              pluginVersion: "1", updatedAt: Date())
        await store.perform(.push(agent), delivery)
        await store.perform(.resume(runID: UUID().uuidString), delivery)
        store.launcher = { _ in ("PRIVATE_MARKER", "") }
        let failed = UUID().uuidString
        delivery.runID = failed
        await store.perform(.resume(runID: failed), delivery)
        await store.perform(.failed(.command("PRIVATE_MARKER")), delivery)
        assert(try entry(store, id), ["shown/app", "runStarted/rule/sent", "runStarted/rule/resume", "runFailed/rule/session"])
    }

    func testSnoozedAndUpdateButtonsAndRetentionCount() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let id = try visible(store)
        store.snoozePopup(item, .hour1, events: [event])
        let snoozed = ActivityNotices.live(try entry(store, id), store: store)
        XCTAssertEqual(snoozed.buttons.first { $0.id == "snooze" }?.menu?.count, 4)
        XCTAssertNotNil(snoozed.buttons.first { $0.id == "mute" })
        store.history.update("4.0.0", .shown)
        store.history.update("4.0.0", .later(until: Date().addingTimeInterval(60)))
        store.history.update("4.0.0", .shown)
        store.history.update("4.0.0", .openedWhatsNew)
        let update = try XCTUnwrap(store.history.file.loadNow().entries.first { $0.kind == "update" })
        assert(update, ["shown/app/updateShown", "snoozed/you/updateLater", "shownAgain/app/updateShown", "acted/you/updateOpened"])
        let old = Date().addingTimeInterval(-10 * 86_400)
        store.history.begin(PullNotices.note(id: UUID(), kind: "notice", title: "Example"), NoticeStep(at: old, what: .shown, who: .app))
        store.record([ActivityEntry(setting: "Example", what: "Old log", by: "", at: old)])
        store.activityLog.flush()
        await settle { store.activity.count == 2 }
        let count = try XCTUnwrap(store.countActivityOlder(7))
        let question = NoticeDaysQuestion.Change(days: 7, count: count)
        XCTAssertEqual(question.question, "Keeping history for 7 days will delete 2 entries.")
        XCTAssertEqual(store.settings.activityDays, 30)
        XCTAssertEqual(store.history.file.loadNow().entries.count, 3)
        XCTAssertNil(store.keepActivity(7))
        store.activityLog.flush()
        await settle { store.activity.count == 1 }
        XCTAssertEqual(store.history.file.loadNow().entries.count, 2)
    }

    func testTimerAndCopyDoNotChangeThePopupReadState() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.settings.autoHideSeconds = 1
        let event = news(store, kind: .comment)
        let id = try visible(store)
        let read = store.tracked.prs[item]?.lastReadAt
        var copied = ""
        store.writeAgentPrompt = { copied = $0 }
        store.copyForAgent(item, event: event)
        XCTAssertFalse(copied.isEmpty)
        assert(try entry(store, id), ["shown/app", "acted/you/copied"])
        XCTAssertEqual(store.tracked.prs[item]?.lastReadAt, read)
        for _ in 0..<40 where !store.panels.isEmpty { try await Task.sleep(for: .milliseconds(50)) }
        assert(try entry(store, id), ["shown/app", "acted/you/copied", "timedOut/app"])
    }

    func testRetentionControlAsksBeforeApplyingAndCancelKeepsRows() throws {
        let store = makeStore()
        let old = Date().addingTimeInterval(-10 * 86_400)
        store.history.begin(PullNotices.note(id: UUID(), kind: "notice", title: "Older notice"),
                            NoticeStep(at: old, what: .shown, who: .app))
        var requested: [Int] = []
        var applied: [Int] = []
        let view = NoticeDaysSetting(title: "Keep activity for", days: store.settings.activityDays, countOlder: {
            requested.append($0)
            return store.countActivityOlder($0)
        }, apply: {
            applied.append($0)
            return store.keepActivity($0)
        })
        let host = NSHostingView(rootView: view.frame(width: 630, height: 140))
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 630, height: 140),
                              styleMask: [.titled], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = host
        defer { window.close() }
        func fields(_ view: NSView) -> [NSTextField] {
            view.subviews.flatMap { child in
                let field = (child as? NSTextField).flatMap { $0.isEditable ? $0 : nil }
                return (field.map { [$0] } ?? []) + fields(child)
            }
        }
        RunLoop.main.run(until: Date().addingTimeInterval(0.15))
        let field = try XCTUnwrap(fields(host).first)
        XCTAssertTrue(window.makeFirstResponder(field))
        let editor = try XCTUnwrap(field.currentEditor() as? NSTextView)
        editor.selectAll(nil)
        editor.insertText("7", replacementRange: NSRange(location: NSNotFound, length: 0))
        RunLoop.main.run(until: Date().addingTimeInterval(0.1))
        window.makeFirstResponder(nil)
        let submit = try XCTUnwrap(NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: 0,
                                                     windowNumber: window.windowNumber, context: nil, characters: "\r",
                                                     charactersIgnoringModifiers: "\r", isARepeat: false, keyCode: 36))
        if requested.isEmpty { window.sendEvent(submit) }
        RunLoop.main.run(until: Date().addingTimeInterval(0.15))
        XCTAssertEqual(requested, [7])
        XCTAssertTrue(applied.isEmpty)
        XCTAssertEqual(store.history.file.loadNow().entries.count, 1)

        let ask = NSSelectorFromString("accessibilitySetValue:forAttribute:")
        if NSApplication.shared.responds(to: ask) {
            NSApplication.shared.perform(ask, with: true as NSNumber, with: "AXEnhancedUserInterface")
        }
        _ = host.accessibilityHitTest(NSPoint(x: 100, y: 100))
        var labels: [String] = []
        func cancel(_ node: Any, depth: Int = 0) -> NSObject? {
            guard depth < 30, let object = node as? NSObject else { return nil }
            func value(_ key: String) -> Any? {
                let selector = NSSelectorFromString(key)
                return object.responds(to: selector) ? object.perform(selector)?.takeUnretainedValue() : nil
            }
            let names = [value("accessibilityLabel") as? String, value("accessibilityTitle") as? String].compactMap { $0 }
            labels.append(contentsOf: names)
            if names.contains("Cancel"), object.responds(to: NSSelectorFromString("accessibilityPerformPress")) { return object }
            for child in value("accessibilityChildren") as? [Any] ?? [] {
                if let button = cancel(child, depth: depth + 1) { return button }
            }
            return nil
        }
        let candidate = cancel(host)
        let button = try XCTUnwrap(candidate, labels.joined(separator: " | "))
        let selector = NSSelectorFromString("accessibilityPerformPress")
        typealias Press = @convention(c) (AnyObject, Selector) -> Bool
        let press = unsafeBitCast(button.method(for: selector), to: Press.self)
        XCTAssertTrue(press(button, selector))
        RunLoop.main.run(until: Date().addingTimeInterval(0.1))
        XCTAssertTrue(applied.isEmpty)
        XCTAssertEqual(store.settings.activityDays, 30)
        XCTAssertEqual(store.history.file.loadNow().entries.count, 1)
    }

    func testActivityKeepsAllAndRunsFiltersAndLinksOnlyShownEvents() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let review = news(store, show: false)
        let label = news(store, id: "label", kind: .labeled, show: false)
        store.show([review, label])
        let id = try visible(store)
        store.record([ActivityEntry(setting: "Fixture", what: "Run", by: "", at: Date())])
        await settle { store.activity.count == 3 }
        XCTAssertEqual(store.activity.first { $0.eventID == review.id }?.notice, id)
        XCTAssertNil(store.activity.first { $0.eventID == label.id }?.notice)
        let view = ActivityView(store: store, query: .constant(""), selection: .constant(nil))
        store.activityFilter = .all
        XCTAssertEqual(store.activity.filter(view.matches).count, 3)
        store.activityFilter = .runs
        XCTAssertEqual(store.activity.filter(view.matches).map(\.kind), [.run])
    }

    func testNoteButtonAndBackgroundAcceptanceOrRefusalRecordOneStep() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let key = UUID(), note = "note:\(key)"
        var pressed = 0
        store.panels.show(note: "Fixture", title: "Fixture note", id: key, actions: [
            PanelAction(id: key, title: "Example") { pressed += 1 }
        ], history: .init("notice"))
        let model = try XCTUnwrap(store.panels.model(showing: note))
        let content = NotificationContent(model: model, onOpen: {}, onSnooze: { _ in }, onMute: {},
                                          onDismiss: { store.panels.dismiss(prID: note, reason: store.history.gesture(.closed)) },
                                          onAnswered: { store.panels.dismiss(prID: note, reason: nil) }, onHover: { _ in }, store: store)
        try XCTUnwrap(content.content.actions.first?.run)()
        XCTAssertEqual(pressed, 1)
        assert(try entry(store, model.notice), ["shown/app", "acted/you/button"])

        store.mutateAutomationFile { $0.enabled = true }
        let event = news(store)
        let id = try visible(store)
        store.startBackground(.summarize, prID: item, event: event)
        store.mutateAutomationFile { $0.background.enabled = true }
        store.startBackground(.summarize, prID: item, event: event)
        assert(try entry(store, id), ["shown/app", "runFailed/you/refused", "runStarted/you/background"])
    }

    private func delivery(_ store: Store, _ event: PREvent, session: String = "fixture-session") throws -> PendingDelivery {
        let pr = try XCTUnwrap(store.tracked.prs[event.prID]), rule = ruleFor(event)
        return PendingDelivery(ruleID: rule.id, ruleName: rule.name, prID: pr.id, url: pr.url.absoluteString, repo: pr.repo,
                               number: pr.number, eventID: event.id, label: event.kind.label, actor: event.actor, head: "",
                               conversation: session, agent: .claude, cwd: FileManager.default.temporaryDirectory.path,
                               prompt: "fixture", createdAt: Date(), focus: .keep, event: event)
    }

    /// A folder of its own for the live sessions, so nothing reads this Mac's.
    private func isolate(_ store: Store) -> URL {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        store.liveEnvironment = ["HOME": directory.path, "CLAUDE_CONFIG_DIR": directory.path, "PULLPING_LIVE_DIR": directory.path]
        return directory
    }

    func testADelayedRunThatTookNewerNewsIsNotStartedFromTheOldEntry() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let id = try visible(store), rule = ruleFor(event), ref = try XCTUnwrap(store.tracked.prs[item]?.ref)
        store.panels.dismissAll()
        store.mutateAutomationFile {
            $0.enabled = true
            $0.automations = [rule]
            $0.queuedRuns = [QueuedRun(automationID: rule.id, event: event, delay: .init(since: Date(), rule: rule.name, item: ref))]
        }
        let run = try XCTUnwrap(ActivityNotices.live(try entry(store, id), store: store).buttons.first { $0.id.hasPrefix("delay-") })
        let newer = news(store, id: "newer", kind: .comment, show: false)
        store.mutateAutomationFile { $0.queuedRuns[0].event = newer }
        run.run?()
        XCTAssertEqual(store.automationFile.queuedRuns.count, 1)
        XCTAssertTrue(store.automationFile.runs.isEmpty)
        XCTAssertEqual(try entry(store, id).steps.last?.code, "refused")
    }

    func testARunFromTheHistoryLeavesANewerPopupAlone() async throws {
        for error in [nil, "fixture error"] as [String?] {
            let store = makeStore()
            defer { store.panels.dismissAll() }
            store.failureSink = nil
            store.beep = {}
            let event = news(store)
            let id = try visible(store)
            store.panels.dismissAll()
            store.mutateAutomationFile { $0.enabled = true; $0.automations = [ruleFor(event)] }
            store.installed = { _ in true }
            var finish: CheckedContinuation<(error: String?, note: String), Never>?
            store.launcher = { _ in await withCheckedContinuation { finish = $0 } }
            try XCTUnwrap(ActivityNotices.live(try entry(store, id), store: store).buttons.first { $0.title == "Run Test review" }?.run)()
            await settle { finish != nil }
            news(store, id: "newer", kind: .comment)
            let newer = try visible(store)
            XCTAssertNil(store.panels.model(showing: item)?.run)
            finish?.resume(returning: (error, ""))
            await settle { !store.automationFile.runs.isEmpty }
            XCTAssertEqual(try visible(store), newer)
            XCTAssertNil(store.panels.model(showing: item)?.run)
            assert(try entry(store, newer), ["shown/app"])
            XCTAssertEqual(try entry(store, id).steps.last?.what, error == nil ? .runStarted : .runFailed)
        }
    }

    func testARunFromAListStillShowsOnTheNextPopup() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store, show: false), rule = ruleFor(event)
        store.mutateAutomationFile { $0.enabled = true; $0.automations = [rule] }
        store.installed = { _ in true }
        store.launcher = { _ in (nil, "") }
        store.run(rule, prID: item, event: nil)
        await settle { !store.automationFile.runs.isEmpty }
        news(store, id: "newer", kind: .comment)
        XCTAssertEqual(store.panels.model(showing: item)?.run?.phase, .running)
    }

    func testTwoDeliveriesInOnePlaceAreTwoEntriesAndEachEndsOnce() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let directory = isolate(store)
        defer { try? FileManager.default.removeItem(at: directory) }
        var first = try delivery(store, news(store, show: false)), second = try delivery(store, news(store, id: "second", show: false))
        (first.notice, second.notice) = (.noConnection, .noConnection)
        let label = "note:\(Store.noteID(first))"
        XCTAssertEqual(Store.noteID(first), Store.noteID(second))
        await store.perform(.notice(.noConnection), first)
        let a = try visible(store, label)
        await store.perform(.notice(.noConnection), second)
        let b = try visible(store, label)
        XCTAssertNotEqual(a, b)
        assert(try entry(store, a), ["shown/app", "replaced/app/newer"])
        await store.perform(.clearNotice, second)
        await store.perform(.done(.read), second)
        assert(try entry(store, b), ["shown/app", "resolved/app/cleared"])
        assert(try entry(store, a), ["shown/app", "replaced/app/newer"])

        await store.perform(.notice(.noConnection), second)
        let again = try visible(store, label)
        await store.perform(.done(.read), first)
        XCTAssertNil(store.panels.model(showing: label))  // as ever: one place for both
        assert(try entry(store, again), ["shown/app", "closed/app"])
    }

    func testRetryBelongsToTheNoteAndThePersonWhoClicked() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let directory = isolate(store)
        defer { try? FileManager.default.removeItem(at: directory) }
        let event = news(store)
        let id = try visible(store)
        var waiting = try delivery(store, event)
        waiting.notice = .noConnection
        store.mutateAutomationFile { $0.deliveries = [waiting] }
        await store.perform(.notice(.noConnection), waiting)
        let note = try visible(store, "note:\(Store.noteID(waiting))")
        store.history.withNotice(note, button: true) { store.press(.retry, waiting) }
        store.launcher = { _ in (nil, "") }
        let agent = LiveAgent(agent: "claude", pid: 123, started: 0, conversation: waiting.conversation, cwd: waiting.cwd, pluginVersion: "1", updatedAt: Date())
        await store.perform(.push(agent), waiting)
        assert(try entry(store, id), ["shown/app"])
        XCTAssertTrue(try entry(store, note).steps.contains { $0.what == .runStarted && $0.who == .you && $0.code == "sent" })
        await store.perform(.done(.read), waiting)
        XCTAssertTrue(store.history.retried.isEmpty)
        await store.perform(.push(agent), waiting)
        assert(try entry(store, id), ["shown/app", "runStarted/rule/sent"])
    }

    func testARetryFromTheHistoryEndsTheStartingLineItLeft() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let directory = isolate(store)
        defer { try? FileManager.default.removeItem(at: directory) }
        let event = news(store)
        let waiting = try delivery(store, event), note = UUID()
        store.panels.setRun(prID: item, RunLine(phase: .starting, text: "Starting…"))
        store.history.deliveries[waiting.key] = PopupHistory.Ticket(id: note, fromHistory: true)
        store.history.retried = [waiting.key]
        let agent = LiveAgent(agent: "claude", pid: 123, started: 0, conversation: waiting.conversation, cwd: waiting.cwd, pluginVersion: "1", updatedAt: Date())
        await store.perform(.push(agent), waiting)
        XCTAssertEqual(store.panels.model(showing: item)?.run?.phase, .running)
        store.panels.dismissAll()
        news(store, id: "newer", kind: .comment)
        XCTAssertNil(store.panels.model(showing: item)?.run)
    }

    func testAFailureBeforeAnEventThatNeverShowsIsTheNotes() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.failureSink = nil
        store.beep = {}
        store.settings.needStyles[.toReview] = .off
        let event = news(store, show: false)
        store.history.reserve([event])
        store.runFailed("Example didn't run", "fixture", id: UUID(), prID: item, event: event, auto: true, code: "folder")
        store.show([event])
        let entries = store.history.file.loadNow().entries
        XCTAssertEqual(entries.count, 1)
        assert(try XCTUnwrap(entries.first), ["shown/app", "runFailed/rule/folder"])
    }

    func testAFailedRunWithoutAPopupSaysWhoAndNeverNamesTheSession() async throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.failureSink = nil
        store.beep = {}
        let directory = isolate(store)
        defer { try? FileManager.default.removeItem(at: directory) }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let ref = try XCTUnwrap(store.tracked.prs[item]?.ref), session = "5e551017-0000-4000-8000-000000000000"
        store.mutateAutomationFile {
            $0.enabled = true
            $0.handler.enabled = true
            $0.setLink(SessionLink(pr: ref, agent: .claude, sessionID: session, cwd: directory.path, setAt: Date(), source: "app", by: ""))
        }
        store.installed = { _ in true }
        store.launcher = { _ in ("fixture error", "") }
        store.runHandler(prID: item, mode: .resume, event: nil, prompt: false)
        await settle { !store.panels.isEmpty }
        let failed = try XCTUnwrap(store.history.file.loadNow().entries.first)
        XCTAssertEqual(failed.title, "Couldn't start Handle with Agent")
        XCTAssertEqual(failed.steps.map(\.what), [.runFailed, .shown])
        XCTAssertEqual(failed.steps.first?.who, .you)
        XCTAssertEqual(failed.outcome(showing: false), .failed)
        let text = String(decoding: try JSONEncoder().encode(failed), as: UTF8.self)
        XCTAssertFalse(text.contains(session.prefix(4)))
        XCTAssertFalse(text.contains("fixture error"))
    }

    func testNotesBeforeTheStoreIsBoundAreRecorded() throws {
        let store = makeStore(), panels = NotificationPanels(), key = UUID()
        panels.present = { _ in }
        panels.starting = store
        defer { panels.dismissAll() }
        panels.show(note: "Fixture", title: "Fixture", id: key, actions: [], history: .init("rule"))
        let id = try XCTUnwrap(panels.model(showing: "note:\(key)")?.notice)
        assert(try entry(store, id), ["shown/app"])
    }

    func testEarlyRunsWaitForTheIndexAndAClearDuringTheStartIsKept() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("notices.jsonl")
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let first = try visible(store)
        let original = PopupHistory(url: url)
        for entry in store.history.file.loadNow().entries { original.file.beginNow(entry) }
        let restarted = PopupHistory(url: url), newer = UUID()
        restarted.start(days: 30, keeping: [], activity: nil)
        let lookup = restarted.ticket(prID: item, event: event, live: newer)
        let unknown = restarted.ticket(prID: item, event: PREvent(id: "unseen", prID: item, kind: .comment, actor: "a", at: Date(), summary: "", url: nil, isOwn: false), live: newer)
        await settle { lookup?.settled == true && unknown?.settled == true }
        XCTAssertEqual(lookup?.id, first)
        XCTAssertEqual(unknown?.id, newer)

        let cleared = PopupHistory(url: url)
        cleared.start(days: 30, keeping: [], activity: nil)
        cleared.begin(PullNotices.note(id: newer, kind: "notice", title: "Early"), NoticeStep(what: .shown, who: .app))
        try cleared.file.clear()
        let done = cleared.ticket(prID: item, event: event, live: nil)
        await settle { done?.settled == true }
        XCTAssertTrue(cleared.file.loadNow().entries.isEmpty)
    }

    func testOnlyAPopupThatComesBackSaysSo() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let event = news(store)
        let first = try visible(store)
        store.snoozePopup(item, .hour1, events: [event])
        let later = news(store, id: "later", kind: .comment, show: false)
        let other = UUID()
        store.history.beginItem(other, pr: try XCTUnwrap(store.tracked.prs[item]), events: [later], NoticeStep(what: .shown, who: .app))
        store.snoozePopup(item, .hours3, events: [later], notice: other)
        assert(try entry(store, first), ["shown/app", "snoozed/you", "replaced/app/newer"])
        XCTAssertEqual(store.tracked.prs[item]?.snoozedPopup?.notice, other)

        // It is due while the pointer holds the pop-up on screen, and everything is closed.
        news(store, item: self.other)
        store.panels.setHovering(true)
        store.mutate { $0.prs[item]?.snoozedUntil = .distantPast }
        store.tick()
        XCTAssertNil(store.tracked.prs[item]?.snoozedPopup)
        store.panels.dismissAll()
        assert(try entry(store, other), ["shown/app", "snoozed/you", "closed/you"])
    }

    func testAnotherPreviewKeepsWhatWaitsForThePointer() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        store.panels.showPreview(.review, style: .island)
        store.panels.setHovering(true)
        let event = news(store, show: false), ticket = PopupHistory.Ticket()
        store.panels.show(pr: try XCTUnwrap(store.tracked.prs[item]), events: [event], alert: true, account: nil, autoHide: 5, ticket: ticket)
        XCTAssertFalse(ticket.settled)
        store.panels.showPreview(.review, style: .capsule)
        XCTAssertFalse(ticket.settled)
        store.history.phone(ticket, event: event, sent: true)
        store.panels.setHovering(true)
        store.panels.setHovering(false)
        assert(try entry(store, try visible(store)), ["shown/app", "phoneSent/app"])
    }

    func testAMenuChoiceThatRunsNothingStillEndsItsEntry() throws {
        let store = makeStore()
        defer { store.panels.dismissAll() }
        let directory = isolate(store)
        defer { try? FileManager.default.removeItem(at: directory) }
        store.mutateAutomationFile { $0.enabled = true; $0.handler.enabled = true }
        news(store)
        let id = try visible(store), model = try XCTUnwrap(store.panels.model(showing: item))
        store.mutateAutomationFile { $0.enabled = false }
        let buttons = NotificationContent.itemButtons(model, event: model.events.first, store: store, onOpen: {}, onSnooze: { _ in }, onMute: {},
                                                      onDismissItem: {}, onDismiss: { store.panels.dismiss(prID: self.item, reason: nil) },
                                                      presentAgentMenu: { _ in false })
        XCTAssertNotNil(buttons.primary.action.run)
        store.history.withNotice(id, name: "Find Earlier Session…") {}
        assert(try entry(store, id), ["shown/app", "acted/you/button"])
        store.history.withNotice(id, name: "Copy for Agent") { store.writeAgentPrompt = { _ in }; store.copyForAgent(self.item) }
        assert(try entry(store, id), ["shown/app", "acted/you/button", "acted/you/copied"])
        store.history.withNotice(id, name: "Resume 1a2b3c4d…") {}
        XCTAssertEqual(try entry(store, id).steps.last?.name, "Resume Session")
    }

    func testLaterAfterWhatsNewStaysOnTheUpdatesEntry() throws {
        let store = makeStore()
        store.history.update("4.0.0", .shown)
        store.history.update("4.0.0", .openedWhatsNew)
        store.history.update("4.0.0", .later(until: Date().addingTimeInterval(60)))
        store.history.update("4.0.0", .shown)
        let entries = store.history.file.loadNow().entries
        XCTAssertEqual(entries.count, 1)
        assert(try XCTUnwrap(entries.first), ["shown/app/updateShown", "acted/you/updateOpened", "snoozed/you/updateLater", "shownAgain/app/updateShown"])
    }

    func testLeavingActivityShowsEverythingNextTime() {
        let store = makeStore()
        store.selection = SidebarItem(scope: .all, filter: .needsMe, activity: true)
        store.activityFilter = .runs
        let host = NSHostingView(rootView: MainView(store: store))
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1000, height: 600), styleMask: [.titled], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = host
        defer { window.close() }
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        XCTAssertEqual(store.activityFilter, .runs)
        store.selection = SidebarItem(scope: .all, filter: .needsMe)
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        XCTAssertEqual(store.activityFilter, .all)
        store.activityFilter = .notifications  // ⌘Y from a list
        store.selection = SidebarItem(scope: .all, filter: .needsMe, activity: true)
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        XCTAssertEqual(store.activityFilter, .notifications)
    }

    private func ruleFor(_ event: PREvent) -> Automation {
        Automation(name: "Test review", kinds: [event.kind], workingDirectory: FileManager.default.temporaryDirectory.path)
    }

    private func settle(_ ready: () -> Bool) async {
        for _ in 0..<80 {
            if ready() { return }
            try? await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(ready(), "Fixture did not settle")
    }
}
