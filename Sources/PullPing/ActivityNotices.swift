import AppKit
import PadinaDesignSystem
import SwiftUI

/// Projects current app state into history buttons. Building this view reads state; only a checked click can change it.
@MainActor
enum ActivityNotices {
    static func app(_ store: Store) -> NoticeHistoryApp {
        NoticeHistoryApp(live: { live($0, store: store) }, words: PullNotices.words, icon: icon,
                         retention: { "Kept on this Mac for \($0) \($0 == 1 ? "day" : "days")" })
    }

    /// The sidebar's account and the Repository choice, looked up once for the whole list.
    static func shows(_ store: Store) -> (NoticeEntry) -> Bool {
        let scope = store.listSelection.scope, repo = store.activeRepo(store.repoFilter, scope)
        return { entry in
            if case .account(let account) = scope, entry.refs["account"].flatMap(UUID.init(uuidString:)) != account { return false }
            return repo.map { RepoFilter.matches(repository(entry), $0) } ?? true
        }
    }

    static func live(_ entry: NoticeEntry, store: Store) -> NoticeLive {
        var result = buttons(entry, store: store)
        // The kit asks again at click time. Also re-create the exact button or menu choice here before executing it.
        func checked(_ buttonID: String, _ choiceID: String? = nil) {
            let feed = store.history.feed
            guard feed.loading || feed.loaded.entries.contains(where: { $0.id == entry.id }) else { return }
            store.reload()  // a check of GitHub or a command may have changed it since the list was drawn
            func refused() { store.history.step(entry.id, NoticeStep(what: .interrupted, who: .app, code: "refused")) }
            guard let button = buttons(entry, store: store).buttons.first(where: { $0.id == buttonID }), !button.disabled else { return refused() }
            let action: (@MainActor () -> Void)?
            var name: String? = button.title
            if let choiceID {
                action = button.menu?.first { $0.id == choiceID && !$0.disabled }?.run
                name = nil  // the agent menu names its own
            } else {
                action = button.run
            }
            guard let action else { return refused() }
            store.history.withNotice(entry.id, inHistory: true, name: name, action)
        }
        result.buttons = result.buttons.map { button in
            if let menu = button.menu {
                return NoticeButton(id: button.id, title: button.title, symbol: button.symbol, tip: button.tip,
                                    prominent: button.prominent, disabled: button.disabled, menu: menu.map { choice in
                    NoticeButton.MenuItem(id: choice.id, title: choice.title, symbol: choice.symbol, disabled: choice.disabled) {
                        checked(button.id, choice.id)
                    }
                })
            }
            return NoticeButton(id: button.id, title: button.title, symbol: button.symbol, tip: button.tip,
                                prominent: button.prominent, disabled: button.disabled) { checked(button.id) }
        }
        return result
    }

    private static func buttons(_ entry: NoticeEntry, store: Store) -> NoticeLive {
        let pr = entry.refs["item"].flatMap { store.tracked.prs[$0] }
        switch entry.kind {
        case "pull", "issue", "discussion":
            return item(entry, pr: pr, store: store)
        default:
            return note(entry, pr: pr, store: store)
        }
    }

    private static func item(_ entry: NoticeEntry, pr: TrackedPR?, store: Store) -> NoticeLive {
        guard let pr else {
            return NoticeLive(buttons: address(entry).map { [plainOpen($0, entry: entry, store: store)] } ?? [],
                              why: "PullPing no longer tracks it.")
        }

        let known = store.history.known(entry)
        let row = store.panels.visible(notice: entry.id)
        let current = store.panels.model(showing: pr.id)
        let otherRow = current.map { $0.notice != entry.id } ?? false
        // On screen, everything is the pop-up's own; only an entry that has left it can be older than the item.
        let newer = row == nil && PullNotices.newerNews(than: known, last: entry.refs["last"], on: pr)
        let canChange = !newer && !otherRow
        var knownEvents = pr.events.filter { known.contains(PopupHistory.key($0)) }
        // A review reminder is stored nowhere, so it is made again while the review is still asked for.
        if row == nil, knownEvents.isEmpty, !newer, entry.refs["reminder"] != nil, Reminders.reason(pr) != nil {
            knownEvents = [Reminders.event(for: pr, now: entry.lastShown ?? store.now)]
        }
        let events = row?.events ?? knownEvents
        let event = row.map { Notify.lead($0.events, pr: pr)?.event } ?? knownEvents.last
        let handlerEvent = store.handler.handlerEvent(in: events, on: pr) ?? event
        let running = row?.run.flatMap { $0.phase == .running || $0.phase == .starting ? $0.text : nil }
            ?? store.agentStep(pr).flatMap { $0.state == .running ? $0.line ?? $0.words : nil }
        let delayed = row?.starts ?? store.startsLine(pr.id, matching: known)
        let file = store.automationFile
        let waits = file.waitingRuns.contains { $0.event.prID == pr.id } || file.stackRuns.contains { $0.event.prID == pr.id }
            || file.queuedRuns.contains { $0.event.prID == pr.id && $0.delay == nil }
            || file.deliveries.contains {
                if case .waiting = $0.state { return $0.prID == pr.id && !store.clickedDeliveries.contains($0.key) }
                return false
            }

        let model: PanelModel
        if let row {
            model = row
        } else {
            var actions: [PanelAction] = []
            if !otherRow, running == nil, !waits, delayed == nil, !events.isEmpty {
                let offers = offers(pr, events: events, store: store)
                actions = store.agentButtons(pr, events: events, offers: offers, now: store.now, search: false).actions
            }
            model = PanelModel(pr: pr, events: events, alert: false, account: nil, actions: actions)
            model.notice = entry.id
        }

        let showAgent = !otherRow && running == nil && (row != nil || !waits && delayed == nil)
        let canQuiet = canChange && !pr.hidden && !pr.muted
        let snooze: (Snooze?) -> Void = { store.snoozePopup(pr.id, $0, events: events, notice: entry.id) }
        let mute = { store.setMuted([pr.id], true) }
        let open: () -> Void = {
            if canChange { store.open(pr.id) }
            else { plainOpen(pr.url, entry: entry, store: store).run?() }
        }
        let controls = NotificationContent.itemButtons(model, event: event, store: store, onOpen: open, onSnooze: snooze, onMute: mute,
                                                       onDismissItem: { store.setDismissed([pr.id], true) }, onDismiss: {
            if row != nil { store.panels.dismiss(prID: pr.id, reason: nil, expected: entry.id) }
        }, presentAgentMenu: { _ in false })
        let prominent = [.missed, .failed, .showing].contains(entry.outcome(showing: row != nil))
        var buttons = ([controls.primary] + controls.actions).compactMap { control -> NoticeButton? in
            switch control.id {
            case "open": return map(control.action, id: control.id, prominent: prominent)
            case "dismiss": return canQuiet ? map(control.action, id: control.id, prominent: false) : nil
            case "snooze":
                guard canQuiet, !events.isEmpty else { return nil }
                var choices = Snooze.allCases.enumerated().map { (choice: (offset: Int, element: Snooze)) -> NoticeButton.MenuItem in
                    NoticeButton.MenuItem(id: String(choice.offset), title: choice.element.menuTitle) { snooze(choice.element) }
                }
                if row != nil {
                    choices += [
                        NoticeButton.MenuItem(id: "change", title: "When it changes (next update only)") { snooze(nil) },
                        NoticeButton.MenuItem(id: "mute", title: "Mute this \(pr.noun)…", run: mute)
                    ]
                }
                return NoticeButton(id: control.id, title: control.action.title, symbol: control.action.symbol, tip: control.action.tip, menu: choices)
            case "copy": return event == nil ? nil : map(control.action, id: control.id, prominent: false)
            case "agent":
                return showAgent ? agentMenu(pr, event: handlerEvent, events: events, store: store) : nil
            // One id per action: New Session and Handle with Agent share the button's own.
            default: return showAgent ? map(control.action, id: "\(control.id)-\(control.action.title)", prominent: prominent) : nil
            }
        }

        if !buttons.contains(where: { $0.id == "copy" }), let event {
            let copied = store.copiedForAgent == pr.id
            buttons.append(NoticeButton(id: "copy", title: AgentCopy.title(copied), symbol: AgentCopy.symbol(copied), tip: AgentCopy.tip) {
                store.copyForAgent(pr.id, event: event)
            })
        }
        if row == nil, canQuiet {
            buttons.append(NoticeButton(id: "mute", title: "Mute", symbol: "bell.slash", run: mute))
        }
        if !otherRow, running == nil, let delayed {
            let actions = NotificationContent.progressButtons(delayed.actions)
            buttons = actions.enumerated().compactMap { (choice: (offset: Int, element: PDNoticeAction)) -> NoticeButton? in
                map(choice.element, id: "delay-\(delayed.line.id)-\(choice.offset)", prominent: false)
            } + buttons
        }
        if showAgent, let row {
            let extra = row.actions.filter { $0.menu == nil }.dropFirst(2)
            for action in extra {
                buttons.append(NoticeButton(id: "run-\(action.id)-\(action.title)", title: action.title, symbol: action.symbol ?? "play.fill",
                                            tip: action.help ?? NotificationContent.runHelp(action.title)) {
                    row.actions.removeAll { $0.id == action.id }
                    action.run()
                    if !store.panels.showsRun(pr.id) { store.panels.dismiss(prID: pr.id, reason: nil, expected: entry.id) }
                })
            }
        }

        // Keep Open and Snooze reachable at the window's minimum column width. The quiet twin remains in More.
        let lead = buttons.first { $0.id.hasPrefix("run-") || $0.id.hasPrefix("delay-") }
        let front = [lead, buttons.first { $0.id == "open" }, buttons.first { $0.id == "snooze" }].compactMap { $0 }
        let frontIDs = Set(front.map(\.id))
        buttons = front + buttons.filter { !frontIDs.contains($0.id) }

        let why: String?
        if otherRow { why = "Newer news on it is on screen." }
        else if let running { why = running }
        else if row == nil, waits, delayed == nil { why = "It waits for an automatic run." }
        else if newer { why = "Something newer happened on it." }
        else if pr.state == .merged { why = "It was merged." }
        else if pr.state == .closed { why = "It was closed." }
        else { why = nil }
        return NoticeLive(buttons: buttons, why: why, showing: row != nil,
                          currentFailure: entry.outcomeStep?.what == .runFailed && canChange && running == nil)
    }

    private static func offers(_ pr: TrackedPR, events: [PREvent], store: Store) -> [AutomationMatcher.Match] {
        var item = pr
        item.muted = false
        item.hidden = false
        item.snoozedUntil = nil
        let file = store.automationFile
        return AutomationMatcher.plan(events: events, prs: [item.id: item], automations: file.automations, runs: file.runs,
                                      settingsEnabled: file.enabled, paused: false, accounts: store.accounts, now: store.now,
                                      sessions: file.sessions, background: file.background.enabled).offers
    }

    private static func agentMenu(_ pr: TrackedPR, event: PREvent?, events: [PREvent], store: Store) -> NoticeButton? {
        let sections = store.handlerSections(pr)
        let items = sections.flatMap { section in
            section.items.map { item in
                let title = section.title.map { "\($0): \(item.title)" } ?? item.title
                return NoticeButton.MenuItem(id: "\(item.choice)|\(item.focus.rawValue)", title: title) {
                    store.history.withNotice(store.history.clicked, name: item.plainTitle) {
                        store.perform(item.choice, prID: pr.id, event: event, scenario: Scenario.derive(events: events, pr: pr), focus: item.focus)
                    }
                }
            }
        }
        return items.isEmpty ? nil : NoticeButton(id: "agent", title: "Agent", symbol: "chevron.down", tip: "More agent choices", menu: items)
    }

    private static func note(_ entry: NoticeEntry, pr: TrackedPR?, store: Store) -> NoticeLive {
        let row = store.panels.visible(notice: entry.id)
        let refs = row?.noticeDetails?.refs ?? entry.refs
        var actions: [PanelAction] = []
        var why: String?
        let file = store.automationFile
        let rule = refs["rule"].flatMap(UUID.init(uuidString:)).flatMap { id in
            id == Automation.handlerID ? file.handler : file.automations.first { $0.id == id }
        }
        switch entry.kind {
        case "limit", "failed":
            if let rule {
                if refs["event"] != nil, let pr, let event = pr.events.first(where: { PopupHistory.key($0) == refs["event"] }),
                   file.enabled, rule.enabled, AutomationMatcher.current(rule.id, in: file.automations, now: store.now) != nil,
                   (store.panels.model(showing: pr.id)?.events.contains(where: { $0.id == event.id }) ?? true),
                   !PullNotices.newerNews(than: [PopupHistory.key(event)], last: refs["last"], on: pr),
                   !file.runs.contains(where: { $0.automationID == rule.id && $0.prID == pr.id && $0.at >= (entry.steps.first?.at ?? .distantPast) }) {
                    actions.append(PanelAction(id: rule.id, title: "Run Anyway", run: {
                        store.run(rule, prID: pr.id, event: event, pastLimit: entry.kind == "limit")
                    }, symbol: "play.fill"))
                }
                actions.append(PanelAction(id: rule.id, title: "Open Settings", run: {
                    if refs["limit"]?.isEmpty == false { SettingsWindow.shared.showLimits() }
                    else {
                        if entry.kind == "limit" { SettingsWindow.shared.editing.toLimits = true }
                        SettingsWindow.shared.show(rule)
                    }
                }))
            } else if let run = refs["run"] {
                if file.runs.last(where: { $0.runID == run })?.sessionID != nil {
                    actions.append(PanelAction(id: Automation.backgroundID, title: "Open Session", run: {
                        store.openBackgroundSession(runID: run)
                    }, symbol: "terminal"))
                }
                actions.append(PanelAction(id: Automation.backgroundID, title: "Open Settings", run: {
                    SettingsWindow.shared.show(tab: "Automations")
                }))
            }
        case "delivery":
            if let delivery = file.deliveries.first(where: { $0.notice != nil && Store.historyDeliveryKey($0) == refs["delivery"] }) {
                actions = store.deliveryActions(delivery)
            } else { why = "It is settled." }
        case "draft":
            if let id = refs["run"], let draft = store.draft(id) {
                let run = file.runs.last { $0.runID == id }
                actions = store.draftActions(draft, run: run, id: UUID(uuidString: id) ?? Automation.backgroundID)
            } else { why = "The draft is gone: discarded, posted, or older than 7 days." }
        case "rule":
            if let rule {
                actions = [PanelAction(id: rule.id, title: "Open Settings", run: { SettingsWindow.shared.show(rule) })]
            }
        case "background":
            if file.background.enabled {
                actions = [PanelAction(id: Automation.backgroundID, title: "Open Settings", run: { SettingsWindow.shared.show(tab: "Automations") })]
            }
        case "session":
            if let pr, let found = store.foundSession(for: pr), Store.historySessionKey(found.sessionID) == refs["session"],
               !PullNotices.newerNews(than: [], last: refs["last"], on: pr) {
                actions = [
                    PanelAction(id: Automation.handlerResumeActionID, title: "Resume") { store.resumeFound(found, prID: pr.id, event: nil) },
                    PanelAction(id: Automation.handlerID, title: "New Session") { store.runHandler(prID: pr.id, mode: .new, event: nil) }
                ]
            }
        case "update":
            if store.persist, let version = refs["version"], Updates.notice.offeredVersion == version {
                return NoticeLive(buttons: [NoticeButton(id: "whatsNew", title: "What’s New…", symbol: "sparkles",
                                                        disabled: !Updates.notice.canCheck) { Updates.notice.showWhatsNew() }])
            }
        default: break
        }
        let observed = actions.map { action in
            PanelAction(id: action.id, title: action.title, run: {
                store.history.gesture(on: entry.id, store.history.gesture(.acted, "button", name: action.title))
                store.history.withNotice(entry.id, button: true, action.run)
            }, symbol: action.symbol, help: action.help)
        }
        let prominent = [.missed, .failed, .showing].contains(entry.outcome(showing: row != nil))
        var buttons = NotificationContent.noteButtons(observed) {
            if let row { store.panels.dismiss(prID: row.pr.id, reason: nil, expected: entry.id) }
        }.compactMap { map($0, id: "note-\($0.title)", prominent: prominent) }
        if let pr { buttons.append(plainOpen(pr.url, entry: entry, store: store)) }
        return NoticeLive(buttons: buttons, why: why, showing: row != nil,
                          currentFailure: entry.outcomeStep?.what == .runFailed && why == nil)
    }

    private static func map(_ action: PDNoticeAction, id: String, prominent: Bool) -> NoticeButton? {
        guard let run = action.run else { return nil }
        return NoticeButton(id: id, title: action.title, symbol: action.symbol, tip: action.tip,
                            prominent: action.prominent && prominent, disabled: action.disabled, run: run)
    }

    private static func plainOpen(_ url: URL, entry: NoticeEntry, store: Store) -> NoticeButton {
        NoticeButton(id: "open", title: "Open", symbol: "arrow.up.right.square", tip: "Open on GitHub") {
            store.openURL(url)
            store.history.gesture(on: entry.id, store.history.gesture(.acted, "opened"))
        }
    }

    private static func repository(_ entry: NoticeEntry) -> String {
        entry.refs["ref"]?.split(separator: "#").first.map(String.init) ?? ""
    }

    private static func address(_ entry: NoticeEntry) -> URL? {
        let repo = repository(entry)
        guard LaunchPlanner.isValidRepo(repo), let ref = entry.refs["ref"],
              let number = ref.split(separator: "#").last.flatMap({ Int($0) }), number > 0 else { return nil }
        let section = switch entry.kind { case "issue": "issues"; case "discussion": "discussions"; default: "pull" }
        return URL(string: "https://github.com/\(repo)/\(section)/\(number)")
    }

    private static func icon(_ kind: String) -> PDIcon {
        switch kind {
        case "pull": PDKind.pullRequest.icon
        case "issue": PDKind.issue.icon
        case "discussion": PDKind.discussion.icon
        case "limit": "gauge.with.dots.needle.50percent"
        case "failed": "exclamationmark.triangle"
        case "rule": "bolt"
        case "background": "gearshape"
        case "session": "terminal"
        case "delivery": "paperplane"
        case "draft": "doc.text"
        case "update": "arrow.down.circle"
        default: "bell"
        }
    }
}

extension Store {
    func countActivityOlder(_ days: Int) -> Int? {
        let now = Date()
        guard let notices = history.file.count(olderThanDays: days, now: now) else { return nil }
        let cutoff = now.addingTimeInterval(-Double(days) * 86_400)
        let rows = activityLog.url.map(ActivityLog.read) ?? activity
        return notices + rows.filter { $0.kind != .action && $0.at < cutoff }.count
    }

    func keepActivity(_ days: Int) -> String? {
        if days < settings.activityDays {
            do { _ = try history.file.trim(days: days) }
            catch { return "Could not trim notification history. \(error.localizedDescription)" }
        }
        settings.activityDays = days
        compactActivity()
        return nil
    }
}
