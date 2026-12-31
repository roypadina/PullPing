import PullPingCore
import XCTest
@testable import PullPing

@MainActor
final class PopupSnoozeTests: XCTestCase {
    private let id = "PR-example"
    private let now = Date()

    private func makeStore(roles: Set<Role>, state: StateStore = StateStore(url: nil)) -> Store {
        let account = Account(id: UUID(), login: "dev", label: "Example")
        var pr = TrackedPR(id: id, accountID: account.id, firstTrackedAt: now.addingTimeInterval(-3600))
        pr.roles = roles
        var settings = AppSettings()
        settings.ntfyTopic = "example"
        settings.phoneOthers = [.reviewRequested]
        settings.reminderMinutes = 15
        state.update { $0.prs[id] = pr }
        return Store(state: state, accounts: [account], settings: settings, persist: false)
    }

    private func event(_ kind: EventKind, own: Bool = false) -> PREvent {
        PREvent(id: kind.rawValue, prID: id, kind: kind, actor: "dev", at: now,
                summary: "Example", url: nil, isOwn: own)
    }

    func testTimedPopupSnoozeSuppressesPushesAutomationsAndReviewReminders() throws {
        let store = makeStore(roles: [.reviewRequested])
        let review = event(.reviewRequested)
        var rule = Automation(name: "Review", kinds: [.reviewRequested], workingDirectory: "")
        rule.mode = .auto
        func runs() -> Int {
            AutomationMatcher.plan(events: [review], prs: store.tracked.prs, automations: [rule], runs: [],
                                   settingsEnabled: true, paused: false, accounts: store.accounts, now: Date()).auto.count
        }
        let before = try XCTUnwrap(store.tracked.prs[id])
        XCTAssertTrue(store.settings.pushesToPhone(review, pr: before, now: now))
        XCTAssertEqual(runs(), 1)
        XCTAssertNotNil(Reminders.nextReminder(pr: before, settings: store.settings, now: now))

        store.snoozePopup(id, .hour1, events: [review])
        let snoozed = try XCTUnwrap(store.tracked.prs[id])
        XCTAssertGreaterThan(try XCTUnwrap(snoozed.snoozedUntil), now)
        XCTAssertFalse(store.settings.pushesToPhone(review, pr: snoozed, now: now))
        XCTAssertEqual(runs(), 0)
        XCTAssertNil(Reminders.nextReminder(pr: snoozed, settings: store.settings, now: now))
    }

    func testPopupSnoozeKeepsAnOwnMergeOfferEventInThePersistedPayload() throws {
        let store = makeStore(roles: [.author])
        let merged = event(.merged, own: true)
        let pr = try XCTUnwrap(store.tracked.prs[id])
        let rule = Automation(name: "After merge", kinds: [.merged], workingDirectory: "")
        let offer = AutomationMatcher.Match(automation: rule, pr: pr, event: merged)
        XCTAssertEqual(store.agentButtons(pr, events: [merged], offers: [offer], now: now).actions.map(\.title), ["Run After merge"])

        store.snoozePopup(id, .minutes15, events: [merged])
        var snoozed = try XCTUnwrap(store.tracked.prs[id])
        XCTAssertEqual(Remind.snoozeBack(&snoozed, now: .distantFuture)?.events.map(\.id), [merged.id])
        XCTAssertNil(Remind.snoozeBack(&snoozed, now: .distantFuture))
    }

    func testWhenItChangesKeepsAnExistingAssignmentSnooze() throws {
        let store = makeStore(roles: [.assigned])
        let assignment = event(.assigned)
        store.snoozePopup(id, .hour1, events: [assignment])
        let deadline = try XCTUnwrap(store.tracked.prs[id]?.snoozedUntil)
        store.snoozePopup(id, nil, events: [assignment])
        XCTAssertEqual(store.tracked.prs[id]?.snoozedUntil, deadline)
        XCTAssertEqual(store.tracked.prs[id]?.snoozedPopup?.events.map(\.id), [assignment.id])
    }

    func testPopupSnoozeSurvivesReloadAndUsesTheLegacyDeadline() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("state.json")
        let state = StateStore(url: url)
        let store = makeStore(roles: [.author], state: state)
        let failure = event(.ciFailed)
        store.snoozePopup(id, .minutes15, events: [failure])
        state.save()

        var reloaded = try XCTUnwrap(StateStore(url: url).state.prs[id])
        let deadline = try XCTUnwrap(reloaded.snoozedUntil)
        XCTAssertNil(Remind.snoozeBack(&reloaded, now: deadline.addingTimeInterval(-1)))
        XCTAssertEqual(Remind.snoozeBack(&reloaded, now: deadline)?.events.map(\.id), [failure.id])
        XCTAssertNil(Remind.snoozeBack(&reloaded, now: deadline))
    }
}
