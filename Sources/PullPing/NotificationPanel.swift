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
    /// "+N more" summary panel when set.
    var moreCount: Int?
    var actions: [PanelAction]
    /// A note panel instead of a pull request's (`pr` is then a placeholder): its title, text and `actions`.
    var note: (title: String, text: String)?
    /// Settings › Pop-ups, resolved once when the panel appears (`NotificationPanels.add`).
    var style = AlertStyle.hairline
    /// A Capsule or Island kept open: the pin, or an automation offer to answer.
    var pinned = false
    /// The pointer opened it: the stack makes room, so an open pill never covers the panels below.
    var hovered = false
    /// A Digest's items, newest first (each a pull request's model, as its own panel would have it).
    var rows: [PanelModel] = []

    /// Height the stack reserves: a compact style's row unless it stays open (pinned, a note); the summary never opens.
    var visualHeight: CGFloat {
        if style == .digest { return style.height(rows: rows.count) }
        guard let collapsed = style.collapsed else { return style.expanded.height }
        return moreCount == nil && (pinned || hovered || note != nil) ? style.expanded.height : collapsed.height
    }

    init(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, moreCount: Int? = nil, actions: [PanelAction] = []) {
        self.pr = pr; self.events = events; self.alert = alert; self.account = account; self.moreCount = moreCount; self.actions = actions
    }
}

/// Per-style geometry. Capsule and Island keep a fixed panel frame (the open size plus a transparent inset for their
/// SwiftUI shadow); the shape opens inside it. The window server passes clicks through fully transparent pixels (MeetAlert
/// spike 2026-12-09), so the empty area never blocks what is below. Never set `ignoresMouseEvents`: even `false` turns that off.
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

/// Stacked top-right panels: one per PR, at most 4; a 5th PR turns slot 4 into a "+N more" summary.
@MainActor
final class NotificationPanels {
    static let shared = NotificationPanels()
    /// Set once at launch.
    weak var store: Store?

    private struct Entry {
        let prID: String?  // nil = summary
        let panel: NSPanel
        let model: PanelModel
        var autoHide = 0
        /// The pointer is on it: the hide timer waits for it to leave (a row dropped or joined mid-read restarts nothing).
        var hovering = false
        var hide: Task<Void, Never>?
    }

    private var active: [Entry] = []
    private var overflow: Set<String> = []
    private var nextAnnouncement = Date.distantPast
    private static let maxSlots = 4
    private static let gap: CGFloat = 8
    private static let margin: CGFloat = 12
    private static let handlerIDs: Set<UUID> = [Automation.handlerID, Automation.handlerResumeActionID, Automation.handlerMenuActionID]
    /// Settings › Pop-ups' Preview panel.
    static let previewID = "preview"
    static let digestID = "digest"

    /// Where a new pull request's notification goes: with grouping on, a second one on screen folds them all into a Digest,
    /// and later ones join it. Notes, the preview and the summary never count or fold.
    enum Placement: Equatable { case own, newDigest, intoDigest }
    static func placement(itemPanels: Int, digestShowing: Bool, grouping: Bool) -> Placement {
        guard grouping else { return .own }
        return digestShowing ? .intoDigest : itemPanels > 0 ? .newDigest : .own
    }

    /// A panel about one pull request: not a note, the preview, the "+N more" summary or the Digest.
    static func isItemPanel(_ prID: String?, note: Bool) -> Bool { prID != nil && prID != previewID && prID != digestID && !note }

    /// A panel the hide timer leaves alone: an alert, a pinned one, or a Digest holding an alert or an offer to answer (its Run
    /// button would go before it can be used; a single panel with an offer starts pinned).
    static func staysUp(_ model: PanelModel) -> Bool {
        model.alert || model.pinned || model.rows.contains { $0.alert || $0.actions.contains { !handlerIDs.contains($0.id) } }
    }

    private var digestIndex: Int? { active.firstIndex { $0.prID == Self.digestID } }

    /// The model showing `prID`: its own panel or a Digest row.
    private func model(showing prID: String) -> PanelModel? {
        active.first { $0.prID == prID }?.model ?? digestIndex.flatMap { active[$0].model.rows.first { $0.pr.id == prID } }
    }
    private(set) var lastPreviewCase = PopupCase.review
    private(set) var isDigestPreview = false
    var isPreviewShowing: Bool { active.contains { $0.prID == Self.previewID } }

    /// `actions`: Run and Handle with Agent buttons, offers first.
    func show(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, autoHide: Int, actions: [PanelAction] = []) {
        if let model = model(showing: pr.id) {
            model.pr = pr
            // A new reminder replaces the old one: "still waiting" once, not a line per interval.
            if events.contains(where: { $0.kind == .reviewReminder }) { model.events.removeAll { $0.kind == .reviewReminder } }
            model.events += events.filter { new in !model.events.contains { $0.id == new.id } }
            // Handle with Agent's buttons are replaced as a set (a link may have appeared) and stay after the offers.
            let handlerIDs: Set<UUID> = [Automation.handlerID, Automation.handlerResumeActionID, Automation.handlerMenuActionID]
            if actions.contains(where: { handlerIDs.contains($0.id) }) { model.actions.removeAll { handlerIDs.contains($0.id) } }
            for new in actions {  // a newer offer of the same automation replaces the older one (its event)
                if let i = model.actions.firstIndex(where: { $0.id == new.id }) { model.actions[i] = new } else { model.actions.append(new) }
            }
            model.actions = model.actions.filter { !handlerIDs.contains($0.id) } + model.actions.filter { handlerIDs.contains($0.id) }
            model.alert = model.alert || alert
            if let d = digestIndex, let row = active[d].model.rows.firstIndex(where: { $0 === model }) {
                let digest = active[d].model
                digest.rows.insert(digest.rows.remove(at: row), at: 0)  // newest first
                digest.alert = digest.alert || alert
                scheduleHide(d, seconds: autoHide)
            } else if let index = active.firstIndex(where: { $0.prID == pr.id }) {
                if !model.pinned, model.actions.contains(where: { !Self.handlerIDs.contains($0.id) }) {  // an offer to answer opens it
                    model.pinned = true
                    reflow()
                }
                scheduleHide(index, seconds: autoHide)
            }
            announce(model)
            return
        }
        if overflow.contains(pr.id) { return }
        let model = PanelModel(pr: pr, events: events, alert: alert, account: account, actions: actions)
        let items = active.filter { Self.isItemPanel($0.prID, note: $0.model.note != nil) }
        switch Self.placement(itemPanels: items.count, digestShowing: digestIndex != nil, grouping: store?.settings.groupBursts ?? true) {
        case .intoDigest:
            let d = digestIndex!
            active[d].model.rows.insert(model, at: 0)
            active[d].model.alert = active[d].model.alert || alert
            reflow()
            scheduleHide(d, seconds: autoHide)
            announce(model)
            return
        case .newDigest:
            // A single notification keeps its own style; the second folds every pull request panel into one Digest.
            let digest = PanelModel(pr: TrackedPR(id: Self.digestID, accountID: pr.accountID, firstTrackedAt: Date()), events: [],
                                    alert: alert || items.contains { $0.model.alert }, account: nil)
            digest.rows = [model] + items.reversed().map(\.model)
            for item in items { if let i = active.firstIndex(where: { $0.panel === item.panel }) { remove(at: i, reflow: false) } }
            add(prID: Self.digestID, digest, autoHide: autoHide, style: .digest)
            reflow()
            return
        case .own:
            break
        }
        if active.count >= Self.maxSlots, isPreviewShowing { dismiss(prID: Self.previewID) }  // a preview never takes a real slot
        if active.count >= Self.maxSlots {
            overflow.insert(pr.id)
            if let summary = active.last, summary.prID == nil {
                summary.model.moreCount = overflow.count
            } else if let last = active.last?.prID, last != Self.digestID {  // a Digest left from grouping on keeps its rows
                overflow.insert(last)
                remove(at: active.count - 1, reflow: false)
                add(prID: nil, PanelModel(pr: pr, events: [], alert: true, account: nil, moreCount: overflow.count), autoHide: autoHide)
            }
            return
        }
        add(prID: pr.id, model, autoHide: autoHide)
    }

    /// An alert that is not about a pull request, with its buttons (e.g. "a CLI change made this automation automatic"); a
    /// newer note with the same `id` replaces it.
    // shortcut: notes skip the 4-slot limit; fold them into the "+N more" summary if they ever pile up.
    func show(note: String, title: String, id key: UUID, actions: [PanelAction]) {
        let id = "note:\(key)"
        dismiss(prID: id)
        let model = PanelModel(pr: TrackedPR(id: id, accountID: key, firstTrackedAt: Date()), events: [], alert: true, account: nil, actions: actions)
        model.note = (title, note)
        add(prID: id, model, autoHide: 0)
    }

    /// Settings › Pop-ups: a made-up notification of `c` in `style`. It stays until closed and its buttons only close it. Never goes
    /// through Store (no sound, phone push or Activity entry) or the 4-slot limit.
    func showPreview(_ c: PopupCase, style: AlertStyle) {
        dismiss(prID: Self.previewID)
        (lastPreviewCase, isDigestPreview) = (c, false)
        add(prID: Self.previewID, PanelModel.sample(c), autoHide: 0, style: style)
    }

    /// Settings › Pop-ups: a made-up Digest, like `showPreview`.
    func showDigestPreview() {
        dismiss(prID: Self.previewID)
        isDigestPreview = true
        add(prID: Self.previewID, PanelModel.sampleDigest(), autoHide: 0, style: .digest)
    }

    /// Handle with Agent's buttons on an open panel, swapped in place (a found session arrived); no panel, nothing.
    func replaceHandlerActions(prID: String, _ actions: [PanelAction]) {
        // Only on a panel whose events show the handler (its kinds), as `Store.show` decides.
        guard let model = model(showing: prID), store?.handler.handlerEvent(in: model.events) != nil else { return }
        let handlerIDs: Set<UUID> = [Automation.handlerID, Automation.handlerResumeActionID, Automation.handlerMenuActionID]
        model.actions = model.actions.filter { !handlerIDs.contains($0.id) } + actions
    }

    func dismiss(prID: String) {
        overflow.remove(prID)
        if let index = active.firstIndex(where: { $0.prID == prID }) {
            remove(at: index)
        } else if let d = digestIndex, let row = active[d].model.rows.firstIndex(where: { $0.pr.id == prID }) {
            // shortcut: a Digest down to one row stays a Digest (no shape change under the pointer) until it hides or is closed.
            let digest = active[d].model
            digest.rows.remove(at: row)
            if digest.rows.isEmpty {
                remove(at: d)
            } else {
                digest.alert = digest.rows.contains { $0.alert }
                scheduleHide(d, seconds: active[d].autoHide)
                reflow()
            }
        }
    }

    func dismissAll() {
        overflow = []
        while !active.isEmpty { remove(at: active.count - 1) }
    }

    /// After a poll: a panel that asked for my review keeps only what the refreshed item still asks (`Notify.stillAsking`), and
    /// goes when nothing is left (approved, request removed, merged, untracked). The "+N more" count keeps only items that
    /// still need me (or are hidden, merged or closed: their panel was news, not a review ask).
    func dropStaleReviews(_ prs: [String: TrackedPR]) {
        let handlerIDs: Set<UUID> = [Automation.handlerID, Automation.handlerResumeActionID, Automation.handlerMenuActionID]
        let reviewKinds: Set<EventKind> = [.reviewRequested, .reviewReminder, .newCommits, .reviewDismissed, .readyForReview]
        let digestRows = digestIndex.map { active[$0].model.rows.map { (prID: Optional($0.pr.id), model: $0) } } ?? []
        for entry in (active.map { (prID: $0.prID, model: $0.model) } + digestRows).reversed() {
            // Review asks only; a draft keeps its panel (it never waits on me, so the check would close it unread), and so does
            // one with an automation offer (its Run button would go before it can be used).
            guard let prID = entry.prID, Self.isItemPanel(prID, note: entry.model.note != nil), prs[prID]?.isDraft != true,
                  entry.model.actions.allSatisfy({ handlerIDs.contains($0.id) }),
                  entry.model.events.contains(where: { reviewKinds.contains($0.kind) }) else { continue }
            let left = prs[prID].map { Notify.stillAsking(entry.model.events, pr: $0) } ?? []
            guard left.count < entry.model.events.count else { continue }
            if left.isEmpty { dismiss(prID: prID); continue }
            entry.model.pr = prs[prID]!
            entry.model.events = left
            if store?.handler.handlerEvent(in: left) == nil { entry.model.actions.removeAll { handlerIDs.contains($0.id) } }
        }
        overflow = overflow.filter { prs[$0].map { $0.state != .open || $0.hidden || Attention.needReason($0) != nil } ?? false }
        if let index = active.firstIndex(where: { $0.prID == nil }) {
            if overflow.isEmpty { remove(at: index) } else { active[index].model.moreCount = overflow.count }
        }
    }

    var isEmpty: Bool { active.isEmpty }

    /// `style`: the preview's; otherwise Settings › Pop-ups for the panel's case.
    private func add(prID: String?, _ model: PanelModel, autoHide: Int, style: AlertStyle? = nil) {
        let preview = prID == Self.previewID
        if !preview { SupportPrompt.shared.makeWay() }  // a new panel comes first: a support card on screen counts as a snooze
        guard let screen = Self.screenUnderMouse() else { return }
        // shortcut: the style is resolved once; a stronger event coalescing in later changes the words, not the shape under the
        // pointer. Restyle on coalesce if a quiet Island that turned into a CI failure should grow.
        let c: PopupCase = model.moreCount != nil ? .more : model.note != nil ? .note : Notify.popupCase(model.events, pr: model.pr)
        model.style = style ?? store?.settings.alertStyle(for: c) ?? c.defaultStyle
        model.pinned = model.actions.contains { !Self.handlerIDs.contains($0.id) }  // an offer to answer starts open
        let panel = NotificationNSPanel(contentRect: NSRect(origin: .zero, size: model.style.panelSize),
                                        styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false  // owned by `active`; avoids AppKit double release on close()
        panel.isFloatingPanel = true
        panel.level = .statusBar
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        panel.hasShadow = model.style.inset == 0  // Capsule and Island draw their own shadow inside the transparent inset
        panel.backgroundColor = .clear
        panel.isOpaque = false
        let close = { [weak self, weak panel] in
            guard let self, let panel, let index = self.active.firstIndex(where: { $0.panel === panel }) else { return }
            if self.active[index].prID == nil { self.overflow = [] }
            self.remove(at: index)
        }
        let content = NotificationContent(
            model: model,
            onOpen: { [weak self] in
                guard let store = self?.store, !preview else { return close() }
                if let prID, prID != Self.digestID { store.open(prID) } else { close(); MainWindow.shared.show() }
            },
            onSnooze: { [weak self] in
                guard let prID, !preview else { return close() }
                Self.popUpSnoozeMenu { self?.store?.snooze([prID], $0) }
            },
            onMute: { [weak self] in if preview { close() } else if let prID { self?.store?.setMuted([prID], true) } },
            onDismiss: close,
            openPR: { [weak self] id in if preview { close() } else { self?.store?.open(id) } },
            dismissPR: { [weak self] id in if preview { close() } else { self?.dismiss(prID: id) } },
            onHover: { [weak self, weak panel] hovering in
                guard let self, let index = self.active.firstIndex(where: { $0.panel === panel }) else { return }
                self.active[index].hovering = hovering
                let model = self.active[index].model
                if model.hovered != hovering {  // an opening pill pushes the panels below down; they come back when it closes
                    model.hovered = hovering
                    if model.style.collapsed != nil { self.reflow() }
                }
                if hovering {
                    self.active[index].hide?.cancel()
                    panel?.orderFrontRegardless()  // its shadow falls on the panel below
                } else {
                    self.scheduleHide(index, seconds: autoHide)
                    self.active.forEach { $0.panel.orderFrontRegardless() }  // stack order again: no shadow band over the next panel
                }
            },
            onPin: { [weak self, weak panel] in
                guard let self, let index = self.active.firstIndex(where: { $0.panel === panel }) else { return }
                let model = self.active[index].model
                model.pinned.toggle()
                // Unpinned, the pointer is still on the pin: leaving the panel restarts the hide timer.
                if model.pinned { self.active[index].hide?.cancel() }
                self.reflow()
            })
        let host = FirstMouseHostingView(rootView: content)
        host.sizingOptions = []
        panel.contentView = host
        panel.setFrame(Self.frames(active.map(\.model) + [model], screen: screen).last!, display: false)
        panel.alphaValue = 0
        panel.orderFrontRegardless()
        active.append(Entry(prID: prID, panel: panel, model: model, autoHide: autoHide))
        scheduleHide(active.count - 1, seconds: autoHide)
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.25  // a fade only: no slide, so Reduce Motion needs no special case
            panel.animator().alphaValue = 1
        }
        announce(model)
    }

    /// Banners hide after `seconds`; alerts and the summary stay. Hover cancels (see `onHover`).
    private func scheduleHide(_ index: Int, seconds: Int) {
        active[index].hide?.cancel()
        guard !active[index].hovering, !Self.staysUp(active[index].model), let prID = active[index].prID else { return }
        active[index].hide = Task { [weak self] in
            try? await Task.sleep(for: .seconds(seconds))
            guard !Task.isCancelled, let self, let index = self.active.firstIndex(where: { $0.prID == prID }) else { return }
            self.remove(at: index)
        }
    }

    private func remove(at index: Int, reflow: Bool = true) {
        let entry = active.remove(at: index)
        entry.hide?.cancel()
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.15
            entry.panel.animator().alphaValue = 0
        }, completionHandler: {
            // close, not orderOut: a hidden panel keeps its SwiftUI view alive (MeetAlert CPU leak).
            entry.panel.contentView = nil
            entry.panel.close()
        })
        if reflow { self.reflow() }
    }

    // shortcut: reflow moves every panel to the screen under the mouse now; per-panel screens if it matters.
    private func reflow() {
        guard let screen = Self.screenUnderMouse() else { return }
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? 0 : 0.2
            for (entry, rect) in zip(active, Self.frames(active.map(\.model), screen: screen)) { entry.panel.animator().setFrame(rect, display: true) }
        }
    }

    /// The panel is never key and the app never active, so VoiceOver gets an announcement (A11Y-6), ≤ 1 per 0.5 s.
    private func announce(_ model: PanelModel) {
        let model = model.rows.first ?? model  // a Digest: its newest row
        let text = model.note.map { "\($0.title). \($0.text)" } ?? model.moreCount.map { "\($0) more need attention" }
            ?? "\(model.events.last.map { Notify.reason($0, pr: model.pr)?.panelTitle ?? $0.kind.label } ?? "Update"): \(model.pr.repo) number \(model.pr.number), \(model.pr.title)"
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

    /// Top-right stack, each panel `gap` below the visible height of the one above (`PanelModel.visualHeight`). A hovered
    /// Capsule or Island counts at its open height, so the panels below move down to make room.
    private static func frames(_ models: [PanelModel], screen: NSScreen) -> [NSRect] {
        let visible = screen.visibleFrame
        let top = visible.maxY - margin
        let offsets = stackOffsets(models.map(\.visualHeight), gap: gap, room: top - visible.minY)
        return zip(models, offsets).map { model, offset in
            let size = model.style.panelSize
            return NSRect(x: visible.maxX - margin - model.style.expanded.width - model.style.inset, y: top - offset - size.height,
                          width: size.width, height: size.height)
        }
    }

    /// Distance from the stack top for each panel (MeetAlert's). Clamps to the last slot that fits: beyond that, panels overlap
    /// it instead of going below the screen.
    // shortcut: when the room runs out (two or more notes on top of a full stack on a small screen) an opening pill can clamp
    // onto the slot above and cover it; cap the stack (fold into "N more") if that is ever reached.
    static func stackOffsets(_ heights: [CGFloat], gap: CGFloat, room: CGFloat) -> [CGFloat] {
        var next: CGFloat = 0
        var lastFit: CGFloat = 0
        return heights.map { height in
            if next == 0 || next + height + gap <= room { lastFit = next }
            next += height + gap
            return lastFit
        }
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
    /// A Digest row: open its pull request, or drop the row (after a Run).
    var openPR: (String) -> Void = { _ in }
    var dismissPR: (String) -> Void = { _ in }
    let onHover: (Bool) -> Void
    var onPin: () -> Void = {}
    /// Review renders and Guide pictures: a Capsule or Island drawn open, without hover.
    var forceExpanded = false

    var body: some View {
        PopupView(shape: model.style, content: content, width: Theme.panelWidth, pinned: model.pinned, forceExpanded: forceExpanded,
                  onTap: model.note == nil && model.moreCount == nil && model.rows.isEmpty ? onOpen : nil, onDismiss: onDismiss, onPin: onPin, onHover: onHover)
    }

    /// The event that asks the most of me (`Notify.lead`): the panel's title, symbol and level.
    private var lead: (event: PREvent, reason: NeedReason?)? { Notify.lead(model.events, pr: model.pr) }
    /// "now", "4 min", "2 h", "3 d".
    // shortcut: set when the row is built, it doesn't tick; use a TimelineView if Digests stay up for long.
    static func ago(_ date: Date, now: Date = Date()) -> String {
        let minutes = Int(now.timeIntervalSince(date) / 60)
        return minutes < 1 ? "now" : minutes < 60 ? "\(minutes) min" : minutes < 1440 ? "\(minutes / 60) h" : "\(minutes / 1440) d"
    }

    private var noun: String { model.pr.isIssue ? "issue" : "pull request" }

    var content: PopupContent {
        if !model.rows.isEmpty {
            let more = model.rows.count - PopupShape.digestRows
            return PopupContent(
                level: .info, symbol: "tray",
                state: "\(model.rows.count) \(model.rows.contains { $0.pr.isIssue } ? "" : "pull request ")\(model.rows.count == 1 ? "update" : "updates")",
                stateDetail: "newest first",
                detail: more > 0 ? "+\(more) more in the window" : nil,
                primary: PopupAction(title: "Open PullPing", symbol: "arrow.up.right.square", prominent: true,
                                     help: "Open the PullPing window", run: onOpen),
                behavior: .alwaysOpen,
                rows: model.rows.map { row in
                    var line = NotificationContent(model: row, onOpen: { openPR(row.pr.id) }, onSnooze: {}, onMute: {},
                                                   onDismiss: { dismissPR(row.pr.id) }, onHover: { _ in }).content
                    line.meta = [line.meta, row.events.last.map { Self.ago($0.at) }].compactMap { $0 }.joined(separator: " · ")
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
        if let more = model.moreCount {
            return PopupContent(level: .needsYou, symbol: "tray.full", state: "\(more) more need attention",
                                detail: "Open the window to see them all.",
                                primary: PopupAction(title: "Open Window", symbol: "arrow.up.right.square", prominent: true,
                                                     help: "Open the PullPing window", run: onOpen),
                                behavior: .neverOpens)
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
