import XCTest
@testable import PullPing
@testable import PullPingCore

/// The app's side of `Automation.appliesTo`: buttons, menus, runs by hand, and links of a discussion beside an issue of its number.
@MainActor
final class StoreAppliesToTests: StoreQACase {
    private func discussionStore(_ configure: (inout AutomationFile) -> Void = { _ in }) -> (Store, TrackedPR, PREvent) {
        let store = makeStore(handler: true) { file in
            var everything = self.rule("Everything")
            everything.kinds = Set(EventKind.allCases)
            everything.mode = .ask
            file.automations = [everything]
            configure(&file)
        }
        var d = pr(store)
        d = TrackedPR(id: "D_1", accountID: d.accountID, firstTrackedAt: Date().addingTimeInterval(-3600))
        (d.isDiscussion, d.repo, d.number, d.title) = (true, "octo-org/widgets", pr(store).number, "How do I resize a widget?")
        d.url = URL(string: "https://github.com/octo-org/widgets/discussions/\(d.number)")!
        store.setTracked { $0.prs[d.id] = d }
        store.reload()
        return (store, d, PREvent(id: "e", prID: d.id, kind: .discussionOpened, actor: "bob", at: Date(), summary: "", url: nil, isOwn: false))
    }

    func testADiscussionHasNoAgentButtonsUntilAskedFor() async {
        let (store, d, event) = discussionStore()
        XCTAssertTrue(store.agentButtons(d, events: [event], offers: [], now: Date()).actions.isEmpty)
        XCTAssertTrue(store.handlerActions(d, event: event, scenario: nil).isEmpty)
        XCTAssertEqual(store.handlerSections(d).flatMap(\.items).map(\.title), [])
        XCTAssertFalse(store.agentMenuShown(for: d))
        store.mutateAutomationFile { $0.background.enabled = true }
        XCTAssertEqual(store.handlerSections(d).flatMap(\.items).map(\.title), ["Draft a Reply in Background"], "in the menu, for a click")
        XCTAssertTrue(store.agentButtons(d, events: [event], offers: [], now: Date()).actions.isEmpty, "never on the pop-up")
        store.mutateAutomationFile { $0.background.enabled = false }
        XCTAssertTrue(store.automations(for: d).isEmpty)
        XCTAssertEqual(store.runBlocked(store.rules[0], d), "Everything does not apply to discussions")
        XCTAssertTrue(store.agentMenuShown(for: pr(store)) && !store.handlerSections(pr(store)).isEmpty && !store.automations(for: pr(store)).isEmpty)
        // A click that was still on screen, or a rule changed since.
        store.run(store.rules[0], prID: d.id, event: event)
        store.run(store.rules[0], prID: d.id, event: nil)
        store.runHandler(prID: d.id, mode: .new, event: event)
        XCTAssertEqual(failures, Array(repeating: "Everything didn't run: Everything does not apply to discussions", count: 2)
            + ["Handle with Agent didn't run: Handle with Agent does not apply to discussions"])
        XCTAssertTrue(captured.plans.isEmpty && store.automationStore.load().runs.isEmpty)

        failures = []
        store.mutateAutomationFile { $0.handler.appliesTo.insert(.discussions); $0.automations[0].appliesTo.insert(.discussions) }
        store.mutateAutomationFile { $0.background.enabled = true; $0.handler.enabled = false }
        XCTAssertEqual(store.agentMenuShown(for: d), !store.handlerSections(d).isEmpty, "never an empty menu")
        store.mutateAutomationFile { $0.background.enabled = false; $0.handler.enabled = true }
        XCTAssertFalse(store.agentButtons(d, events: [event], offers: [], now: Date()).actions.isEmpty)
        XCTAssertTrue(store.agentMenuShown(for: d))
        let plans = await capture(store) { store.run(store.rules[0], prID: d.id, event: event) }
        XCTAssertEqual(plans.first?.title, "PullPing: octo-org/widgets discussion #\(d.number)")
        assertNoFailures()
    }

    /// The clock drops the link of a closed item, not the one of the open item with the same number.
    func testTheClockDropsTheRightLink() {
        let (store, d, _) = discussionStore()
        for closed in ["D_1", "I_same"] {
            var i = TrackedPR(id: "I_same", accountID: d.accountID, firstTrackedAt: Date())
            (i.isIssue, i.repo, i.number) = (true, d.repo, d.number)
            i.url = URL(string: "https://github.com/octo-org/widgets/issues/\(d.number)")!
            store.setTracked { state in
                state.prs = [d.id: d, i.id: i]
                state.prs[closed]?.state = .closed
                state.prs[closed]?.closedAt = Date().addingTimeInterval(-7200)
            }
            store.reload()
            store.mutateAutomationFile { file in
                for (item, session) in [(d, "for-D_1"), (i, "for-I_same")] {
                    file.setLink(SessionLink(pr: item.ref, agent: .codex, sessionID: session, cwd: "/tmp", setAt: Date(), source: "cli", by: ""))
                }
            }
            store.tick()
            XCTAssertEqual(store.links.map(\.sessionID), [closed == "D_1" ? "for-I_same" : "for-D_1"])
        }
    }
}
