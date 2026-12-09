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

    /// Height the stack reserves: a compact style's row unless it stays open (pinned, a note); the summary never opens.
    var visualHeight: CGFloat {
        guard let collapsed = style.collapsed else { return style.expanded.height }
        return moreCount == nil && (pinned || note != nil) ? style.expanded.height : collapsed.height
    }

    init(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, moreCount: Int? = nil, actions: [PanelAction] = []) {
        self.pr = pr; self.events = events; self.alert = alert; self.account = account; self.moreCount = moreCount; self.actions = actions
    }
}

/// Per-style geometry. Capsule and Island keep a fixed panel frame (the open size plus a transparent inset for their
/// SwiftUI shadow); the shape opens inside it. The window server passes clicks through fully transparent pixels (MeetAlert
/// spike 2026-12-09), so the empty area never blocks what is below. Never set `ignoresMouseEvents`: even `false` turns that off.
extension AlertStyle {
    var expanded: CGSize {
        switch self {
        case .hairline: CGSize(width: Theme.panelWidth, height: Theme.panelHeight)
        case .capsule: CGSize(width: Theme.panelWidth, height: 116)
        case .island: CGSize(width: Theme.panelWidth, height: 128)
        }
    }

    var collapsed: CGSize? {
        switch self {
        case .hairline: nil
        case .capsule: CGSize(width: Theme.panelWidth, height: 44)
        case .island: CGSize(width: Theme.panelWidth, height: 36)
        }
    }

    var inset: CGFloat { collapsed == nil ? 0 : 24 }  // sides and bottom; the top edge stays put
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
    private(set) var lastPreviewCase = PopupCase.review
    var isPreviewShowing: Bool { active.contains { $0.prID == Self.previewID } }

    /// `actions`: Run and Handle with Agent buttons, offers first.
    func show(pr: TrackedPR, events: [PREvent], alert: Bool, account: String?, autoHide: Int, actions: [PanelAction] = []) {
        if let index = active.firstIndex(where: { $0.prID == pr.id }) {
            let model = active[index].model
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
            if !model.pinned, model.actions.contains(where: { !Self.handlerIDs.contains($0.id) }) {  // an offer to answer opens it
                model.pinned = true
                reflow()
            }
            scheduleHide(index, seconds: autoHide)
            announce(model)
            return
        }
        if overflow.contains(pr.id) { return }
        if active.count >= Self.maxSlots, isPreviewShowing { dismiss(prID: Self.previewID) }  // a preview never takes a real slot
        if active.count >= Self.maxSlots {
            overflow.insert(pr.id)
            if let summary = active.last, summary.prID == nil {
                summary.model.moreCount = overflow.count
            } else if let last = active.last?.prID {
                overflow.insert(last)
                remove(at: active.count - 1, reflow: false)
                add(prID: nil, PanelModel(pr: pr, events: [], alert: true, account: nil, moreCount: overflow.count), autoHide: autoHide)
            }
            return
        }
        add(prID: pr.id, PanelModel(pr: pr, events: events, alert: alert, account: account, actions: actions), autoHide: autoHide)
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
        lastPreviewCase = c
        add(prID: Self.previewID, PanelModel.sample(c), autoHide: 0, style: style)
    }

    /// Handle with Agent's buttons on an open panel, swapped in place (a found session arrived); no panel, nothing.
    func replaceHandlerActions(prID: String, _ actions: [PanelAction]) {
        // Only on a panel whose events show the handler (its kinds), as `Store.show` decides.
        guard let model = active.first(where: { $0.prID == prID })?.model, store?.handler.handlerEvent(in: model.events) != nil else { return }
        let handlerIDs: Set<UUID> = [Automation.handlerID, Automation.handlerResumeActionID, Automation.handlerMenuActionID]
        model.actions = model.actions.filter { !handlerIDs.contains($0.id) } + actions
    }

    func dismiss(prID: String) {
        overflow.remove(prID)
        if let index = active.firstIndex(where: { $0.prID == prID }) { remove(at: index) }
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
        for entry in active.reversed() {
            // Review asks only; a draft keeps its panel (it never waits on me, so the check would close it unread), and so does
            // one with an automation offer (its Run button would go before it can be used).
            guard let prID = entry.prID, prID != Self.previewID, entry.model.note == nil, prs[prID]?.isDraft != true,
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
                if let prID { store.open(prID) } else { close(); MainWindow.shared.show() }
            },
            onSnooze: { [weak self] in
                guard let prID, !preview else { return close() }
                Self.popUpSnoozeMenu { self?.store?.snooze([prID], $0) }
            },
            onMute: { [weak self] in if preview { close() } else if let prID { self?.store?.setMuted([prID], true) } },
            onDismiss: close,
            onHover: { [weak self, weak panel] hovering in
                guard let self, let index = self.active.firstIndex(where: { $0.panel === panel }) else { return }
                if hovering {
                    self.active[index].hide?.cancel()
                    panel?.orderFrontRegardless()  // an open Capsule or Island overlaps the panels below it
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
        active.append(Entry(prID: prID, panel: panel, model: model))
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
        guard !active[index].model.alert, !active[index].model.pinned, let prID = active[index].prID else { return }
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
    /// Capsule or Island opens over the panels below instead of moving them.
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


/// A notification panel in its style (`NotificationStyles.swift` draws the three cards). Every symbol is `Text(Image(…))` and every
/// hue goes through `signal`, so an always-dark Island tints right in light mode too.
struct NotificationContent: View {
    let model: PanelModel
    let onOpen: () -> Void
    let onSnooze: () -> Void
    let onMute: () -> Void
    let onDismiss: () -> Void
    let onHover: (Bool) -> Void
    var onPin: () -> Void = {}
    /// Review renders and Guide pictures: a Capsule or Island drawn open, without hover.
    var forceExpanded = false

    @Environment(\.colorSchemeContrast) var contrast
    @Environment(\.accessibilityReduceMotion) var reduceMotion
    @Environment(\.self) var environment  // Island resolves its hues as dark
    @State var hovering = false
    @State var hoverGeneration = 0

    var body: some View {
        Group {
            switch model.style {
            case .hairline: hairlineCard
            case .capsule: capsuleCard
            case .island: islandCard
            }
        }
        .frame(width: model.style.panelSize.width, height: model.style.panelSize.height, alignment: .top)
        .onChange(of: hovering) { _, inside in onHover(inside) }
    }

    /// Capsule and Island: open while hovered or pinned; a note is always open, the "+N more" summary never.
    var isOpen: Bool { model.moreCount == nil && (forceExpanded || hovering || model.pinned || model.note != nil) }
    /// The pin is only on what can collapse.
    var pinnable: Bool { model.style.collapsed != nil && model.note == nil && model.moreCount == nil }
    var isPR: Bool { model.note == nil && model.moreCount == nil }

    var latest: PREvent? { model.events.last }
    /// The event that asks the most of me (`Notify.lead`): the panel's title, symbol and hue.
    var lead: (event: PREvent, reason: NeedReason?)? { Notify.lead(model.events, pr: model.pr) }
    var hue: Color {
        model.moreCount != nil || model.note != nil ? Theme.needsYou : lead.map { $0.reason?.look.hue ?? $0.event.kind.hue } ?? Theme.neutral
    }
    /// `hue` and the filled button's text, resolved as dark on an Island (dynamic colours follow the window, not the view).
    var signal: Color { model.style == .island ? dark(hue) : hue }
    var ink: Color { model.style == .island ? dark(Theme.onSignal) : Theme.onSignal }
    private func dark(_ color: Color) -> Color {
        var env = environment
        env.colorScheme = .dark
        return Color(color.resolve(in: env))
    }

    var symbol: String {
        model.note != nil ? "bolt.fill" : model.moreCount != nil ? "tray.full" : lead.map { $0.reason?.look.symbol ?? $0.event.kind.symbol } ?? "bell"
    }
    /// The reason ("Re-review needed"), not the event kind; an offer on an event that asks nothing keeps the kind's label.
    var title: String {
        if let note = model.note { return note.title }
        if let more = model.moreCount { return "\(more) more need attention" }
        return lead.map { $0.reason?.panelTitle ?? $0.event.kind.label } ?? "Update"
    }
    var kindLine: String { model.events.count > 1 ? "\(title) · \(model.events.count) updates" : title }
    var repoLine: String { "\(model.pr.repo) #\(model.pr.number)" }
    var eventLine: String? { latest.map { $0.summary.isEmpty ? $0.line : "\($0.actor): \($0.summary)" } }
    var noun: String { model.pr.isIssue ? "issue" : "pull request" }
    var openAnimation: Animation? { reduceMotion ? nil : .spring(duration: 0.3) }

    /// Symbol and word in the hue: the state never rests on colour.
    func kindLabel(_ text: String, size: CGFloat) -> some View {
        HStack(spacing: 5) {
            Text(Image(systemName: symbol)).accessibilityHidden(true)
            Text(verbatim: text)
        }
        .font(.system(size: size, weight: .semibold))
        .foregroundStyle(signal)
        .lineLimit(1)
    }

    func iconButton(_ name: String, label: String, help: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(Image(systemName: name)).font(.system(size: 11, weight: .semibold)).frame(width: 22, height: 22).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .foregroundStyle(.secondary)
        .help(help)
        .accessibilityLabel(label)
    }

    var closeButton: some View { iconButton("xmark", label: "Dismiss", help: "Dismiss this notification", action: onDismiss) }

    var pinButton: some View {
        iconButton(model.pinned ? "pin.fill" : "pin", label: model.pinned ? "Collapse" : "Keep Open",
                   help: model.pinned ? "Let it collapse when the pointer leaves" : "Keep this notification open", action: onPin)
    }

    /// Run buttons need the room: the other buttons go icon-only (help and VoiceOver keep their words), the account goes.
    var compact: Bool { !model.actions.isEmpty && model.moreCount == nil }

    func openButton(plain: Bool) -> some View {
        Button(action: onOpen) {
            Label { Text(model.moreCount == nil ? "Open" : "Open Window") } icon: { Text(Image(systemName: "arrow.up.right.square")) }
        }
        .labelStyle(CompactLabelStyle(compact: compact))
        .buttonStyle(SignalButtonStyle(signal: signal, ink: ink, prominent: !compact, plain: plain, padding: compact ? 7 : 10))
        .help(model.moreCount == nil ? "Open the \(noun) in the browser" : "Open the PullPing window")
    }

    var account: some View {
        HStack(spacing: 3) {
            Text(Image(systemName: "person.crop.circle")).accessibilityHidden(true)
            Text(verbatim: model.account ?? "")
        }
        .font(.system(size: 11)).foregroundStyle(.secondary).lineLimit(1).fixedSize()
    }

    /// The button row: a note's buttons (the first filled), or Open, Run ×2 (+N), Handle with Agent's chevron, Snooze… and Mute.
    /// `skipOpen`: the Capsule keeps Open in its top row, so it never moves when the pill opens.
    @ViewBuilder func actionRow(plain: Bool, skipOpen: Bool = false, showAccount: Bool = true) -> some View {
        HStack(spacing: 6) {
            if model.note != nil {
                ForEach(Array(model.actions.enumerated()), id: \.offset) { i, action in
                    Button { action.run(); onDismiss() } label: {
                        Label { Text(action.title) } icon: { Text(Image(systemName: action.symbol ?? "gearshape")) }
                    }
                    .buttonStyle(SignalButtonStyle(signal: signal, ink: ink, prominent: i == 0, plain: plain))  // one main action
                }
            } else {
                if !skipOpen { openButton(plain: plain) }
                if model.moreCount == nil {
                    let buttons = model.actions.filter { $0.menu == nil }
                    ForEach(Array(buttons.prefix(2).enumerated()), id: \.offset) { index, action in
                        Button { action.run(); onDismiss() } label: {
                            Label { Text(action.title).lineLimit(1) } icon: { Text(Image(systemName: "play.fill")) }
                        }
                        .buttonStyle(SignalButtonStyle(signal: signal, ink: ink, prominent: index == 0, plain: plain))
                        .help("\(action.title): start the agent in a terminal")
                        .layoutPriority(1)  // room first, so they truncate only when the row is really full
                    }
                    if buttons.count > 2 {
                        Text(verbatim: "+\(buttons.count - 2)").font(.callout).foregroundStyle(.secondary).fixedSize()
                            .help("More in the pull request's menu")
                            .accessibilityLabel("\(buttons.count - 2) more in the pull request's menu")
                    }
                    if let more = model.actions.first(where: { $0.menu != nil }) {
                        // An AppKit menu at the mouse (a SwiftUI Menu doesn't open reliably in a panel that is never key).
                        Button { if more.menu?().popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil) == true { onDismiss() } } label: {
                            Label { Text(more.title) } icon: { Text(Image(systemName: "chevron.down")) }
                        }
                        .labelStyle(.iconOnly)
                        .buttonStyle(SignalButtonStyle(signal: signal, ink: ink, plain: plain, padding: 4))
                        .help(more.title)
                    }
                    Button(action: onSnooze) { Label { Text("Snooze…") } icon: { Text(Image(systemName: "moon.zzz")) } }
                        .labelStyle(CompactLabelStyle(compact: compact, icon: false))
                        .buttonStyle(SignalButtonStyle(signal: signal, ink: ink, plain: plain, padding: compact ? 7 : 10))
                        .help("Snooze this \(noun)")
                    Button(action: onMute) {
                        Label { Text(model.pr.isIssue ? "Mute Issue" : "Mute PR") } icon: { Text(Image(systemName: "bell.slash")) }
                    }
                    .labelStyle(CompactLabelStyle(compact: compact, icon: false))
                    .buttonStyle(SignalButtonStyle(signal: signal, ink: ink, plain: plain, padding: compact ? 7 : 10))
                    .help("Stop notifications and reminders for this \(noun)")
                }
            }
            if showAccount && !compact && model.account != nil {
                Spacer(minLength: 4)
                account
            }
        }
    }

    /// Glass card with a neutral 1 pt edge (never the hue); opaque with a 2 pt edge under Increase Contrast (A11Y-12). The system
    /// makes the material opaque under Reduce Transparency.
    func surface<S: InsettableShape>(_ shape: S) -> some View {
        ZStack {
            if contrast == .increased { shape.fill(Color(nsColor: .windowBackgroundColor)) } else { shape.fill(.regularMaterial) }
        }
        .overlay(shape.strokeBorder(contrast == .increased ? AnyShapeStyle(.primary) : AnyShapeStyle(Color.primary.opacity(0.15)),
                                    lineWidth: contrast == .increased ? 2 : 1))
    }
}

/// Icon only when `compact`; otherwise the title, with the icon when `icon`.
private struct CompactLabelStyle: LabelStyle {
    var compact: Bool
    var icon = true

    @ViewBuilder func makeBody(configuration: Configuration) -> some View {
        if compact {
            Label(configuration).labelStyle(.iconOnly)
        } else if icon {
            Label(configuration)
        } else {
            Label(configuration).labelStyle(.titleOnly)
        }
    }
}

/// From MeetAlert: the app is never active and the panel never key, so system `.borderedProminent` buttons would draw in their
/// grey inactive look and lose the hue. `prominent` fills with the hue (one per panel); the rest have a soft fill and no outline
/// (an edge only under Increase Contrast). `plain` (Hairline): flat text buttons, a fill on hover.
struct SignalButtonStyle: ButtonStyle {
    var signal: Color
    /// Text on the filled button (`Theme.onSignal`, resolved as dark on an Island).
    var ink = Theme.onSignal
    var prominent = false
    var plain = false
    /// Horizontal; icon-only buttons next to agent buttons go narrower.
    var padding: CGFloat = 10

    func makeBody(configuration: Configuration) -> some View {
        SignalButtonBody(cfg: configuration, signal: signal, ink: ink, prominent: prominent, plain: plain, padding: padding)
    }

    private struct SignalButtonBody: View {
        let cfg: Configuration
        let signal: Color
        let ink: Color
        let prominent: Bool
        let plain: Bool
        let padding: CGFloat
        @State private var hover = false
        @Environment(\.colorSchemeContrast) private var contrast

        var body: some View {
            let shape = RoundedRectangle(cornerRadius: 7, style: .continuous)
            let rest: Double = plain ? 0 : 0.08
            cfg.label
                .font(.callout.weight(.semibold))
                .padding(.horizontal, padding)
                .padding(.vertical, 4)
                .foregroundStyle(prominent ? AnyShapeStyle(ink) : AnyShapeStyle(.primary))
                .background(shape.fill(prominent ? AnyShapeStyle(signal) : AnyShapeStyle(Color.primary.opacity(hover ? rest + 0.06 : rest))))
                .overlay(shape.strokeBorder(contrast == .increased && !prominent ? Color.primary : .clear, lineWidth: 1.5))
                .opacity(prominent && hover ? 0.92 : 1)  // never brighten the fill: the text would lose contrast
                .scaleEffect(cfg.isPressed ? 0.97 : 1)
                .contentShape(shape)
                .onHover { hover = $0 }
        }
    }
}
