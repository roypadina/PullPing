import AppKit
import PullPingCore
import SwiftUI

/// A Run button on a panel: an automation in ask mode, or Handle with Agent.
struct PanelAction {
    let id: UUID  // the automation (Handle with Agent: `Automation.handlerID` / `handlerResumeActionID` / `handlerMenuActionID`)
    let title: String
    let run: @MainActor () -> Void
    /// Set: an icon-only chevron that pops this menu up (Handle with Agent's other choices); `title` is its label.
    var menu: (@MainActor () -> NSMenu)? = nil
    /// A note's button symbol; nil = a gear (Open Settings).
    var symbol: String? = nil
}

/// What one panel shows; coalescing updates it in place.
@MainActor @Observable final class PanelModel {
    var pr: TrackedPR
    var events: [PREvent]
    var alert: Bool
    var account: String?
    var actions: [PanelAction]
    /// A note panel instead of a pull request's (`pr` is then a placeholder): its title, text and `actions`.
    var note: (title: String, text: String)?
    /// Settings › Pop-ups, resolved once when the panel appears (`NotificationPanels.add`).
    var style = AlertStyle.hairline
    /// A Capsule or Island kept open: the pin, or an automation offer to answer.
    var pinned = false
    /// The group block's items, newest first (each a pull request's or a note's model, as its own panel would have it).
    var rows: [PanelModel] = []
    /// The group block's open rows and room (Settings › Pop-ups › Updates in a group).
    let block = PopupBlockState()

    init(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, actions: [PanelAction] = []) {
        self.pr = pr; self.events = events; self.alert = alert; self.account = account; self.actions = actions
    }
}

/// Per-style geometry. Capsule and Island keep a fixed panel frame (the open size plus a transparent inset for their
/// SwiftUI shadow); the shape opens inside it. The window server passes clicks through fully transparent pixels (MeetAlert
/// spike 2026-12-09), so the empty area never blocks what is below. Never set `ignoresMouseEvents`: even `false` turns that off.
/// The group block works the same way: its panel is sized for five open rows and the card grows downward inside it.
extension AlertStyle {
    var expanded: CGSize { CGSize(width: Theme.panelWidth, height: expandedHeight) }
    var collapsed: CGSize? { collapsedHeight.map { CGSize(width: Theme.panelWidth, height: $0) } }
    var panelSize: CGSize { CGSize(width: expanded.width + 2 * inset, height: expanded.height + inset) }
}

/// Custom chrome on purpose (PRN-5): a notification must not take focus or activate the app, and
/// `UNUserNotificationCenter` would need a permission prompt. Never key (no `canBecomeKey` override), so
/// typing in another app can never act on a panel; every action also lives in the status panel and menus.
private final class NotificationNSPanel: NSPanel {}

/// Clicks reach the buttons even though the panel never becomes key.
private final class FirstMouseHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

/// One panel top-right, never more: a lone pop-up in its case's style, or, from the second item on, the group block (one card,
/// a row per item, newest first). Nothing ever moves another window; while the pointer is on the pop-up, changes that would
/// move its rows wait until it leaves (`held`).
@MainActor
final class NotificationPanels {
    static let shared = NotificationPanels()
    /// Set once at launch.
    weak var store: Store?

    private final class Entry {
        let prID: String  // an item's id, `previewID` or `digestID`
        let panel: NSPanel
        let model: PanelModel
        var autoHide: Int
        /// The pointer is on it: the hide timer waits for it to leave (a row dropped or joined mid-read restarts nothing).
        var hovering = false
        var hide: Task<Void, Never>?
        /// Changes that arrived while the pointer was on it: they would move or resize what it points at, so they wait for it
        /// to leave (`held`).
        var pending: [() -> Void] = []
        init(prID: String, panel: NSPanel, model: PanelModel, autoHide: Int) {
            self.prID = prID; self.panel = panel; self.model = model; self.autoHide = autoHide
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
    static func hasOffer(_ model: PanelModel) -> Bool { model.actions.contains { !handlerIDs.contains($0.id) } }

    /// A group row that starts open, like its lone panel would be: a note, an offer to answer, or a fix (changes requested,
    /// CI failed, conflicts).
    static func isUrgent(_ model: PanelModel) -> Bool {
        model.note != nil || hasOffer(model) || Notify.popupCase(model.events, pr: model.pr) == .fix
    }

    /// A panel the hide timer leaves alone: an alert, a pinned one, or a block holding an alert or an offer to answer among the
    /// rows it shows (its Run button would go before it can be used; a lone panel with an offer starts pinned).
    static func staysUp(_ model: PanelModel) -> Bool {
        model.alert || model.pinned || model.rows.prefix(PopupBlockLayout.maxRows).contains { $0.alert || hasOffer($0) }
    }

    /// Whether a change waits for the pointer to leave: it does while the pointer is on the pop-up, unless one of the pop-up's
    /// own buttons made it.
    static func holds(hovering: Bool, acting: Bool) -> Bool { hovering && !acting }

    /// The entry an item would be in: the real one a preview set aside, or the one on screen.
    private func entry(for prID: String) -> Entry? { prID != Self.previewID && isPreviewShowing ? parked : current }

    /// The model showing `prID`: the lone panel or a block row.
    private func model(showing prID: String) -> PanelModel? {
        guard let entry = entry(for: prID) else { return nil }
        return entry.prID == prID ? entry.model : entry.model.rows.first { $0.pr.id == prID }
    }

    /// Queues `change` on the panel on screen while the pointer is on it (`holds`); true when queued.
    private func held(_ change: @escaping () -> Void) -> Bool {
        guard let entry = current, Self.holds(hovering: entry.hovering, acting: acting) else { return false }
        if entry.pending.isEmpty {
            // A lost hover exit (a menu opened over the pop-up) must not hold news back for good: they come after 10 s at most.
            Task { [weak self, weak entry] in
                try? await Task.sleep(for: .seconds(Self.holdLimit))
                guard let self, let entry, self.current === entry else { return }
                self.flush(entry)
            }
        }
        entry.pending.append(change)
        return true
    }

    static let holdLimit = 10

    /// Runs what waited for the pointer, in order.
    private func flush(_ entry: Entry) {
        let pending = entry.pending
        entry.pending = []
        let wasHovering = entry.hovering
        entry.hovering = false  // replayed changes apply now, not queue again
        pending.forEach { $0() }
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
    func show(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, autoHide: Int, actions: [PanelAction] = []) {
        if held({ [weak self] in self?.show(pr: pr, events: events, alert: alert, account: account, autoHide: autoHide, actions: actions) }) { return }
        endPreview()
        if let model = model(showing: pr.id) {
            model.pr = pr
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
            if let block = current, block.prID == Self.digestID, let row = block.model.rows.firstIndex(where: { $0 === model }) {
                block.model.rows.insert(block.model.rows.remove(at: row), at: 0)  // newest first
                block.model.alert = block.model.alert || alert
                SupportPrompt.shared.makeWay()  // news keeps arriving: no support card right after it
            } else if !model.pinned, Self.hasOffer(model) {  // an offer to answer opens it
                model.pinned = true
            }
            scheduleHide(seconds: autoHide)
            announce(model)
            return
        }
        place(PanelModel(pr: pr, events: events, alert: alert, account: account, actions: actions), autoHide: autoHide)
    }

    /// An alert that is not about a pull request, with its buttons (e.g. "a CLI change made this automation automatic"); a
    /// newer note with the same `id` replaces it in place. Beside anything else it is a row of the group block.
    func show(note: String, title: String, id key: UUID, actions: [PanelAction]) {
        if held({ [weak self] in self?.show(note: note, title: title, id: key, actions: actions) }) { return }
        endPreview()
        let id = "note:\(key)"
        if let model = model(showing: id) {
            (model.note, model.actions) = ((title, note), actions)
            announce(model)
            return
        }
        let model = PanelModel(pr: TrackedPR(id: id, accountID: key, firstTrackedAt: Date()), events: [], alert: true, account: nil, actions: actions)
        model.note = (title, note)
        place(model, autoHide: 0)
    }

    /// A new item: its own panel, or a row of the group block (a lone panel on screen folds into a new block with it).
    private func place(_ model: PanelModel, autoHide: Int) {
        switch Self.placement(shown: current?.prID) {
        case .own:
            add(prID: model.pr.id, model, autoHide: autoHide)
        case .intoDigest:
            let block = current!.model
            block.rows.insert(model, at: 0)
            block.alert = block.alert || model.alert
            SupportPrompt.shared.makeWay()
            scheduleHide(seconds: autoHide)
            announce(block)
        case .newDigest:
            let lone = current!.model
            let block = PanelModel(pr: TrackedPR(id: Self.digestID, accountID: model.pr.accountID, firstTrackedAt: Date()), events: [],
                                   alert: model.alert || lone.alert, account: nil)
            block.rows = [model, lone]
            remove()
            add(prID: Self.digestID, block, autoHide: autoHide, style: .digest)
        }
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
            remove(restore: false, replay: false)
            add(prID: Self.previewID, model, autoHide: 0, style: style)
            current?.pending = waiting
            return
        } else if let real = current {
            real.hide?.cancel()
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
        guard let model = model(showing: prID), store?.handler.handlerEvent(in: model.events) != nil else { return }
        model.actions = model.actions.filter { !Self.handlerIDs.contains($0.id) } + actions
    }

    /// Drops an item's pop-up or block row. A preview on screen stays: the item goes from the pop-up it set aside.
    func dismiss(prID: String) {
        // Queued even when not shown yet: its `show` may be waiting for the pointer too.
        if entry(for: prID) === current, held({ [weak self] in self?.dismiss(prID: prID) }) { return }
        guard let entry = entry(for: prID), entry.prID == prID || entry.model.rows.contains(where: { $0.pr.id == prID }) else { return }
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
            close(entry)
            parked = nil
        }
    }

    /// Everything goes, also what waited for the pointer.
    func dismissAll() {
        remove(restore: false, replay: false)
        if let parked { close(parked) }
        parked = nil
    }

    /// After a poll: a panel that asked for my review keeps only what the refreshed item still asks (`Notify.stillAsking`), and
    /// goes when nothing is left (approved, request removed, merged, untracked). Waits while a preview has the screen.
    func dropStaleReviews(_ prs: [String: TrackedPR]) {
        guard let current, !isPreviewShowing else { return }
        if held({ [weak self] in self?.dropStaleReviews(prs) }) { return }
        let reviewKinds: Set<EventKind> = [.reviewRequested, .reviewReminder, .newCommits, .reviewDismissed, .readyForReview]
        for model in [current.model] + current.model.rows {
            // Review asks only; a draft keeps its panel (it never waits on me, so the check would close it unread), and so does
            // one with an automation offer (its Run button would go before it can be used).
            let prID = model.pr.id
            guard Self.isItemPanel(prID, note: model.note != nil), prs[prID]?.isDraft != true, !Self.hasOffer(model),
                  model.events.contains(where: { reviewKinds.contains($0.kind) }) else { continue }
            let left = prs[prID].map { Notify.stillAsking(model.events, pr: $0) } ?? []
            guard left.count < model.events.count else { continue }
            if left.isEmpty { dismiss(prID: prID); continue }
            model.pr = prs[prID]!
            model.events = left
            if store?.handler.handlerEvent(in: left) == nil { model.actions.removeAll { Self.handlerIDs.contains($0.id) } }
        }
    }

    var isEmpty: Bool { current == nil }

    /// `style`: the preview's or the block's; otherwise Settings › Pop-ups for the panel's case.
    private func add(prID: String, _ model: PanelModel, autoHide: Int, style: AlertStyle? = nil) {
        let preview = prID == Self.previewID
        if !preview { SupportPrompt.shared.makeWay() }  // a new panel comes first: a support card on screen counts as a snooze
        guard let screen = Self.screenUnderMouse() else { return }
        // shortcut: the style is resolved once; a stronger event coalescing in later changes the words, not the shape under the
        // pointer. Restyle on coalesce if a quiet Island that turned into a CI failure should grow.
        let c: PopupCase = model.note != nil ? .note : Notify.popupCase(model.events, pr: model.pr)
        model.style = style ?? store?.settings.alertStyle(for: c) ?? c.defaultStyle
        model.pinned = Self.hasOffer(model)  // an offer to answer starts open
        model.block.always = store?.settings.groupRows == .alwaysExpanded
        let frame = Self.frame(model.style, in: screen.visibleFrame)
        model.block.room = frame.height - model.style.inset
        let panel = NotificationNSPanel(contentRect: frame, styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false  // owned by `current`; avoids AppKit double release on close()
        panel.isFloatingPanel = true
        panel.level = .statusBar
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        panel.hasShadow = model.style.inset == 0  // Capsule, Island and the block draw their own shadow inside the transparent inset
        panel.backgroundColor = .clear
        panel.isOpaque = false
        let entry = Entry(prID: prID, panel: panel, model: model, autoHide: autoHide)
        let close = { [weak self, weak entry] in
            guard let self, let entry, self.current === entry else { return }
            self.remove()
        }
        let content = NotificationContent(
            model: model,
            onOpen: { [weak self] in
                guard let self, let store, !preview else { return close() }
                if prID != Self.digestID { act { store.open(prID) } } else { close(); MainWindow.shared.show() }
            },
            onSnooze: { [weak self] in
                guard !preview else { return close() }
                Self.popUpSnoozeMenu { option in self?.act { self?.store?.snooze([prID], option) } }
            },
            onMute: { [weak self] in if preview { close() } else { self?.act { self?.store?.setMuted([prID], true) } } },
            onDismiss: close,
            openPR: { [weak self] id in if preview { close() } else { self?.act { self?.store?.open(id) } } },
            dismissPR: { [weak self] id in if preview { close() } else { self?.act { self?.dismiss(prID: id) } } },
            snoozePR: { [weak self] id in
                if preview { close() } else { Self.popUpSnoozeMenu { option in self?.act { self?.store?.snooze([id], option) } } }
            },
            mutePR: { [weak self] id in if preview { close() } else { self?.act { self?.store?.setMuted([id], true) } } },
            onHover: { [weak self, weak entry] hovering in
                guard let self, let entry, self.current === entry else { return }
                entry.hovering = hovering
                if hovering { entry.hide?.cancel(); return }
                self.flush(entry)  // what arrived meanwhile, in order
                if self.current === entry { self.scheduleHide(seconds: entry.autoHide) }
            },
            onPin: { [weak self, weak entry] in
                guard let self, let entry, self.current === entry else { return }
                model.pinned.toggle()
                // Unpinned, the pointer is still on the pin: leaving the panel restarts the hide timer.
                if model.pinned { entry.hide?.cancel() }
            })
        let host = FirstMouseHostingView(rootView: content)
        host.sizingOptions = []
        panel.contentView = host
        panel.alphaValue = 0
        panel.orderFrontRegardless()
        current = entry
        scheduleHide(seconds: autoHide)
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.25  // a fade only: no slide, so Reduce Motion needs no special case
            panel.animator().alphaValue = 1
        }
        announce(model)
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
            back.panel.orderFrontRegardless()
            scheduleHide(seconds: back.autoHide)
        }
        let pending = entry.pending
        entry.pending = []
        if replay { pending.forEach { $0() } }
    }

    private func close(_ entry: Entry) {
        entry.hide?.cancel()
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
            ?? "\(item.events.last.map { Notify.reason($0, pr: item.pr)?.panelTitle ?? $0.kind.label } ?? "Update"): \(item.pr.repo) number \(item.pr.number), \(item.pr.title)"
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
        return NSRect(x: visible.maxX - margin - style.expanded.width - style.inset, y: visible.maxY - margin - height,
                      width: size.width, height: height)
    }

    /// AppKit menu at the mouse: a SwiftUI `Menu` does not open reliably in a panel that is never key.
    static func popUpSnoozeMenu(_ pick: @escaping (Snooze) -> Void) {
        let menu = NSMenu()
        for option in Snooze.allCases {
            let item = ClosureMenuItem(title: option.title) { pick(option) }
            menu.addItem(item)
        }
        menu.popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil)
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


/// The app's style enum is the pop-up kit's shape (PopupStyles.swift).
typealias PopupShape = AlertStyle

/// A notification panel: the pop-up kit's view (PopupStyles.swift) with this panel's content.
struct NotificationContent: View {
    let model: PanelModel
    let onOpen: () -> Void
    let onSnooze: () -> Void
    let onMute: () -> Void
    let onDismiss: () -> Void
    /// A block row: open its pull request, drop the row (after a Run, or its ✕), snooze or mute it.
    var openPR: (String) -> Void = { _ in }
    var dismissPR: (String) -> Void = { _ in }
    var snoozePR: (String) -> Void = { _ in }
    var mutePR: (String) -> Void = { _ in }
    let onHover: (Bool) -> Void
    var onPin: () -> Void = {}
    /// Review renders and Guide pictures: a Capsule or Island drawn open, without hover.
    var forceExpanded = false

    var body: some View {
        PopupView(shape: model.style, content: content, width: Theme.panelWidth, pinned: model.pinned, forceExpanded: forceExpanded,
                  onTap: model.note == nil && model.rows.isEmpty ? onOpen : nil, onDismiss: onDismiss, onPin: onPin, onHover: onHover,
                  block: model.block)
    }

    /// The event that asks the most of me (`Notify.lead`): the panel's title, symbol and level.
    private var lead: (event: PREvent, reason: NeedReason?)? { Notify.lead(model.events, pr: model.pr) }
    /// "now", "4 min", "2 h", "3 d".
    // shortcut: set when the row is built, it doesn't tick; use a TimelineView if groups stay up for long.
    static func ago(_ date: Date, now: Date = Date()) -> String {
        let minutes = Int(now.timeIntervalSince(date) / 60)
        return minutes < 1 ? "now" : minutes < 60 ? "\(minutes) min" : minutes < 1440 ? "\(minutes / 60) h" : "\(minutes / 1440) d"
    }

    private var noun: String { model.pr.isIssue ? "issue" : "pull request" }

    var content: PopupContent {
        if !model.rows.isEmpty {
            return PopupContent(
                level: .info, symbol: "tray",
                state: "\(model.rows.count) \(model.rows.count == 1 ? "update" : "updates")",
                stateDetail: "newest first",
                primary: PopupAction(title: "Open PullPing", symbol: "arrow.up.right.square", prominent: true,
                                     help: "Open the PullPing window", run: onOpen),
                behavior: .alwaysOpen,
                rows: model.rows.map { row in
                    let id = row.pr.id
                    var line = NotificationContent(model: row, onOpen: { openPR(id) }, onSnooze: { snoozePR(id) }, onMute: { mutePR(id) },
                                                   onDismiss: { dismissPR(id) }, onHover: { _ in }).content
                    line.meta = [line.meta, row.events.last.map { Self.ago($0.at) }].compactMap { $0 }.joined(separator: " · ")
                    line.actions.append(PopupAction(title: "Dismiss", symbol: "xmark", display: .icon, padding: 7,
                                                    help: "Remove it from the group", run: { dismissPR(id) }))
                    (line.id, line.urgent) = (id, NotificationPanels.isUrgent(row))
                    return line
                })
        }
        if let note = model.note {
            return PopupContent(level: .needsYou, symbol: "bolt.fill", state: note.title, detail: note.text, detailLines: 3,
                                actions: model.actions.enumerated().map { i, action in
                                    PopupAction(title: action.title, symbol: action.symbol ?? "gearshape", prominent: i == 0,
                                                run: { action.run(); onDismiss() })
                                },
                                behavior: .alwaysOpen)
        }
        // Run buttons need the room: the other buttons go icon-only (help and VoiceOver keep their words), the account goes.
        let compact = !model.actions.isEmpty
        let latest = model.events.last
        var actions: [PopupAction] = []
        let runs = model.actions.filter { $0.menu == nil }
        for (index, action) in runs.prefix(2).enumerated() {
            actions.append(PopupAction(title: action.title, symbol: "play.fill", prominent: index == 0, priority: 1,
                                       help: "\(action.title): start the agent in a terminal", run: { action.run(); onDismiss() }))
        }
        if runs.count > 2 {
            actions.append(PopupAction(title: "+\(runs.count - 2)", help: "\(runs.count - 2) more in the pull request's menu"))
        }
        if let more = model.actions.first(where: { $0.menu != nil }) {
            // An AppKit menu at the mouse (a SwiftUI Menu doesn't open reliably in a panel that is never key).
            actions.append(PopupAction(title: more.title, symbol: "chevron.down", display: .icon, padding: 4, run: {
                if more.menu?().popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil) == true { onDismiss() }
            }))
        }
        actions.append(PopupAction(title: "Snooze…", symbol: "moon.zzz", display: compact ? .icon : .title, padding: compact ? 7 : 10,
                                   help: "Snooze this \(noun)", run: onSnooze))
        actions.append(PopupAction(title: model.pr.isIssue ? "Mute Issue" : "Mute PR", symbol: "bell.slash", display: compact ? .icon : .title,
                                   padding: compact ? 7 : 10, help: "Stop notifications and reminders for this \(noun)", run: onMute))
        let title = lead.map { $0.reason?.panelTitle ?? $0.event.kind.label } ?? "Update"
        return PopupContent(
            level: lead.map { $0.reason?.look.level ?? $0.event.kind.level } ?? .neutral,
            symbol: lead.map { $0.reason?.look.symbol ?? $0.event.kind.symbol } ?? "bell",
            state: title,
            stateDetail: model.events.count > 1 ? "\(model.events.count) updates" : nil,
            title: model.pr.title,
            meta: "\(model.pr.repo) #\(model.pr.number)",
            detail: latest.map { $0.summary.isEmpty ? $0.line : "\($0.actor): \($0.summary)" },
            badge: compact ? nil : model.account.map { ($0, "person.crop.circle") },
            primary: PopupAction(title: "Open", symbol: "arrow.up.right.square", display: compact ? .icon : .titleAndIcon,
                                 prominent: !compact, padding: compact ? 7 : 10, help: "Open the \(noun) in the browser", run: onOpen),
            actions: actions)
    }
}
