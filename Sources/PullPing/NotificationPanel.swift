import AppKit
import PadinaDesignSystem
import PullPingCore
import SwiftUI

/// A Run button on a panel: an automation in ask mode, or Handle with Agent.
struct PanelAction {
    let id: UUID  // the automation (Handle with Agent: `Automation.handlerID` / `handlerResumeActionID` / `handlerMenuActionID`)
    let title: String
    let run: @MainActor () -> Void
    /// Set: the same run, opened without showing its session (`OpenFocus.keep`); the pop-up adds an icon button for it beside
    /// its first run button. nil where it can't (a custom command target, Go to Session, a background run).
    // Before `menu`: a trailing closure after `run:` still means the menu.
    var quiet: (@MainActor () -> Void)? = nil
    /// Set: an icon-only chevron that pops this menu up (Handle with Agent's other choices); `title` is its label.
    var menu: (@MainActor () -> NSMenu)? = nil
    /// A note's button symbol; nil = a gear (Open Settings). On a second run button: nil = a plus (New Session).
    var symbol: String? = nil
    /// false: a button that does not keep its pop-up open the way an offer to answer does.
    var keepsOpen = true
    /// The tooltip: which agent, where, and whether it resumes or starts new; nil = `NotificationContent.runHelp`.
    var help: String? = nil
}

/// A run PullPing started, or failed to start, on a pull request: its pop-up (or group row) shows this line instead of its
/// buttons. Running, it goes `NotificationPanels.runDismissSeconds` later; a failure stays until closed.
struct RunLine: Equatable {
    /// `waiting`: its rule's delay is not over (`PanelModel.starts`); this one keeps the buttons.
    enum Phase: Equatable { case waiting, starting, running, failed }
    var phase: Phase
    var text: String
    /// One line per update: a later line cancels an earlier one's dismissal.
    var id = UUID()

    var progress: PDNotice.Progress {
        let phase: PDNotice.Progress.Phase = switch self.phase {
        case .waiting: .waiting
        case .starting: .starting
        case .running: .running
        case .failed: .failed
        }
        return .init(phase, text, symbol: "apple.terminal")
    }
}

/// What one panel shows; coalescing updates it in place.
@MainActor @Observable final class PanelModel {
    var pr: TrackedPR
    var notice = UUID()
    var noticeDetails: PopupHistory.Note?
    var events: [PREvent]
    var alert: Bool
    var account: String?
    var actions: [PanelAction]
    /// A note panel instead of a pull request's (`pr` is then a placeholder): its title, text and `actions`.
    var note: (title: String, text: String)?
    /// Settings › Pop-ups, resolved once when the panel appears (`NotificationPanels.add`).
    var style = AlertStyle.island
    /// A Capsule or Island kept open: the pin, or an automation offer to answer.
    var pinned = false
    /// The group block's items, newest first (each a pull request's or a note's model, as its own panel would have it).
    var rows: [PanelModel] = []
    /// The group block's open rows and room (Settings › Pop-ups › Updates in a group).
    let block = PDNoticeBlock()
    /// The account's login: "@login" is highlighted in the quote.
    var me: String?
    /// Snoozed from the pop-up and back: when it was snoozed ("⏰ Snoozed 1 h ago").
    var snoozedAt: Date?
    /// A run on it started or failed: shown instead of the buttons (`NotificationPanels.setRun`).
    var run: RunLine?
    /// An automatic run that has not started, and what it waits for: the "Next:" line.
    var waiting: String?
    /// "Starts at 14:30 · Review" with Run Now and Cancel: a rule that waits before it starts (`Store.startsLine`).
    var starts: (line: RunLine, actions: [PanelAction])?

    init(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, actions: [PanelAction] = []) {
        self.pr = pr; self.events = events; self.alert = alert; self.account = account; self.actions = actions
    }
}

/// The design system's shape for a saved style. Its window is fixed for its life and transparent around the card; never set
/// `ignoresMouseEvents`: even `false` would make the empty area block clicks.
extension AlertStyle {
    var notice: PDNoticeStyle {
        switch self {
        case .hairline: .hairline
        case .capsule: .capsule
        case .island: .island
        case .digest: .group
        }
    }
    var inset: CGFloat { notice.inset }
    var panelSize: CGSize { notice.windowSize }
}

/// Custom chrome on purpose (PRN-5): a notification must not take focus or activate the app, and
/// `UNUserNotificationCenter` would need a permission prompt. Never key (no `canBecomeKey` override), so
/// typing in another app can never act on a panel; every action also lives in the status panel and menus.

/// One panel top-right, never more: a lone pop-up in its case's style, or, from the second item on, the group block (one card,
/// a row per item, newest first). Nothing ever moves another window; while the pointer is on the pop-up, changes that would
/// move its rows wait until it leaves (`held`).
@MainActor
final class NotificationPanels {
    static let shared = NotificationPanels()
    /// Set once at launch.
    weak var store: Store?
    var present: (NSPanel) -> Void = { $0.orderFrontRegardless() }
    var chooseScreen: () -> NSScreen? = { NotificationPanels.screenUnderMouse() }
    /// The store while it starts, before it is `store`: its first notes are recorded too, and look as ever.
    weak var starting: Store?
    private var history: PopupHistory? { (store ?? starting)?.history }

    private final class Entry {
        let prID: String  // an item's id, `previewID` or `digestID`
        let panel: PopupMovePanel
        let move: PopupMove
        let screenNumber: NSNumber?
        let model: PanelModel
        var autoHide: Int
        /// The pointer is on it: the hide timer waits for it to leave (a row dropped or joined mid-read restarts nothing).
        var hovering = false
        /// Where the pointer is: the pop-up, or its menu (`PDFloatPanels`); `hovering` is either.
        var onPopup = false, onChild = false
        var hide: Task<Void, Never>?
        /// Changes that arrived while the pointer was on it: they would move or resize what it points at, so they wait for it
        /// to leave (`held`).
        var pending: [(run: () -> Void, discard: () -> Void)] = []
        init(prID: String, panel: PopupMovePanel, model: PanelModel, autoHide: Int, move: PopupMove, screen: NSScreen) {
            self.prID = prID; self.panel = panel; self.model = model; self.autoHide = autoHide
            self.move = move
            screenNumber = screen.deviceDescription[NotificationPanels.screenKey] as? NSNumber
        }
    }

    /// The panel on screen.
    private var current: Entry?
    /// A real pop-up set aside while Settings' Preview has the screen: back when the preview closes or anything new arrives
    /// (a made-up pop-up never hides a real one).
    private var parked: Entry?
    private var nextAnnouncement = Date.distantPast
    /// A button on the pop-up is running: what it changes (its row goes) applies at once, pointer or not.
    private var acting = false
    /// Run lines by pull request, for a pop-up that comes after its run started (an automatic run starts before its pop-up shows).
    private var runs: [String: RunLine] = [:]
    static let runDismissSeconds = 5
    /// Tooltips and the Snooze menu of the pop-up on screen.
    private let floats = PDFloatPanels()
    private static let screenKey = NSDeviceDescriptionKey("NSScreenNumber")

    init() {
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                if let entry = self?.current { self?.relayout(entry) }
                if let entry = self?.parked { self?.relayout(entry) }
            }
        }
    }

    private static let margin: CGFloat = 12
    private static let handlerIDs: Set<UUID> = [Automation.handlerID, Automation.handlerResumeActionID, Automation.handlerMenuActionID]
    /// Settings › Pop-ups' Preview panel.
    static let previewID = "preview"
    static let digestID = "digest"

    /// Where a new item goes, by what is on screen (`shown`: its id; the preview steps aside first): nothing, a lone item
    /// (the two fold into a new group block) or the block (it joins). Notes count like pull requests.
    enum Placement: Equatable { case own, newDigest, intoDigest }
    static func placement(shown: String?) -> Placement {
        switch shown {
        case nil, previewID: .own
        case digestID: .intoDigest
        default: .newDigest
        }
    }

    /// A panel about one pull request: not a note, the preview or the group block.
    static func isItemPanel(_ prID: String, note: Bool) -> Bool { prID != previewID && prID != digestID && !note }

    /// An offer to answer: a Run button (Handle with Agent's buttons don't count).
    static func hasOffer(_ model: PanelModel) -> Bool { model.actions.contains { $0.keepsOpen && !handlerIDs.contains($0.id) } }

    /// A group row that starts open, like its lone panel would be: a note, an offer to answer, or a fix (changes requested,
    /// CI failed, conflicts).
    static func isUrgent(_ model: PanelModel) -> Bool {
        model.note != nil || model.run != nil || hasOffer(model) || Notify.popupCase(model.events, pr: model.pr) == .fix
    }

    /// A panel the hide timer leaves alone: an alert, a pinned one, or a block holding an alert or an offer to answer among the
    /// rows it shows (its Run button would go before it can be used; a lone panel with an offer starts pinned).
    static func staysUp(_ model: PanelModel) -> Bool {
        model.alert || model.pinned || model.rows.prefix(PDNoticeBlock.maxRows).contains { $0.alert || hasOffer($0) || $0.run?.phase == .failed }
    }

    /// Whether a change waits for the pointer to leave: it does while the pointer is on the pop-up, unless one of the pop-up's
    /// own buttons made it.
    static func holds(hovering: Bool, acting: Bool) -> Bool { hovering && !acting }

    /// The entry an item would be in: the real one a preview set aside, or the one on screen.
    private func entry(for prID: String) -> Entry? { prID != Self.previewID && isPreviewShowing ? parked : current }

    /// The model showing `prID`: the lone panel or a block row.
    func model(showing prID: String) -> PanelModel? {
        guard let entry = entry(for: prID) else { return nil }
        return entry.prID == prID ? entry.model : entry.model.rows.first { $0.pr.id == prID }
    }

    /// Parked rows still have an identity, but are not showing in history.
    func visible(notice: UUID) -> PanelModel? {
        guard let entry = current, !isPreviewShowing else { return nil }
        let rows = entry.model.rows.isEmpty ? [entry.model] : entry.model.rows
        return rows.first { $0.notice == notice }
    }

    private func steps(_ model: PanelModel, _ step: NoticeStep) {
        for row in model.rows.isEmpty ? [model] : model.rows {
            if row.pr.id != Self.previewID, !row.pr.id.hasPrefix("note:") || row.noticeDetails != nil {
                history?.step(row.notice, step)
            }
        }
    }

    func setHovering(_ hovering: Bool) {
        if let current { hover(current, popup: hovering) }
    }

    /// Queues `change` on the panel on screen while the pointer is on it (`holds`); true when queued.
    private func held(_ change: @escaping () -> Void, discard: @escaping () -> Void = {}) -> Bool {
        guard let entry = current, Self.holds(hovering: entry.hovering, acting: acting) else { return false }
        let wasEmpty = entry.pending.isEmpty
        entry.pending.append((change, discard))
        if wasEmpty { deferFlushAfterDrag(entry) }
        return true
    }

    // A lost hover exit must not hold news back forever.
    private func deferFlushAfterDrag(_ entry: Entry) {
        guard !entry.pending.isEmpty, !entry.move.isDragging else { return }
        Task { [weak self, weak entry] in
            try? await Task.sleep(for: .seconds(Self.holdLimit))
            guard let self, let entry, self.current === entry, !entry.move.isDragging else { return }
            self.flush(entry)
        }
    }

    static let holdLimit = 10

    /// Runs what waited for the pointer, in order.
    private func flush(_ entry: Entry) {
        let pending = entry.pending
        entry.pending = []
        let wasHovering = entry.hovering
        entry.hovering = false  // replayed changes apply now, not queue again
        pending.forEach { $0.run() }
        if current === entry {
            entry.hovering = wasHovering
            if wasHovering { entry.hide?.cancel() }  // a replay's hide timer must not close it under the pointer
        }
    }

    /// Runs a pop-up button's action: the row it closes goes at once.
    private func act(_ run: () -> Void) {
        acting = true
        defer { acting = false }
        run()
    }
    private(set) var lastPreviewCase = PopupCase.review
    private(set) var isDigestPreview = false
    var isPreviewShowing: Bool { current?.prID == Self.previewID }

    /// `actions`: Run and Handle with Agent buttons, offers first.
    /// `snoozedAt`: a pop-up snoozed from the pop-up coming back (`Store.tick`).
    func show(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, autoHide: Int, actions: [PanelAction] = [], snoozedAt: Date? = nil,
              waiting: String? = nil, returning: UUID? = nil, ticket: PopupHistory.Ticket? = nil) {
        if held({ [weak self] in
            self?.show(pr: pr, events: events, alert: alert, account: account, autoHide: autoHide, actions: actions,
                       snoozedAt: snoozedAt, waiting: waiting, returning: returning, ticket: ticket)
        }, discard: { [weak self] in
            self?.history?.step(returning, NoticeStep(what: .closed, who: .you))  // it was coming back, and everything was closed
            ticket?.finish(nil)
        }) { return }
        endPreview()
        if let model = model(showing: pr.id) {
            // A reminder can have opened this item's row earlier in the tick. The returning news joins that row.
            if let returning, returning != model.notice {
                history?.step(returning, NoticeStep(what: .replaced, who: .app, code: "newer"))
            }
            let new = events.filter { event in !model.events.contains { $0.id == event.id } }
            if !new.isEmpty {
                history?.index(new, on: model.notice)
                history?.step(model.notice, NoticeStep(what: .joined, who: .app))
            }
            ticket?.finish(history?.enabled == true ? model.notice : nil, events: Set(events.map(PopupHistory.key)))
            model.pr = pr
            model.waiting = waiting
            model.starts = store?.startsLine(pr.id)
            model.snoozedAt = snoozedAt ?? model.snoozedAt
            // A new reminder replaces the old one: "still waiting" once, not a line per interval.
            if events.contains(where: { $0.kind == .reviewReminder }) { model.events.removeAll { $0.kind == .reviewReminder } }
            model.events += events.filter { new in !model.events.contains { $0.id == new.id } }
            // Handle with Agent's buttons are replaced as a set (a link may have appeared) and stay after the offers.
            if actions.contains(where: { Self.handlerIDs.contains($0.id) }) { model.actions.removeAll { Self.handlerIDs.contains($0.id) } }
            for new in actions {  // a newer offer of the same automation replaces the older one (its event)
                if let i = model.actions.firstIndex(where: { $0.id == new.id }) { model.actions[i] = new } else { model.actions.append(new) }
            }
            model.actions = model.actions.filter { !Self.handlerIDs.contains($0.id) } + model.actions.filter { Self.handlerIDs.contains($0.id) }
            model.alert = model.alert || alert
            if model.run?.phase == .failed { model.run = nil }  // news brings the buttons back
            if let line = runs[pr.id] { Self.apply(line, to: model) }
            if let block = current, block.prID == Self.digestID, let row = block.model.rows.firstIndex(where: { $0 === model }) {
                block.model.rows.insert(block.model.rows.remove(at: row), at: 0)  // newest first
                block.model.alert = block.model.alert || alert
                if self === Self.shared { SupportPrompt.shared.makeWay() }  // news keeps arriving: no support card right after it
            } else if !model.pinned, Self.hasOffer(model) {  // an offer to answer opens it
                model.pinned = true
            }
            scheduleHide(seconds: autoHide)
            announce(model)
            return
        }
        let model = PanelModel(pr: pr, events: events, alert: alert, account: account, actions: actions)
        model.notice = returning ?? ticket?.proposed ?? model.notice
        model.snoozedAt = snoozedAt
        model.waiting = waiting
        model.starts = store?.startsLine(pr.id)
        if let line = runs[pr.id] { Self.apply(line, to: model) }
        let shown = place(model, autoHide: autoHide)
        let step = NoticeStep(what: shown ? (returning == nil ? .shown : .shownAgain) : .notShown,
                              who: .app, code: shown ? nil : "screen")
        if returning != nil {
            if shown { history?.present(model.notice, pr: pr, events: events) } else { history?.step(model.notice, step) }
        } else {
            history?.beginItem(model.notice, pr: pr, events: events, step)
        }
        ticket?.finish(history?.enabled == true ? model.notice : nil, events: Set(events.map(PopupHistory.key)))
    }

    /// An alert that is not about a pull request, with its buttons (e.g. "a CLI change made this automation automatic"); a
    /// newer note with the same `id` replaces it in place. Beside anything else it is a row of the group block.
    func show(note: String, title: String, id key: UUID, actions: [PanelAction], history details: PopupHistory.Note?) {
        if held({ [weak self] in self?.show(note: note, title: title, id: key, actions: actions, history: details) }) { return }
        endPreview()
        let id = "note:\(key)"
        if let model = model(showing: id) {
            if let details {
                // Another delivery or limit in the same place is another entry, also under the same title.
                func about(_ note: PopupHistory.Note?) -> [String: String]? { note?.refs.filter { $0.key != "last" } }
                if (model.noticeDetails?.title ?? model.note?.title) != (details.title ?? title) || about(model.noticeDetails) != about(details) {
                    history?.step(model.notice, NoticeStep(what: .replaced, who: .app, code: "newer"))
                    model.notice = UUID()
                    recordNote(model.notice, details, title: title, shown: true)
                } else if model.note?.text != note {
                    history?.step(model.notice, NoticeStep(what: .joined, who: .app))
                }
            }
            model.noticeDetails = details
            (model.note, model.actions) = ((title, note), actions)
            announce(model)
            return
        }
        let model = PanelModel(pr: TrackedPR(id: id, accountID: key, firstTrackedAt: Date()), events: [], alert: true, account: nil, actions: actions)
        model.note = (title, note)
        model.noticeDetails = details
        let shown = place(model, autoHide: 0)
        if let details { recordNote(model.notice, details, title: title, shown: shown) }
    }

    private func recordNote(_ id: UUID, _ details: PopupHistory.Note, title: String, shown: Bool) {
        let entry = PullNotices.note(id: id, kind: details.kind, title: details.title ?? title,
                                     place: details.place, refs: details.refs)
        let step = NoticeStep(what: shown ? .shown : .notShown, who: .app, code: shown ? nil : "screen")
        if let failure = details.failure {
            history?.begin(entry, failure)
            history?.step(entry.id, step)
        } else {
            history?.begin(entry, step)
        }
    }

    /// A new item: its own panel, or a row of the group block (a lone panel on screen folds into a new block with it).
    private func place(_ model: PanelModel, autoHide: Int) -> Bool {
        model.me = store?.account(model.pr.accountID)?.login
        switch Self.placement(shown: current?.prID) {
        case .own:
            add(prID: model.pr.id, model, autoHide: autoHide)
        case .intoDigest:
            let block = current!.model
            block.rows.insert(model, at: 0)
            block.alert = block.alert || model.alert
            if self === Self.shared { SupportPrompt.shared.makeWay() }
            scheduleHide(seconds: autoHide)
            announce(block)
        case .newDigest:
            let lone = current!.model
            let block = PanelModel(pr: TrackedPR(id: Self.digestID, accountID: model.pr.accountID, firstTrackedAt: Date()), events: [],
                                   alert: model.alert || lone.alert, account: nil)
            block.rows = [model, lone]
            let move = current!.move
            remove()
            add(prID: Self.digestID, block, autoHide: autoHide, style: .digest, move: move)
        }
        Analytics.shown(model, style: current?.prID == Self.digestID ? .digest : model.style, offered: Self.hasOffer(model))
        return self.model(showing: model.pr.id) === model
    }

    /// Settings › Pop-ups: a made-up notification of `c` in `style`. It stays until closed and its buttons only close it. Never goes
    /// through Store (no sound, phone push or Activity entry). A real pop-up on screen steps aside until it closes.
    func showPreview(_ c: PopupCase, style: AlertStyle) {
        (lastPreviewCase, isDigestPreview) = (c, false)
        preview(PanelModel.sample(c), style: style)
    }

    /// Settings › Pop-ups: a made-up group block, like `showPreview`.
    func showDigestPreview() {
        isDigestPreview = true
        preview(PanelModel.sampleDigest(), style: .digest)
    }

    private func preview(_ model: PanelModel, style: AlertStyle) {
        if isPreviewShowing {
            let waiting = current?.pending ?? []  // real items that came while the old preview was pointed at
            current?.pending = []
            remove(restore: false, replay: false)
            add(prID: Self.previewID, model, autoHide: 0, style: style)
            current?.pending = waiting
            return
        } else if let real = current {
            real.hide?.cancel()
            floats.detach(real.panel)
            real.panel.popupMove = nil
            real.move.detach()
            real.onPopup = false
            real.onChild = false
            real.hovering = false
            real.panel.orderOut(nil)
            (parked, current) = (real, nil)
        }
        add(prID: Self.previewID, model, autoHide: 0, style: style)
    }

    /// The preview closes and the real pop-up it set aside comes back.
    private func endPreview() { if isPreviewShowing { remove() } }

    /// Handle with Agent's buttons on an open panel, swapped in place (a found session arrived); no panel, nothing.
    func replaceHandlerActions(prID: String, _ actions: [PanelAction]) {
        if held({ [weak self] in self?.replaceHandlerActions(prID: prID, actions) }) { return }
        // Only on a panel whose events show the handler (its kinds), as `Store.show` decides.
        guard let model = model(showing: prID), store?.handler.handlerEvent(in: model.events, on: model.pr) != nil else { return }
        model.actions = model.actions.filter { !Self.handlerIDs.contains($0.id) } + actions
    }

    /// A run's line on the pull request's pop-up or group row, now or when it shows: its buttons give way to `line` (not an
    /// offer's Run button: that one stays). Running, the pop-up (or row) goes `runDismissSeconds` after the run started, or
    /// when the pointer leaves; failed, it stays until closed. True when a pop-up shows it.
    /// Not held for the pointer: the click that started the run is usually still on it.
    /// `ticket`: whose run it is. One clicked in the history stays with that entry's own pop-up. `ends`: it goes on with a run
    /// whose "Starting…" still waits on the pull request, so that line ends with it.
    @discardableResult
    func setRun(prID: String, _ line: RunLine, for ticket: PopupHistory.Ticket? = nil, ends: Bool = false) -> Bool {
        let own = ticket?.fromHistory == true ? ticket?.id : nil
        let started = ends && line.phase != .starting ? runs[prID].flatMap { $0.phase == .starting ? $0 : nil } : nil
        if own == nil { runs[prID] = line.phase == .failed ? nil : line }  // a failure is about this pop-up, not a later one
        else if started != nil { runs[prID] = nil }
        let model = model(showing: prID).flatMap { own == nil || $0.notice == own || started != nil && $0.run == started ? $0 : nil }
        if let model, Self.apply(line, to: model), line.phase == .failed {
            entry(for: prID)?.hide?.cancel()
            AccessibilityNotification.Announcement(line.text).post()
        }
        if line.phase == .running {
            Task { [weak self] in
                try? await Task.sleep(for: .seconds(Self.runDismissSeconds))
                guard let self, own != nil || Self.dismissesRun(scheduled: line, now: self.runs[prID]) else { return }
                if own == nil { self.runs[prID] = nil }
                self.dismissRun(prID: prID, line)
            }
        }
        return model?.run == line
    }

    /// After every reload: the waiting lines on screen follow the file (cancelled, started, another delay). Not held for the pointer,
    /// which is usually on the button that did it.
    func refreshDelayed(from store: Store) {
        for model in [current, parked].compactMap({ $0?.model }).flatMap({ [$0] + $0.rows }) where Self.isItemPanel(model.pr.id, note: model.note != nil) {
            let new = store.startsLine(model.pr.id)
            if new?.line != model.starts?.line { model.starts = new }
        }
    }

    /// The timed end of a running line: the pop-up or row goes only while it still shows that line (rechecked after the pointer).
    private func dismissRun(prID: String, _ line: RunLine) {
        if held({ [weak self] in self?.dismissRun(prID: prID, line) }) { return }
        if model(showing: prID)?.run == line { dismiss(prID: prID, reason: nil) }
    }

    /// The run line on a pop-up: it opens (a Capsule or Island is pinned, a group row starts open) to show it. An offer to
    /// answer keeps its Run button: only a failure replaces it. True when applied.
    @discardableResult
    static func apply(_ line: RunLine, to model: PanelModel) -> Bool {
        guard line.phase == .failed || !hasOffer(model) else { return false }
        model.run = line
        model.pinned = true
        return true
    }

    /// A running line's timer ends it only if no newer line (a failure, another run) replaced it.
    static func dismissesRun(scheduled: RunLine, now: RunLine?) -> Bool { now == scheduled }

    /// The pull request's pop-up shows a run line: a button that started the run leaves it up.
    func showsRun(_ prID: String) -> Bool { model(showing: prID)?.run != nil }

    /// Drops an item's pop-up or block row. A preview on screen stays: the item goes from the pop-up it set aside.
    func dismiss(prID: String, reason: NoticeStep?, expected: UUID? = nil) {
        // Queued even when not shown yet: its `show` may be waiting for the pointer too.
        if entry(for: prID) === current, held({ [weak self] in self?.dismiss(prID: prID, reason: reason, expected: expected) }) { return }
        if let expected, model(showing: prID)?.notice != expected { return }
        guard let entry = entry(for: prID), entry.prID == prID || entry.model.rows.contains(where: { $0.pr.id == prID }) else { return }
        if let reason, let row = model(showing: prID) { history?.gesture(on: row.notice, reason) }
        Analytics.left(prID, .resolved)  // a button that caused it logged first
        let gone = entry.prID == prID || entry.model.rows.count == 1
        if !gone {
            // shortcut: a block down to one row stays a block (no shape change under the pointer) until it hides or is closed.
            let block = entry.model
            block.rows.removeAll { $0.pr.id == prID }
            block.alert = block.rows.contains { $0.alert }
            if entry === current { scheduleHide(seconds: entry.autoHide) }
        } else if entry === current {
            remove()
        } else {
            entry.pending.forEach { $0.discard() }
            entry.pending = []
            close(entry)
            parked = nil
        }
    }

    /// Everything goes, also what waited for the pointer.
    func dismissAll() {
        for entry in [current, parked].compactMap({ $0 }) {
            if entry.prID != Self.previewID { steps(entry.model, NoticeStep(what: .closed, who: .you)) }
            Analytics.left(entry.model, .closedAll)
        }
        remove(restore: false, replay: false)
        if let parked {
            parked.pending.forEach { $0.discard() }
            parked.pending = []
            close(parked)
        }
        parked = nil
    }

    /// After a poll: a panel that asked for my review keeps only what the refreshed item still asks (`Notify.stillAsking`), and
    /// goes when nothing is left (approved, request removed, merged, untracked); so does a panel whose item was merged or
    /// closed (a conflict or CI failure asks nothing then). Waits while a preview has the screen.
    func dropStaleReviews(_ prs: [String: TrackedPR]) {
        guard let current, !isPreviewShowing else { return }
        if held({ [weak self] in self?.dropStaleReviews(prs) }) { return }
        let reviewKinds: Set<EventKind> = [.reviewRequested, .reviewReminder, .newCommits, .reviewDismissed, .readyForReview]
        for model in [current.model] + current.model.rows {
            // Review asks only; a draft keeps its panel (it never waits on me, so the check would close it unread), and so does
            // one with an automation offer (its Run button would go before it can be used).
            let prID = model.pr.id
            guard Self.isItemPanel(prID, note: model.note != nil), prs[prID]?.isDraft != true, !Self.hasOffer(model),
                  model.events.contains(where: { reviewKinds.contains($0.kind) }) || prs[prID].map({ $0.state != .open }) == true
            else { continue }
            let left = prs[prID].map { Notify.stillAsking(model.events, pr: $0) } ?? []
            guard left.count < model.events.count else { continue }
            if left.isEmpty {
                let item = prs[prID]
                let code = item.map { $0.state == .merged ? "merged" : $0.state == .closed ? "closed" : "settled" } ?? "untracked"
                dismiss(prID: prID, reason: NoticeStep(what: .resolved, who: item == nil ? .app : .elsewhere, code: code))
                continue
            }
            model.pr = prs[prID]!
            model.events = left
            if store?.handler.handlerEvent(in: left, on: model.pr) == nil { model.actions.removeAll { Self.handlerIDs.contains($0.id) } }
        }
    }

    var isEmpty: Bool { current == nil }

    /// `style`: the preview's or the block's; otherwise Settings › Pop-ups for the panel's case.
    private func add(prID: String, _ model: PanelModel, autoHide: Int, style: AlertStyle? = nil, move existingMove: PopupMove? = nil) {
        let move = existingMove ?? PopupMove()
        let preview = prID == Self.previewID
        if !preview, self === Self.shared { SupportPrompt.shared.makeWay() }  // a new panel comes first: a support card on screen counts as a snooze
        guard let screen = chooseScreen() else { return }
        // shortcut: the style is resolved once; a stronger event coalescing in later changes the words, not the shape under the
        // pointer. Restyle on coalesce if a quiet Island that turned into a CI failure should grow.
        let c: PopupCase = model.note != nil ? .note : Notify.popupCase(model.events, pr: model.pr)
        model.style = style ?? store?.settings.alertStyle(for: c) ?? c.defaultStyle
        model.pinned = Self.hasOffer(model) || model.run != nil  // an offer to answer, or a run line, starts open
        model.block.always = store?.settings.groupRows == .alwaysExpanded
        let frame = Self.frame(model.style, in: screen.visibleFrame)
        model.block.room = frame.height - model.style.inset
        let panel = PopupMovePanel(contentRect: frame, styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false  // owned by `current`; avoids AppKit double release on close()
        panel.isFloatingPanel = true
        panel.level = .statusBar
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        panel.hasShadow = model.style.inset == 0  // Capsule, Island and the block draw their own shadow inside the transparent inset
        panel.backgroundColor = .clear
        panel.isOpaque = false
        let entry = Entry(prID: prID, panel: panel, model: model, autoHide: autoHide, move: move, screen: screen)
        let close: (NoticeStep?) -> Void = { [weak self, weak entry] reason in
            guard let self, let entry, self.current === entry else { return }
            if let reason, entry.prID != Self.previewID { self.steps(entry.model, reason) }
            Analytics.left(entry.model, .dismissed)
            self.remove()
        }
        let closed = { NoticeStep(what: .closed, who: .you) }
        let content = NotificationContent(
            model: model,
            onOpen: { [weak self] in
                guard let self, let store, !preview else { return close(nil) }
                if prID != Self.digestID { Analytics.left(prID, .open); act { store.open(prID) } } else { Analytics.left(model, .openApp); close(NoticeStep(what: .acted, who: .you, code: "openApp")); MainWindow.shared.show() }
            },
            onSnooze: { [weak self] option in if preview { close(nil) } else { self?.snooze(prID, option) } },
            onMute: { [weak self] in if preview { close(nil) } else { Analytics.left(prID, .mute); self?.act { self?.store?.setMuted([prID], true) } } },
            onDismissItem: { [weak self] in if preview { close(nil) } else { self?.dismissItem(prID) } },
            onDismiss: { close(closed()) },
            onAnswered: { close(nil) },
            openPR: { [weak self] id in if preview { close(nil) } else { Analytics.left(id, .open); self?.act { self?.store?.open(id) } } },
            dismissPR: { [weak self] id in if preview { close(nil) } else { Analytics.left(id, .dismissedRow); self?.act { self?.dismiss(prID: id, reason: closed()) } } },
            answerPR: { [weak self] id in if preview { close(nil) } else { Analytics.left(id, .dismissedRow); self?.act { self?.dismiss(prID: id, reason: nil) } } },
            snoozePR: { [weak self] id, option in if preview { close(nil) } else { self?.snooze(id, option) } },
            mutePR: { [weak self] id in if preview { close(nil) } else { Analytics.left(id, .mute); self?.act { self?.store?.setMuted([id], true) } } },
            dismissItem: { [weak self] id in if preview { close(nil) } else { self?.dismissItem(id) } },
            onHover: { [weak self, weak entry] hovering in
                guard let self, let entry else { return }
                self.hover(entry, popup: hovering)
            },
            onPin: { [weak self, weak entry] in
                guard let self, let entry, self.current === entry else { return }
                model.pinned.toggle()
                // Unpinned, the pointer is still on the pin: leaving the panel restarts the hide timer.
                if model.pinned { entry.hide?.cancel() }
            },
            store: preview ? nil : store ?? starting)
        let host = PDFirstMouseHostingView(rootView: content.environment(\.pdFloats, floats.floats))
        host.sizingOptions = []
        panel.contentView = host
        attachMove(entry)
        relayout(entry)
        panel.alphaValue = 0
        present(panel)
        current = entry
        attachFloats(entry)
        scheduleHide(seconds: autoHide)
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.25  // a fade only: no slide, so Reduce Motion needs no special case
            panel.animator().alphaValue = 1
        }
        announce(model)
    }

    /// The pointer moved onto or off the pop-up (`popup`) or its menu (`child`): on either, the hide timer and
    /// changes wait (`held`); off both, what arrived meanwhile comes, in order, and the timer restarts.
    private func hover(_ entry: Entry, popup: Bool? = nil, child: Bool? = nil) {
        guard current === entry else { return }
        if let popup { entry.onPopup = popup }
        if let child { entry.onChild = child }
        let hovering = entry.onPopup || entry.onChild || entry.move.isDragging
        guard hovering != entry.hovering else { return }
        entry.hovering = hovering
        if hovering { entry.hide?.cancel(); return }
        flush(entry)
        if current === entry { scheduleHide(seconds: entry.autoHide) }
    }

    private func attachMove(_ entry: Entry) {
        entry.panel.popupMove = entry.move
        entry.move.attach(to: entry.panel, card: { [model = entry.model] _ in Self.card(model.style) },
                          onDragChange: { [weak self, weak entry] _ in
            guard let self, let entry, self.current === entry, entry.panel.popupMove != nil else { return }
            self.relayout(entry)
            self.hover(entry)
            if !entry.move.isDragging { self.deferFlushAfterDrag(entry) }
        })
    }

    private func relayout(_ entry: Entry) {
        guard let screen = NSScreen.screens.first(where: { $0.deviceDescription[Self.screenKey] as? NSNumber == entry.screenNumber })
                ?? NSScreen.main else { return }
        let layout = Self.layout(entry.model.style, in: screen.visibleFrame, movedWith: entry.move)
        entry.model.block.room = layout.height - entry.model.style.inset
        entry.move.setFrame(layout, on: entry.panel)
    }

    static func card(_ style: AlertStyle) -> PopupMove.Card {
        .init(width: PDNoticeStyle.width, leftInset: style.inset)
    }

    static func layout(_ style: AlertStyle, in visible: NSRect, movedWith move: PopupMove) -> NSRect {
        var fallback = frame(style, in: visible)
        let card = card(style)
        let room = move.roomBelow(fallback.height - style.inset, card: card, bottomMargin: margin)
        // Keep a grabbable card even when there is little space below its dragged top.
        let height = max(60, min(style.panelSize.height, room + style.inset))
        fallback.origin.y = fallback.maxY - height
        fallback.size.height = height
        return move.placed(fallback, card: card)
    }

    private func attachFloats(_ entry: Entry) {
        floats.attach(entry.panel) { [weak self, weak entry] inside in
            guard let self, let entry else { return }
            self.hover(entry, child: inside)
        }
    }

    /// The pop-up's Snooze ⌄ for one item: a time hides it and brings the same pop-up back then; nil (When it changes) only
    /// hides it, the next update notifies as usual.
    private func snooze(_ prID: String, _ option: Snooze?) {
        let events = model(showing: prID)?.events ?? []
        Analytics.left(prID, .snooze, detail: option?.title ?? "When it changes")
        act { store?.snoozePopup(prID, option, events: events) }
    }

    private func dismissItem(_ prID: String) {
        Analytics.left(prID, .dismissItem)
        act { store?.setDismissed([prID], true) }
    }

    /// Banners hide after `seconds`; alerts stay. Hover cancels (see `onHover`).
    private func scheduleHide(seconds: Int) {
        guard let entry = current else { return }
        entry.hide?.cancel()
        if seconds > 0 { entry.autoHide = seconds }  // a note (0) joining a block keeps the block's banner timing
        guard !entry.hovering, !Self.staysUp(entry.model), entry.prID != Self.previewID else { return }
        let wait = entry.autoHide > 0 ? entry.autoHide : store?.settings.autoHideSeconds ?? 8
        entry.hide = Task { [weak self, weak entry] in
            try? await Task.sleep(for: .seconds(wait))
            guard !Task.isCancelled, let self, let entry, self.current === entry else { return }
            Analytics.left(entry.model, .autoHidden)
            self.steps(entry.model, NoticeStep(what: .timedOut, who: .app))
            self.remove()
        }
    }

    /// Closes the panel on screen; a closing preview brings back what it set aside (`restore`). What waited for the pointer
    /// then comes (`replay`).
    private func remove(restore: Bool = true, replay: Bool = true) {
        guard let entry = current else { return }
        current = nil
        close(entry)
        if restore, entry.prID == Self.previewID, let back = parked {
            parked = nil
            current = back
            attachMove(back)
            relayout(back)
            present(back.panel)
            attachFloats(back)
            scheduleHide(seconds: back.autoHide)
        }
        let pending = entry.pending
        entry.pending = []
        for change in pending { if replay { change.run() } else { change.discard() } }
    }

    private func close(_ entry: Entry) {
        entry.hide?.cancel()
        entry.panel.popupMove = nil
        entry.move.detach()
        floats.detach(entry.panel)
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.15
            entry.panel.animator().alphaValue = 0
        }, completionHandler: {
            // close, not orderOut: a hidden panel keeps its SwiftUI view alive (MeetAlert CPU leak).
            entry.panel.contentView = nil
            entry.panel.close()
        })
    }

    /// The panel is never key and the app never active, so VoiceOver gets an announcement (A11Y-6), ≤ 1 per 0.5 s. A block
    /// says how many it holds, then its newest row.
    private func announce(_ model: PanelModel) {
        let item = model.rows.first ?? model
        var text = item.note.map { "\($0.title). \($0.text)" }
            ?? "\(Notify.lead(item.events, pr: item.pr).map { $0.reason?.panelTitle ?? PopupText.kindTitle($0.event, pr: item.pr) } ?? "Update"): \(item.pr.repo) number \(item.pr.number), \(item.pr.title)"
        if !model.rows.isEmpty { text = "\(model.rows.count) updates. Newest: \(text)" }
        let at = max(Date(), nextAnnouncement)
        nextAnnouncement = at.addingTimeInterval(0.5)
        Task {
            try? await Task.sleep(for: .seconds(max(0, at.timeIntervalSinceNow)))
            AccessibilityNotification.Announcement(text).post()
        }
    }

    private static func screenUnderMouse() -> NSScreen? {
        let location = NSEvent.mouseLocation
        return NSScreen.screens.first { $0.frame.contains(location) } ?? NSScreen.main ?? NSScreen.screens.first
    }

    /// Top-right, the top edge `margin` under the visible frame's top; the height capped to the visible frame (the block then
    /// shows fewer rows). Fixed for the panel's life: a block row opening grows the card inside it, never the window.
    static func frame(_ style: AlertStyle, in visible: NSRect) -> NSRect {
        let size = style.panelSize
        let height = min(size.height, visible.height - 2 * margin)
        return NSRect(x: visible.maxX - margin - PDNoticeStyle.width - style.inset, y: visible.maxY - margin - height,
                      width: size.width, height: height)
    }
}

/// NSMenuItem that runs a closure.
final class ClosureMenuItem: NSMenuItem {
    private let run: () -> Void

    init(title: String, key: String = "", run: @escaping () -> Void) {
        self.run = run
        super.init(title: title, action: #selector(fire), keyEquivalent: key)
        target = self
    }

    required init(coder: NSCoder) { fatalError("unused") }

    @objc private func fire() { run() }
}


/// A notification panel: the design system's view (`PDNoticeView`) with this panel's content.
struct NotificationContent: View {
    let model: PanelModel
    let onOpen: () -> Void
    /// Snooze ⌄: a time, or nil for When it changes.
    let onSnooze: (Snooze?) -> Void
    let onMute: () -> Void
    /// Dismiss: the item leaves Needs Me, and this pop-up closes with it (`Store.setDismissed`).
    var onDismissItem: () -> Void = {}
    /// The ✕: only this pop-up goes.
    let onDismiss: () -> Void
    var onAnswered: (() -> Void)? = nil
    /// A block row: open its pull request, drop the row (after a Run, or its ✕), snooze or mute it.
    var openPR: (String) -> Void = { _ in }
    var dismissPR: (String) -> Void = { _ in }
    var answerPR: ((String) -> Void)? = nil
    var snoozePR: (String, Snooze?) -> Void = { _, _ in }
    var mutePR: (String) -> Void = { _ in }
    var dismissItem: (String) -> Void = { _ in }
    let onHover: (Bool) -> Void
    var onPin: () -> Void = {}
    /// Review renders and Guide pictures: a Capsule or Island drawn open, without hover.
    var forceExpanded = false
    var store: Store?
    var presentAgentMenu: (NSMenu) -> Bool = { $0.popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil) }

    var body: some View {
        PDNoticeView(content, style: model.style.notice, pinned: model.pinned, forceExpanded: forceExpanded, block: model.block,
                     onTap: model.note == nil && model.rows.isEmpty ? onOpen : nil, onDismiss: onDismiss, onPin: onPin, onHover: onHover)
    }

    /// The event that asks the most of me (`Notify.lead`): the panel's title, symbol and level, and its words.
    private var lead: (event: PREvent, reason: NeedReason?)? { Notify.lead(model.events, pr: model.pr) }
    /// Steps the sentence above them says already ("riley asked you to review").
    static let plainSteps: Set<String> = ["Review it", "Merge it", "Take a look"]

    /// "now", "4 min", "2 h", "3 d".
    // shortcut: set when the row is built, it doesn't tick; use a TimelineView if groups stay up for long.
    static func ago(_ date: Date, now: Date = Date()) -> String { PopupText.age(date, now: now) }

    /// What a Run button does, in its tooltip.
    static func runHelp(_ title: String) -> String {
        switch title {
        case "Resume Session": "Resume Session: switch to the agent session already working on this PR"
        case "Resume Earlier": "Resume Earlier: continue the agent session found for this PR"
        case "New Session": "New Session: start a fresh agent session for this PR"
        case "Handle with Agent": "Handle with Agent: start an agent on this PR with your handler prompt"
        case "Triage": "Triage: draft labels and a reply in the background (nothing is posted)"
        case _ where title.hasSuffix(" in Background"): "\(title): the agent writes a draft for you (nothing is posted)"
        default: "\(title): start the agent in a terminal"
        }
    }

    /// Snooze ⌄'s menu: a time brings the same pop-up back then; When it changes waits for the next update; Mute silences it.
    static func snoozeMenu(noun: String, _ pick: @escaping (Snooze?) -> Void, mute: @escaping () -> Void) -> [PDMenuItem] {
        [.header("Hide now, show this pop-up again:")]
            + Snooze.allCases.map { option in PDMenuItem(option.menuTitle) { pick(option) } }
            + [PDMenuItem("When it changes (next update only)") { pick(nil) }, .divider, .header("Silence instead"), PDMenuItem("Mute this \(noun)…", run: mute)]
    }

    /// "riley pushed 4e1d0aa", "CI passed", "sam approved": another update in "+N more".
    static func shortLine(_ event: PREvent) -> String {
        event.kind == .newCommits && !event.summary.isEmpty ? "\(event.actor) \(event.summary)" : event.line
    }

    @MainActor
    static func noteButtons(_ actions: [PanelAction], onDismiss: @escaping () -> Void) -> [PDNoticeAction] {
        actions.enumerated().map { (item: (offset: Int, element: PanelAction)) -> PDNoticeAction in
            let (i, action) = item
            return PDNoticeAction(action.title, symbol: action.symbol ?? "gearshape", prominent: i == 0,
                                  tip: action.help ?? action.title, run: { action.run(); onDismiss() })
        }
    }

    struct ItemButton {
        let id: String
        var action: PDNoticeAction
    }

    @MainActor
    static func itemButtons(_ model: PanelModel, event: PREvent?, store: Store?, onOpen: @escaping () -> Void,
                            onSnooze: @escaping (Snooze?) -> Void, onMute: @escaping () -> Void,
                            onDismissItem: @escaping () -> Void, onDismiss: @escaping () -> Void,
                            presentAgentMenu: @escaping (NSMenu) -> Bool) -> (primary: ItemButton, actions: [ItemButton]) {
        // Run buttons need the room: the other buttons go icon-only (tooltips and VoiceOver keep their words).
        let compact = !model.actions.isEmpty
        let pr = model.pr
        var actions: [ItemButton] = []
        let runs = model.actions.filter { $0.menu == nil }
        for (index, action) in runs.prefix(2).enumerated() {
            // New Session and Open Without Showing are in the chevron's menu too.
            let inMenu = [Automation.handlerID, Automation.handlerResumeActionID].contains(action.id) && model.actions.contains { $0.menu != nil }
            func answer(_ name: String, _ run: @escaping @MainActor () -> Void) -> () -> Void {
                {
                    Analytics.ran(pr.id, action.id)
                    model.actions.removeAll { $0.id == action.id }  // answered: its run line may take the row
                    if let store { store.history.withNotice(model.notice, name: name, run) } else { run() }
                    if !(store?.panels ?? .shared).showsRun(pr.id) { onDismiss() }  // else its run line says what happened
                }
            }
            // The second (New Session) goes icon-only: the main one keeps its words beside Snooze ⌄.
            actions.append(ItemButton(id: "run-\(action.id)", action: PDNoticeAction(action.title, symbol: index == 0 ? "play.fill" : action.symbol ?? "plus.circle", display: index == 0 ? .titleAndIcon : .icon,
                                          prominent: index == 0, tip: action.help ?? Self.runHelp(action.title),
                                          short: index == 0 ? action.title.components(separatedBy: " ").first : nil, inMenu: index > 0 && inMenu, run: answer(action.title, action.run))))
            // Open Without Showing, for the main run only: the same run, its session opened without bringing its app forward.
            if index == 0, let quiet = action.quiet {
                actions.append(ItemButton(id: "quiet-\(action.id)", action: PDNoticeAction("\(action.title) Without Showing", symbol: "eye.slash", display: .icon,
                                              tip: "Open Without Showing: \(action.title.lowercased()), without bringing its app forward",
                                              inMenu: inMenu, run: answer(action.title, quiet))))
            }
        }
        if runs.count > 2 {
            actions.append(ItemButton(id: "more", action: PDNoticeAction("+\(runs.count - 2)", tip: "\(runs.count - 2) more in the pull request's menu")))
        }
        let copied = store?.copiedForAgent == pr.id
        let more = model.actions.first { $0.menu != nil }
        if let more, let make = more.menu {
            // An AppKit menu at the mouse (a SwiftUI Menu doesn't open reliably in a panel that is never key).
            var action = PDNoticeAction(copied ? "Copied" : more.title, symbol: "chevron.down", display: .icon, tip: copied ? "Copied" : "More agent choices", run: {
                let menu = make()
                let handler = menu as? HandlerAppMenu
                if let event { handler?.copyEvent = event }
                handler?.notice = model.notice
                if presentAgentMenu(menu), handler?.didCopy != true {
                    Analytics.ran(pr.id, more.id)
                    if !(store?.panels ?? .shared).showsRun(pr.id) { onDismiss() }
                }
            })
            if copied { action.symbol = "checkmark" }
            actions.append(ItemButton(id: "agent", action: action))
        }
        // The agent's button is the main one, on a closed pop-up too; Open stands beside it. Without one, Open is.
        let short = pr.isPullRequest ? "PR" : pr.noun
        let open = ItemButton(id: "open", action: PDNoticeAction("Open", symbol: "arrow.up.right.square", display: compact ? .icon : .titleAndIcon,
                                  prominent: !compact, tip: "Open the \(short) on GitHub", run: onOpen))
        let agent = runs.isEmpty ? nil : actions.removeFirst()
        if agent != nil { actions.append(open) }
        actions.append(ItemButton(id: "snooze", action: PDNoticeAction("Snooze", symbol: "moon.zzz", display: compact ? .icon : .titleAndIcon,
                                      tip: "Snooze: hide it now, show this pop-up again later",
                                      menu: Self.snoozeMenu(noun: short, onSnooze, mute: onMute))))
        // Mute is in Snooze ⌄.
        actions.append(ItemButton(id: "dismiss", action: PDNoticeAction("Dismiss", symbol: "checkmark", display: compact ? .icon : .title,
                                      tip: "Dismiss: it leaves Needs Me until someone else does something new on it", run: onDismissItem)))

        if more == nil {
            actions.append(ItemButton(id: "copy", action: PDNoticeAction(AgentCopy.title(copied), symbol: AgentCopy.symbol(copied),
                                      display: .icon, tip: AgentCopy.tip, run: {
                if let store { store.history.withNotice(model.notice) { store.copyForAgent(pr.id, event: event) } }
            })))
        }
        return (agent ?? open, actions)
    }

    static func progressButtons(_ actions: [PanelAction]) -> [PDNoticeAction] {
        actions.map {
            PDNoticeAction($0.title, symbol: $0.symbol,
                           tip: $0.symbol == nil ? "Cancel this run: a new event can start another" : "Run Now: do not wait any longer", run: $0.run)
        }
    }

    var content: PDNotice {
        if !model.rows.isEmpty {
            var group = PDNotice("\(model.rows.count) \(model.rows.count == 1 ? "update" : "updates")", role: .news, symbol: "tray")
            group.stateDetail = "newest first"
            group.primary = PDNoticeAction("Open PullPing", symbol: "arrow.up.right.square", prominent: true, tip: "Open the PullPing window", run: onOpen)
            group.behavior = .alwaysOpen
            group.rows = model.rows.map { row in
                let id = row.pr.id
                var line = NotificationContent(model: row, onOpen: { openPR(id) }, onSnooze: { snoozePR(id, $0) }, onMute: { mutePR(id) },
                                               onDismissItem: { dismissItem(id) }, onDismiss: { dismissPR(id) },
                                               onAnswered: { (answerPR ?? dismissPR)(id) }, onHover: { _ in },
                                               store: store, presentAgentMenu: presentAgentMenu).content
                line.close = PDNoticeAction("Close", symbol: "xmark", tip: "Close this notification only", run: { dismissPR(id) })
                (line.id, line.urgent) = (id, NotificationPanels.isUrgent(row))
                return line
            }
            return group
        }
        if let note = model.note {
            var notice = PDNotice(note.title, role: .turn, symbol: "bolt.fill")
            (notice.headline, notice.quote, notice.behavior) = (note.title, note.text, .alwaysOpen)
            let id = model.notice
            let actions = model.actions.map { action in
                var observed = action
                if let store, model.noticeDetails != nil {
                    observed = PanelAction(id: action.id, title: action.title, run: {
                        store.history.gesture(on: id, store.history.gesture(.acted, "button", name: action.title))
                        store.history.withNotice(id, button: true, action.run)
                    }, symbol: action.symbol, help: action.help)
                }
                return observed
            }
            notice.actions = Self.noteButtons(actions, onDismiss: onAnswered ?? onDismiss)
            return notice
        }
        let compact = !model.actions.isEmpty
        let pr = model.pr
        let event = lead?.event
        let buttons = Self.itemButtons(model, event: event, store: store, onOpen: onOpen, onSnooze: onSnooze,
                                       onMute: onMute, onDismissItem: onDismissItem, onDismiss: onAnswered ?? onDismiss,
                                       presentAgentMenu: presentAgentMenu)

        // The words come from the lead event, the one the title is about; the rest are "+N more".
        let now = Date()
        // "Update" says nothing: such a pop-up is titled, marked and coloured by its event ("Merged"), which is calm.
        let asked = lead?.reason == .update ? nil : lead?.reason
        let sentence = event.flatMap { PopupText.sentence($0, reason: lead?.reason, pr: pr, now: now) }
        let said = event.flatMap { $0.excerpt ?? PopupText.excerpt($0.summary) }
        let context = sentence == nil && said != nil ? event.flatMap { PopupText.context($0, pr: pr) } : nil
        let state = lead.map { asked?.panelTitle ?? PopupText.kindTitle($0.event, pr: pr) } ?? "Update"
        let others = model.events.reversed().filter { $0.id != event?.id }.map(Self.shortLine)
        var checks: [PDNotice.Mark] = []
        if pr.isPullRequest, lead?.reason != .readyToMerge {  // that sentence has both
            let failed = pr.checks.filter { $0.state == .failure }.count, all = pr.checks.count
            switch pr.ci {
            case _ where all == 0 && [.ciPassed, .ciFailed].contains(event?.kind): break  // no count to add to the title
            case .success: checks.append(PDNotice.Mark(all == 0 ? "Checks passed" : all == 1 ? "The check passed" : "All \(all) checks passed", symbol: "checkmark.seal"))
            case .failure: checks.append(PDNotice.Mark(failed == 0 ? "A check failed" : "\(failed) of \(all) \(all == 1 ? "check" : "checks") failed", symbol: "xmark.octagon"))
            case .pending: checks.append(PDNotice.Mark("Checks running", symbol: "circle.dotted"))
            case .none: break
            }
            let approvals = pr.reviewers.filter { $0.state == "APPROVED" }.count
            if approvals > 0 { checks.append(PDNotice.Mark("\(approvals) approval\(approvals == 1 ? "" : "s")", symbol: "checkmark.circle")) }
        }
        // A green check alone is news, not "ready to merge": that colour stays with what can be merged.
        var notice = PDNotice(state, role: lead.map { asked?.look.role ?? ($0.event.kind == .ciPassed ? .news : $0.event.kind.role) } ?? .quiet,
                              symbol: lead.map { asked?.look.symbol ?? $0.event.kind.symbol } ?? "bell")
        notice.kind = pr.kind
        notice.headline = sentence ?? context ?? event?.line
        notice.stateDetail = [model.events.count > 1 ? "\(model.events.count) updates" : nil,
                              model.snoozedAt.map { "⏰ Snoozed \(Self.ago($0, now: now)) ago" }].compactMap { $0 }.joined(separator: " · ").nilIfEmpty
        (notice.title, notice.place) = (pr.title, "\(pr.repo) #\(pr.number)")
        if pr.isPullRequest {
            (notice.code, notice.codeLabel) = (pr.headRef.map { PDNotice.Mark($0, symbol: "arrow.triangle.branch") }, "Branch")
        } else {
            notice.subtitle = [pr.category, "opened by \(pr.authorLogin)"].compactMap { $0 }.joined(separator: " · ")
        }
        notice.who = event.map { [$0.actor == "CI" ? nil : $0.actor, Self.ago($0.at, now: now)].compactMap { $0 }.joined(separator: " · ") }
        notice.context = context
        notice.quote = sentence == state ? nil : sentence ?? said ?? event?.line
        notice.quoteLines = model.starts == nil ? 3 : 2
        notice.next = model.starts != nil ? nil : (model.run == nil ? model.waiting : nil) ?? event.flatMap { PopupText.next($0, reason: lead?.reason, pr: pr) }.flatMap { Self.plainSteps.contains($0) ? nil : $0 }
        notice.highlight = model.me.map { "@" + $0 }
        (notice.others, notice.pills) = (others, checks)
        notice.badge = compact ? nil : model.account.map { PDNotice.Mark($0, symbol: "person.crop.circle") }
        (notice.primary, notice.actions) = (buttons.primary.action, buttons.actions.map(\.action))
        notice.progress = (model.run ?? model.starts?.line)?.progress
        notice.progressActions = Self.progressButtons(model.starts?.actions ?? [])
        notice.id = pr.id
        return notice
    }
}

extension Snooze {
    /// The pop-up's Snooze menu: "In 15 Minutes", "Tomorrow at 9:00".
    var menuTitle: String { self == .tomorrow ? title : "In \(title)" }
}

private extension String {
    var nilIfEmpty: String? { isEmpty ? nil : self }
}
