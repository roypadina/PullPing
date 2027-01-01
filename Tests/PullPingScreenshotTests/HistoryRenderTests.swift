import AppKit
import PadinaDesignSystem
import SwiftUI
import XCTest
@testable import PullPing

extension ScreenshotRenderTests {
    func test_renderHistory() throws {
        guard let path = ProcessInfo.processInfo.environment["RENDER_HISTORY"] else {
            throw XCTSkip("Set RENDER_HISTORY to an absolute directory")
        }
        let dir = URL(fileURLWithPath: path, isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)

        for (look, dark) in [("light", false), ("dark", true)] {
            let theme = NSAppearance(named: dark ? .darkAqua : .aqua)
            let previous = NSApplication.shared.appearance
            NSApplication.shared.appearance = theme
            defer { NSApplication.shared.appearance = previous }
            let (store, ids, emptyAccount) = historyFixture()
            defer { store.panels.dismissAll() }
            func save(_ name: String, _ view: some View, width: CGFloat = 1180, height: CGFloat = 760) throws {
                try render(view.environment(\.colorScheme, dark ? .dark : .light), size: NSSize(width: width, height: height), dark: dark,
                           to: dir.appendingPathComponent("\(name)-\(look).png"))
            }
            func main(_ name: String, _ store: Store) throws {
                let window = SettingsLook.Front(contentRect: NSRect(x: 0, y: 0, width: 1180, height: 850),
                                                styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
                                                backing: .buffered, defer: false)
                let controller = NSHostingController(rootView: MainView(store: store).environment(\.colorScheme, dark ? .dark : .light))
                controller.sceneBridgingOptions = [.toolbars, .title]
                window.contentViewController = controller
                window.toolbarStyle = .unified
                window.backgroundColor = .windowBackgroundColor
                window.setContentSize(NSSize(width: 1180, height: 850))
                defer { window.close() }
                // There is no desktop behind an offscreen window. Make its sidebar material sample the window.
                func makeMaterialLocal(_ view: NSView) {
                    if let material = view as? NSVisualEffectView {
                        material.blendingMode = .withinWindow
                        material.state = .active
                    }
                    view.subviews.forEach(makeMaterialLocal)
                }
                RunLoop.main.run(until: Date().addingTimeInterval(0.25))
                if let frame = window.contentView?.superview { makeMaterialLocal(frame) }
                try SettingsLook.save(window, dark, dir.appendingPathComponent("\(name)-\(look).png"))
            }
            try main("activity-notifications", store)
            for name in ["missed", "rule", "failed"] {
                store.history.feed.openID = ids[name]
                try main("activity-\(name)", store)
            }
            for width in [300, 560] {
                store.history.feed.openID = ids["missed"]
                try save("notification-column-\(width)", ActivityView(store: store, query: .constant(""), selection: .constant(nil)),
                         width: CGFloat(width), height: 760)
            }

            store.history.feed.openID = nil
            store.selection = SidebarItem(scope: .account(emptyAccount), filter: .needsMe, activity: true)
            try main("activity-filtered", store)
            let empty = historyFixture(populated: false).0
            try main("activity-empty", empty)

            let tracking = PDPane {
                PDGroup("Tracking", caption: "Activity, in the window's sidebar, lists every event and run, at most 5000, and every notification with what happened to it.") {
                    PDPicker("Keep merged and closed pull requests for", selection: .constant(7)) { Text("7 days").tag(7) }
                    NoticeDaysSetting(title: "Keep activity for", days: 7, countOlder: { _ in 2 }, apply: { _ in nil })
                        .disabled(true)
                    NoticeDaysQuestion(change: .init(days: 7, count: 2), cancel: {}, confirm: {})
                }
            }.environment(\.pdTheme, Theme.look)
            try save("settings-keep-activity", tracking, width: 650, height: 270)
        }
    }

    private func historyFixture(populated: Bool = true) -> (Store, [String: UUID], UUID) {
        let login = Account(login: "octocat", label: "Personal")
        let other = Account(login: "garden-bot", label: "Work")
        let state = StateStore(url: nil)
        let panels = NotificationPanels()
        panels.present = { _ in }
        var settings = AppSettings()
        settings.playSound = false
        let store = Store(state: state, accounts: [login, other], settings: settings, persist: false, panels: panels)
        store.selection = SidebarItem(scope: .all, filter: .needsMe, activity: true)
        store.activityFilter = .notifications
        guard populated else { return (store, [:], other.id) }

        let now = Date()
        let cases: [(String, String, EventKind, [NoticeStep])] = [
            ("showing", "Group widget checks by package", .reviewRequested, []),
            ("missed", "Keep snapshots when the widget cache is rebuilt", .reviewRequested,
             [NoticeStep(at: now.addingTimeInterval(-300), what: .notShown, who: .app, code: "paused")]),
            ("rule", "Run the build on the new fixture set", .reviewRequested,
             [NoticeStep(at: now.addingTimeInterval(-1200), what: .shown, who: .app),
              NoticeStep(at: now.addingTimeInterval(-1150), what: .runStarted, who: .rule, code: "resume", name: "Review widget changes")]),
            ("failed", "Repair the weekly cache job", .ciFailed,
             [NoticeStep(at: now.addingTimeInterval(-1800), what: .shown, who: .app),
              NoticeStep(at: now.addingTimeInterval(-1770), what: .runFailed, who: .rule, code: "folder", name: "Check widget builds")]),
            ("snoozed", "Add an example widget configuration", .comment,
             [NoticeStep(at: now.addingTimeInterval(-2400), what: .shown, who: .app),
              NoticeStep(at: now.addingTimeInterval(-2390), what: .snoozed, who: .you, until: now.addingTimeInterval(3600))]),
            ("quiet", "Simplify the widget settings", .mentioned,
             [NoticeStep(at: now.addingTimeInterval(-2700), what: .notShown, who: .app, code: "muted")])
        ]
        store.mutateAutomationFile { file in
            file.enabled = true
            file.handler.enabled = true
            file.automations = [Automation(name: "Review widget changes", kinds: [.reviewRequested], workingDirectory: "")]
        }
        var ids: [String: UUID] = [:]
        for (offset, example) in cases.enumerated() {
            let (name, title, kind, steps) = example
            var pr = TrackedPR(id: "PR_\(12 + offset)", accountID: login.id, firstTrackedAt: now)
            pr.repo = "octo-org/widgets"
            pr.number = 12 + offset
            pr.title = title
            pr.authorLogin = "octocat"
            pr.url = URL(string: "https://github.com/\(pr.repo)/pull/\(pr.number)")!
            pr.roles = [.reviewRequested, .author]
            pr.muted = name == "quiet"
            let event = PREvent(id: "event-\(name)", prID: pr.id, kind: kind, actor: "octocat", at: steps.first?.at ?? now,
                                summary: "Fixture only", url: nil, isOwn: false)
            pr.events = [event]
            store.mutate { $0.prs[pr.id] = pr }
            if steps.isEmpty {
                store.show([event])
            } else {
                let id = UUID()
                ids[name] = id
                var entry = PullNotices.entry(id: id, pr: pr, events: [event], panelTitle: { $0.panelTitle })
                entry.steps = steps
                store.history.file.beginNow(entry)
            }
        }
        return (store, ids, other.id)
    }
}
