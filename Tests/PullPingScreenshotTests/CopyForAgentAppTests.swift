import AppKit
import PadinaDesignSystem
@testable import PullPingCore
import SwiftUI
import XCTest
@testable import PullPing

@MainActor
final class CopyForAgentAppTests: XCTestCase {
    private func fixture() -> (Store, TrackedPR, PREvent) {
        let store = Store(state: StateStore(url: nil), accounts: [Fixtures.personal], settings: AppSettings(), persist: false)
        let now = Date()
        var pr = TrackedPR(id: "copy-fixture", accountID: Fixtures.personal.id, firstTrackedAt: now)
        (pr.repo, pr.number, pr.title, pr.authorLogin) = ("octo-org/widgets", 12, "Keep widgets from falling off", "riley")
        pr.url = URL(string: "https://github.com/octo-org/widgets/pull/12")!
        pr.roles = [.reviewRequested]
        pr.headRef = "fix/widgets"
        let review = PREvent(id: "review", prID: pr.id, kind: .reviewRequested, actor: "riley", at: now - 120, summary: "", url: nil, isOwn: false)
        let later = PREvent(id: "later", prID: pr.id, kind: .mentioned, actor: "tess", at: now - 60, summary: "Please look at this too", url: nil, isOwn: false)
        let own = PREvent(id: "own", prID: pr.id, kind: .comment, actor: "dana", at: now, summary: "I'll take a look", url: nil, isOwn: true)
        pr.events = [review, later, own]
        store.setTracked { $0.prs[pr.id] = pr }
        store.mutateAutomationFile { file in
            file.enabled = false
            file.findSessions = false
            file.targets = [LaunchTarget(id: "terminal", name: "Terminal", launcher: .terminal)]
        }
        return (store, pr, review)
    }

    private func model(_ pr: TrackedPR, _ event: PREvent, actions: [PanelAction] = []) -> PanelModel {
        PanelModel(pr: pr, events: [event], alert: true, account: "@dana", actions: actions)
    }

    func testCopyLeavesItemAndAutomationsAloneAndUsesLatestNonOwnEvent() {
        let (store, pr, _) = fixture()
        var copied: [String] = []
        store.writeAgentPrompt = { copied.append($0) }
        let state = store.tracked, automations = store.automationFile, activity = store.activity
        store.copyForAgent(pr.id)
        XCTAssertTrue(copied.first?.hasPrefix("PullPing: mentioned on pull request octo-org/widgets #12:") == true)
        XCTAssertEqual(copied.count, 1)
        XCTAssertEqual(store.copiedForAgent, pr.id)
        XCTAssertEqual(store.tracked, state)
        XCTAssertEqual(store.automationFile, automations, "Includes links, deliveries and runs")
        XCTAssertEqual(store.activity, activity)
        store.copyForAgent("missing")
        XCTAssertEqual(copied.count, 1)
    }

    func testChevronCopyKeepsNotificationAndAnalyticsOpen() throws {
        let (store, pr, review) = fixture()
        store.mutateAutomationFile { ($0.enabled, $0.handler.enabled) = (true, true) }
        var copied = "", dismissed = false
        store.writeAgentPrompt = { copied = $0 }
        // The stored event that would start an agent differs from the event currently shown in the popup.
        let panel = model(pr, review, actions: store.handlerActions(pr, event: pr.events[1], scenario: nil))
        let panels = NotificationPanels.shared, previousStore = panels.store
        panels.store = store
        Analytics.shown(panel, style: .island, offered: false)
        defer { Analytics.left(pr.id, .dismissed); panels.store = previousStore }
        _ = NSApplication.shared
        let content = NotificationContent(model: panel, onOpen: {}, onSnooze: { _ in }, onMute: {},
                                          onDismiss: { dismissed = true }, onHover: { _ in }, store: store, presentAgentMenu: { menu in
            XCTAssertTrue(menu.items.dropLast().last?.isSeparatorItem == true)
            XCTAssertEqual(menu.items.last?.title, AgentCopy.name)
            menu.performActionForItem(at: menu.items.count - 1)
            return true
        })
        let action = try XCTUnwrap(content.content.actions.first { $0.symbol == "chevron.down" })
        action.run?()
        XCTAssertFalse(dismissed)
        XCTAssertTrue(copied.hasPrefix("PullPing: review requested on pull request octo-org/widgets #12:"))
        XCTAssertTrue(content.content.actions.contains { $0.title == "Copied" && $0.symbol == "checkmark" })
        XCTAssertEqual(panel.actions.count, 2)
        Analytics.left(pr.id, .dismissed)
        let wait = expectation(description: "Copy and subsequent dismissal logged")
        store.activityLog.append([ActivityEntry(usage: .windowOpened, at: Date())]) { entries in
            XCTAssertEqual(entries.compactMap(\.usage), [.dismissed, .windowOpened])
            wait.fulfill()
        }
        waitForExpectations(timeout: 2)
    }

    func testCopyIsInMenuOrHasItsOwnQuietAction() throws {
        let (store, pr, review) = fixture()
        var copied = ""
        store.writeAgentPrompt = { copied = $0 }
        func content(_ model: PanelModel) -> PDNotice {
            NotificationContent(model: model, onOpen: {}, onSnooze: { _ in }, onMute: {}, onDismiss: { XCTFail("copy dismissed the popup") },
                                onHover: { _ in }, store: store).content
        }
        func checkIcon(_ notice: PDNotice) throws {
            let action = try XCTUnwrap(notice.actions.first { $0.title == AgentCopy.name })
            XCTAssertEqual(action.symbol, "doc.on.doc")
            XCTAssertEqual(action.display, .icon)
            XCTAssertEqual(action.tip, AgentCopy.tip)
            XCTAssertFalse(action.prominent)
            XCTAssertNil(action.short)
        }
        func checkMenu(_ menu: NSMenu?) {
            XCTAssertEqual(menu?.items.last?.title, AgentCopy.name)
            XCTAssertEqual(menu?.items.dropLast().last?.isSeparatorItem, true)
        }
        let off = model(pr, review)
        try checkIcon(content(off))
        XCTAssertEqual(content(off).primary?.title, "Open")
        let group = PanelModel.sampleDigest(1)
        group.rows = [off]
        try checkIcon(try XCTUnwrap(content(group).rows.first))
        XCTAssertFalse(content(group).actions.contains { $0.title == AgentCopy.name })
        off.note = ("Reminder", "A note")
        XCTAssertFalse(content(off).actions.contains { $0.title == AgentCopy.name })
        let offer = PanelAction(id: UUID(), title: "Run Review", run: {})
        try checkIcon(content(model(pr, review, actions: [offer])))

        store.mutateAutomationFile { ($0.enabled, $0.handler.enabled) = (true, true) }
        XCTAssertEqual(store.handlerActions(pr, event: review, scenario: nil).count, 2)
        checkMenu(store.handlerActions(pr, event: review, scenario: nil).last?.menu?())
        let found = SessionCandidate(agent: .codex, sessionID: "codex-fixture", transcript: "/fictional.jsonl", launchDir: "/", workDir: "/",
                                     title: "Widget session", branch: "", tier: "worked", modifiedAt: Date(), mayBeOpen: false)
        store.found[pr.id] = (found, 1, Date())
        XCTAssertEqual(store.handlerActions(pr, event: review, scenario: nil).first?.title, "Resume Earlier")
        checkMenu(store.handlerActions(pr, event: review, scenario: nil).last?.menu?())
        store.mutateAutomationFile { file in
            file.setLink(SessionLink(pr: pr.ref, agent: .codex, sessionID: "codex-fixture", cwd: "/", setAt: Date(), source: "qa", by: ""))
        }
        XCTAssertEqual(store.handlerActions(pr, event: review, scenario: nil).first?.title, "Resume Session")
        checkMenu(store.handlerActions(pr, event: review, scenario: nil).last?.menu?())
        store.mutateAutomationFile { ($0.handler.enabled, $0.background.enabled) = (false, true) }
        XCTAssertTrue(store.agentMenuShown(for: pr))
        checkMenu(HandlerMenu.nsMenu(store: store, pr: pr, event: nil, scenario: nil))

        var discussion = pr
        discussion.isDiscussion = true
        discussion.url = URL(string: "https://github.com/octo-org/widgets/discussions/12")!
        store.setTracked { $0.prs[pr.id] = discussion }
        let notice = content(model(discussion, review))
        try checkIcon(notice)
        notice.actions.last?.run?()
        XCTAssertTrue(copied.contains("/discussions/12"))
    }

    func testRenderCopyForAgent() throws {
        guard let dir = ProcessInfo.processInfo.environment["RENDER_COPY_FOR_AGENT"] else {
            throw XCTSkip("set RENDER_COPY_FOR_AGENT=<dir> to render")
        }
        let (store, pr, review) = fixture()
        let renderer = ScreenshotRenderTests()
        func render(_ view: some View, _ name: String, size: NSSize, dark: Bool) throws {
            let url = URL(fileURLWithPath: dir).appendingPathComponent("\(name)-\(dark ? "dark" : "light").png")
            try renderer.render(view, size: size, dark: dark, to: url)
        }
        func view(_ model: PanelModel) -> NotificationContent {
            NotificationContent(model: model, onOpen: {}, onSnooze: { _ in }, onMute: {}, onDismiss: {}, onHover: { _ in },
                                forceExpanded: true, store: store)
        }
        let withAgent = model(pr, review)
        store.mutateAutomationFile { ($0.enabled, $0.handler.enabled) = (true, true) }
        withAgent.actions = store.handlerActions(pr, event: review, scenario: nil)
        let titles = try XCTUnwrap(withAgent.actions.last?.menu?()).items.map { $0.isSeparatorItem ? "──────────" : $0.title }
        try titles.joined(separator: "\n").write(to: URL(fileURLWithPath: dir).appendingPathComponent("chevron-menu.txt"), atomically: true, encoding: .utf8)
        store.mutateAutomationFile { ($0.enabled, $0.handler.enabled) = (false, false) }
        let page = try XCTUnwrap(GuideApp.news.first { $0.id == "copy-for-agent" })
        for dark in [false, true] {
            try render(view(withAgent).background(ScreenshotRenderTests.backdrop(dark)), "notification-with-agent",
                       size: NSSize(width: Theme.panelWidth + 48, height: 265), dark: dark)
            for style in AlertStyle.allCases {
                let plain = model(pr, review)
                plain.style = style
                if style == .digest {
                    var other = TrackedPR(id: "copy-fixture-2", accountID: pr.accountID, firstTrackedAt: pr.firstTrackedAt)
                    (other.repo, other.number, other.title) = (pr.repo, 13, "Document the widget API")
                    other.url = URL(string: "https://github.com/octo-org/widgets/pull/13")!
                    var event = review
                    event.prID = other.id
                    plain.rows = [model(pr, review), model(other, event)]
                    plain.block.always = true
                    plain.block.room = plain.block.height(view(plain).content.rows)
                }
                try render(view(plain).background(ScreenshotRenderTests.backdrop(dark)), "notification-off-\(style.rawValue)",
                           size: NSSize(width: Theme.panelWidth + 48, height: style == .digest ? plain.block.room + 30 : 290), dark: dark)
            }
            try render(StatusPanelView(store: store, expanded: [pr.id]), "open-card-off", size: StatusPanelView.size, dark: dark)
            let guide = GuideModel(pages: [page], labels: [.init(badge: "New")], isNews: true)
            try render(GuideView(model: guide, close: {}), "whats-new", size: NSSize(width: 560, height: 520), dark: dark)
        }
    }
}
