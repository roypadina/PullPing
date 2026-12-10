import AppKit
import SwiftUI

// Pop-up kit, part 2 of 2: shapes. App-neutral: it knows `PopupContent`, `PopupTheme` and the app's style enum under the name
// `PopupShape` (the app declares `typealias PopupShape = <its style enum>`). A new shape is one enum case, its geometry entry
// below, one view (a `…Card` property) and one line in `PopupView.body`'s switch. The Digest is the one group shape (the group
// block): it draws `content.rows`, one line each, that open in place on a click (`PopupBlockState`, `PopupBlockLayout`).

/// A button in a pop-up. `run` nil: a plain label (e.g. "+2").
struct PopupAction {
    enum Display { case titleAndIcon, title, icon }
    var title: String
    var symbol: String?
    var display = Display.titleAndIcon
    /// The one filled button (the level hue); the rest have a soft fill.
    var prominent = false
    /// Horizontal padding: narrower for icon-only buttons next to long ones.
    var padding: CGFloat = 10
    /// Room first when the row is full (long titles truncate last).
    var priority: Double = 0
    var help: String?
    var run: (() -> Void)?
}

/// What a pop-up shows; every shape draws the same content.
struct PopupContent {
    enum Behavior {
        /// Capsule and Island collapse to one row and open on hover or the pin.
        case collapsible
        /// A message to read: open in every shape, no pin.
        case alwaysOpen
        /// A summary: one row in every compact shape, no pin.
        case neverOpens
    }

    var level: PopupLevel
    var symbol: String
    /// What it is about, in words ("Review requested"); never colour alone.
    var state: String
    /// Added to `state` where there is room ("3 updates").
    var stateDetail: String?
    var title: String?
    /// "acme/api #214".
    var meta: String?
    /// The latest line, or a message's text.
    var detail: String?
    var detailLines = 1
    /// Trailing label, e.g. the account.
    var badge: (text: String, symbol: String)?
    /// The main action: the Capsule keeps it in its top row, so it never moves when the pill opens.
    var primary: PopupAction?
    var actions: [PopupAction] = []
    var behavior = Behavior.collapsible
    /// Digest: one row per item, newest first (each row's level, symbol, state, meta, title, detail and actions). It shows at
    /// most `PopupBlockLayout.maxRows` and as many as fit, then "+N more".
    var rows: [PopupContent] = []
    /// A Digest row's identity: its open state follows it when rows are added or move.
    var id = ""
    /// A Digest row that starts open (it needs reading or an answer); a click can still close it.
    var urgent = false
    /// Spoken by VoiceOver for the collapsed row.
    var accessibilityLabel: String {
        [state, stateDetail, title, meta].compactMap { $0 }.joined(separator: ", ")
    }
}

/// Geometry: the open height, the collapsed row's height (nil: never collapses) and the transparent inset a compact shape keeps
/// around itself for its shadow (sides and bottom). Widths come from the app.
extension PopupShape {
    var expandedHeight: CGFloat {
        switch self {
        case .hairline: 120
        case .capsule: 116
        case .island: 128
        case .digest: PopupBlockLayout.maxHeight
        }
    }

    var collapsedHeight: CGFloat? {
        switch self {
        case .hairline: nil
        case .capsule: 44
        case .island: 36
        case .digest: nil
        }
    }

    /// Hairline uses the window's own shadow; the rest draw theirs inside this transparent inset.
    var inset: CGFloat { self == .hairline ? 0 : 24 }
}

/// A pop-up in its shape and the environment's `popupTheme`, inside a fixed frame (`width` + 2 × inset by open height + inset),
/// top-centred: a Capsule or Island opens inside it and the empty area stays transparent (clicks pass through it).
struct PopupView: View {
    let shape: PopupShape
    let content: PopupContent
    var width: CGFloat
    var pinned = false
    /// Review renders and Guide pictures: a compact shape drawn open, without hover.
    var forceExpanded = false
    /// A click on the body (nil: none, e.g. a message).
    var onTap: (() -> Void)?
    var onDismiss: () -> Void
    var onPin: () -> Void = {}
    /// Hover started, or ended (0.3 s after the pointer left).
    var onHover: (Bool) -> Void = { _ in }
    /// The Digest's open rows and the room the screen leaves it; nil: a fresh state (renders, pictures).
    var block: PopupBlockState?

    @Environment(\.popupTheme) var theme
    @Environment(\.colorSchemeContrast) var contrast
    @Environment(\.accessibilityReduceMotion) var reduceMotion
    @Environment(\.self) var environment
    @State var hovering = false
    @State var hoverGeneration = 0
    /// The block's state when the app passes none, kept across updates.
    @State var ownBlock = PopupBlockState()

    var body: some View {
        Group {
            switch shape {
            case .hairline: hairlineCard
            case .capsule: capsuleCard
            case .island: islandCard
            case .digest: digestCard
            }
        }
        .frame(width: width + 2 * shape.inset, height: min(shape.expandedHeight, blockState.room) + shape.inset, alignment: .top)
        .onChange(of: hovering) { _, inside in onHover(inside) }
    }

    // MARK: Hairline

    var hairlineCard: some View {
        let shapeView = RoundedRectangle(cornerRadius: theme.cardRadius, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 6) {
                stateLabel(withDetail: true).layoutPriority(1)
                if let meta = content.meta {
                    Text(verbatim: meta).font(theme.metaFont).foregroundStyle(tint(theme.secondaryInk)).lineLimit(1).truncationMode(.middle)
                }
                Spacer(minLength: 4)
                closeButton
            }
            .padding(.trailing, -6)
            mainText(titleFont: theme.titleFont, lines: content.detailLines).padding(.top, 4)
            Spacer(minLength: 6)
            actionRow(includePrimary: true, plain: true, badge: true).padding(.leading, -8)
        }
        .padding(.horizontal, 16).padding(.vertical, 10)
        .frame(width: width, height: shape.expandedHeight, alignment: .topLeading)
        .background(surface(shapeView))
        .clipShape(shapeView)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shapeView, onTap: onTap))
    }

    // MARK: Capsule

    var capsuleCard: some View {
        let open = isOpen
        let shapeView = RoundedRectangle(cornerRadius: theme.capsuleRadius, style: .continuous)
        let row = shape.collapsedHeight ?? 44
        return VStack(alignment: .leading, spacing: 0) {
            // The top row stays put when the pill opens: the primary action never moves under the pointer.
            HStack(spacing: 8) {
                stateLabel(withDetail: false).fixedSize(horizontal: content.title == nil, vertical: false)
                    .layoutPriority(content.title == nil ? 1 : 0)
                if let title = content.title {
                    Text(verbatim: title).font(theme.rowTitleFont).foregroundStyle(tint(theme.ink)).lineLimit(1)
                        .frame(minWidth: 90, maxWidth: .infinity, alignment: .leading)
                } else {
                    Spacer(minLength: 4)
                }
                if let primary = content.primary { button(primary, plain: false) }
                if pinnable { pinButton }
                closeButton
            }
            .frame(height: row)
            .accessibilityElement(children: .contain)
            if open {
                VStack(alignment: .leading, spacing: 8) {
                    if content.title != nil {
                        HStack(spacing: 6) {
                            Text(verbatim: [content.meta, content.stateDetail, content.detail].compactMap { $0 }.joined(separator: " · "))
                                .lineLimit(1).truncationMode(.tail)
                            if let badge = content.badge {
                                Spacer(minLength: 4)
                                badgeView(badge)
                            }
                        }
                        .font(theme.metaFont).foregroundStyle(tint(theme.secondaryInk))
                    } else {
                        mainText(titleFont: theme.rowTitleFont, lines: min(content.detailLines, 2))
                    }
                    actionRow(includePrimary: false, plain: false, badge: false)
                }
                .padding(.bottom, 12)
                .transition(.opacity)
            }
        }
        .padding(.leading, 16).padding(.trailing, 10)
        .frame(width: width, height: open ? shape.expandedHeight : row, alignment: .topLeading)
        .background(surface(shapeView))
        .clipShape(shapeView)
        .shadow(color: theme.shadow, radius: 12, y: 6)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shapeView, onTap: onTap))
        .animation(openAnimation, value: open)
    }

    // MARK: Island

    var islandCard: some View {
        let open = isOpen
        let shapeView = RoundedRectangle(cornerRadius: open ? theme.islandOpenRadius : theme.islandRadius, style: .continuous)
        let row = shape.collapsedHeight ?? 36
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 7) {
                stateLabel(withDetail: open).fixedSize(horizontal: !(content.title != nil && !open), vertical: false)
                // Collapsed, the row names the item; open, the title has its own line and the row shows the meta line.
                if let line = open ? content.meta : content.title {
                    Text(verbatim: line)
                        .font(open ? theme.metaFont : theme.rowTitleFont)
                        .foregroundStyle(tint(open ? theme.secondaryInk : theme.ink))
                        .lineLimit(1).truncationMode(open ? .middle : .tail)
                        .layoutPriority(-1)
                }
                Spacer(minLength: 6)
                if content.behavior == .neverOpens, let primary = content.primary { button(primary, plain: false) }
                if pinnable { pinButton }
                closeButton
            }
            .frame(height: row)
            if open {
                VStack(alignment: .leading, spacing: 0) {
                    mainText(titleFont: theme.titleFont, lines: min(content.detailLines, 2))
                    Spacer(minLength: 8)
                    actionRow(includePrimary: true, plain: false, badge: true)
                }
                .padding(.bottom, 14)
                .transition(.opacity)
            }
        }
        .padding(.leading, 16).padding(.trailing, 8)
        .frame(width: width, height: open ? shape.expandedHeight : row, alignment: .topLeading)
        .background(shapeView.fill(tint(theme.islandFill)))
        .clipShape(shapeView)
        .overlay { if contrast == .increased { shapeView.strokeBorder(tint(theme.ink), lineWidth: 2) } }
        .shadow(color: theme.islandShadow, radius: 12, y: 6)
        // Always dark, set in the view (not the window's appearance) so offscreen renders and Guide pictures match.
        .environment(\.colorScheme, .dark)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shapeView, onTap: onTap))
        .animation(openAnimation, value: open)
    }

    // MARK: Digest

    var blockState: PopupBlockState { block ?? ownBlock }

    /// The group block: a header, a row per item divided by hairlines, then "+N more" and the one filled button. Its top stays
    /// put; a click that opens or closes a row only grows or shrinks it downward. Hover never changes its size.
    var digestCard: some View {
        let shapeView = RoundedRectangle(cornerRadius: theme.cardRadius, style: .continuous)
        let state = blockState
        let rows = content.rows.isEmpty ? [content] : content.rows
        let shown = state.shown(rows)
        let more = rows.count - shown
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 7) {
                Text(Image(systemName: content.symbol)).foregroundStyle(signal).accessibilityHidden(true)
                Text(verbatim: content.state).font(theme.rowTitleFont).foregroundStyle(theme.ink)
                if let detail = content.stateDetail { Text(verbatim: "· " + detail).foregroundStyle(theme.secondaryInk) }
                Spacer(minLength: 4)
                closeButton
            }
            .font(theme.metaFont).lineLimit(1)
            .frame(height: PopupBlockLayout.header)
            .accessibilityElement(children: .contain)
            .accessibilityLabel([content.state, content.stateDetail].compactMap { $0 }.joined(separator: ", "))
            .accessibilityAddTraits(.isHeader)
            ForEach(rows.prefix(shown), id: \.id) { row in
                hairline
                digestRow(row, open: state.isOpen(row), toggle: state.always ? nil : { state.toggle(row) })
            }
            hairline
            HStack(spacing: 8) {
                if more > 0 { Text(verbatim: "+\(more) more").font(theme.metaFont).foregroundStyle(theme.secondaryInk).lineLimit(1) }
                Spacer(minLength: 4)
                if let primary = content.primary { button(primary, plain: false) }
            }
            .frame(height: PopupBlockLayout.footer - PopupBlockLayout.divider)
        }
        .padding(.leading, 15).padding(.trailing, 10)
        .frame(width: width, height: state.height(rows), alignment: .topLeading)
        .background(surface(shapeView))
        .clipShape(shapeView)
        .shadow(color: theme.shadow, radius: 12, y: 6)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shapeView, onTap: onTap))
        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: state.expanded)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: state.closed)
        .accessibilityElement(children: .contain)
        .accessibilityLabel(content.state)
    }

    var hairline: some View {
        Rectangle().fill(contrast == .increased ? theme.ink : theme.stroke).frame(height: PopupBlockLayout.divider).accessibilityHidden(true)
    }

    /// One block row. Its top line never moves: symbol, state and meta, the title below, its main action drawn unfilled (the
    /// footer holds the card's one filled button) and the chevron. Open, it adds the detail and the rest of its buttons below.
    /// `toggle` nil: Always expanded, no chevron. A click on the row runs `toggle`. A message's text gets 3 lines, others 2.
    func digestRow(_ row: PopupContent, open: Bool, toggle: (() -> Void)?) -> some View {
        let hue = tint(theme.hue(row.level))
        let all = [row.primary].compactMap { $0 } + row.actions
        let mainIndex = all.firstIndex { $0.prominent } ?? (row.primary == nil ? nil : 0)
        var main = mainIndex.map { all[$0] }
        main?.prominent = false
        let rest = all.enumerated().filter { $0.offset != mainIndex }.map { var a = $0.element; a.prominent = false; return a }
        let lines = PopupBlockLayout.detailLines(row)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Text(Image(systemName: row.symbol)).font(theme.rowTitleFont).foregroundStyle(hue).frame(width: 18)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 2) {
                    HStack(spacing: 6) {
                        Text(verbatim: row.state).font(theme.stateFont).foregroundStyle(hue).layoutPriority(1)
                        if let meta = row.meta { Text(verbatim: meta).font(theme.metaFont).foregroundStyle(theme.secondaryInk).truncationMode(.middle) }
                    }
                    if let title = row.title { Text(verbatim: title).font(theme.rowTitleFont).foregroundStyle(theme.ink) }
                }
                .lineLimit(1)
                .accessibilityElement(children: .combine)
                Spacer(minLength: 4)
                if let main { button(main, plain: false) }
                if let toggle {
                    iconButton(open ? "chevron.up" : "chevron.down", label: open ? "Hide Details" : "Show Details",
                               help: open ? "Hide the details and buttons" : "Show the details and buttons", action: toggle)
                } else {
                    Color.clear.frame(width: 22, height: 22).accessibilityHidden(true)  // buttons stay in one column
                }
            }
            .frame(height: PopupBlockLayout.row - PopupBlockLayout.divider)
            .contentShape(Rectangle())
            .onTapGesture { toggle?() }
            if open {
                VStack(alignment: .leading, spacing: 6) {
                    Text(verbatim: row.detail ?? "").font(theme.metaFont).foregroundStyle(theme.secondaryInk).lineLimit(lines)
                        .help(row.detail ?? "")
                        .frame(maxWidth: .infinity, minHeight: 15 * CGFloat(lines), maxHeight: 15 * CGFloat(lines), alignment: .topLeading)
                    HStack(spacing: 6) {
                        ForEach(Array(rest.enumerated()), id: \.offset) { _, action in button(action, plain: false) }
                    }
                    .frame(height: 26)
                }
                .padding(.leading, 26)
                .frame(height: PopupBlockLayout.openHeight(row) - PopupBlockLayout.row, alignment: .top)
                .transition(.opacity)
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(row.accessibilityLabel + (toggle == nil ? "" : open ? ", open" : ", closed"))
    }

    // MARK: Shared parts

    /// Capsule and Island: open while hovered or pinned; a message is always open, a summary never.
    var isOpen: Bool {
        switch content.behavior {
        case .alwaysOpen: true
        case .neverOpens: shape.collapsedHeight == nil
        case .collapsible: shape.collapsedHeight == nil || forceExpanded || hovering || pinned
        }
    }

    var pinnable: Bool { shape.collapsedHeight != nil && content.behavior == .collapsible }
    var openAnimation: Animation? { reduceMotion ? nil : .spring(duration: 0.3) }

    /// A token as this shape draws it: the Island resolves dynamic colours as dark (they follow the window, not the view).
    func tint(_ color: Color) -> Color {
        guard shape == .island else { return color }
        var dark = environment
        dark.colorScheme = .dark
        return Color(color.resolve(in: dark))
    }

    var signal: Color { tint(theme.hue(content.level)) }

    /// Symbol and word in the level hue: the state never rests on colour.
    func stateLabel(withDetail: Bool) -> some View {
        HStack(spacing: 5) {
            Text(Image(systemName: content.symbol)).accessibilityHidden(true)
            Text(verbatim: withDetail ? [content.state, content.stateDetail].compactMap { $0 }.joined(separator: " · ") : content.state)
        }
        .font(theme.stateFont)
        .foregroundStyle(signal)
        .lineLimit(1)
    }

    /// Title and detail, or a message's text.
    @ViewBuilder func mainText(titleFont: Font, lines: Int) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            if let title = content.title {
                Text(verbatim: title).font(titleFont).foregroundStyle(tint(theme.ink)).lineLimit(1)
            }
            if let detail = content.detail {
                Text(verbatim: detail).font(theme.metaFont).foregroundStyle(tint(theme.secondaryInk)).lineLimit(lines).help(detail)
            }
        }
    }

    func badgeView(_ badge: (text: String, symbol: String)) -> some View {
        HStack(spacing: 3) {
            Text(Image(systemName: badge.symbol)).accessibilityHidden(true)
            Text(verbatim: badge.text)
        }
        .font(theme.smallFont).foregroundStyle(tint(theme.secondaryInk)).lineLimit(1).fixedSize()
    }

    /// The button row; `badge`: the trailing label after a spacer.
    func actionRow(includePrimary: Bool, plain: Bool, badge: Bool) -> some View {
        HStack(spacing: 6) {
            if includePrimary, let primary = content.primary { button(primary, plain: plain) }
            ForEach(Array(content.actions.enumerated()), id: \.offset) { _, action in button(action, plain: plain) }
            if badge, let value = content.badge {
                Spacer(minLength: 4)
                badgeView(value)
            }
        }
    }

    @ViewBuilder func button(_ action: PopupAction, plain: Bool) -> some View {
        if let run = action.run {
            Button(action: run) {
                switch (action.display, action.symbol) {
                case (.icon, let symbol?): Text(Image(systemName: symbol)).fixedSize()  // never squeezed away by long titles
                case (.titleAndIcon, let symbol?): HStack(spacing: 5) { Text(Image(systemName: symbol)); Text(verbatim: action.title).lineLimit(1) }
                default: Text(verbatim: action.title).lineLimit(1)
                }
            }
            .buttonStyle(PopupButtonStyle(theme: theme, signal: signal, ink: tint(theme.ink), onSignal: tint(theme.onSignal),
                                          prominent: action.prominent, plain: plain, padding: action.padding))
            .help(action.help ?? action.title)
            .accessibilityLabel(action.title)
            .layoutPriority(action.priority)
        } else {
            Text(verbatim: action.title).font(theme.buttonFont).foregroundStyle(tint(theme.secondaryInk)).fixedSize()
                .help(action.help ?? action.title)
                .accessibilityLabel(action.help ?? action.title)
        }
    }

    func iconButton(_ symbol: String, label: String, help: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(Image(systemName: symbol)).font(theme.iconFont).frame(width: 22, height: 22).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .foregroundStyle(tint(theme.secondaryInk))
        .help(help)
        .accessibilityLabel(label)
    }

    var closeButton: some View { iconButton("xmark", label: "Dismiss", help: "Dismiss", action: onDismiss) }

    var pinButton: some View {
        iconButton(pinned ? "pin.fill" : "pin", label: pinned ? "Collapse" : "Keep Open",
                   help: pinned ? "Let it collapse when the pointer leaves" : "Keep it open", action: onPin)
    }

    /// Glass card with a neutral edge (never a level hue); opaque with a 2 pt `ink` edge under Increase Contrast. The system
    /// makes the material opaque under Reduce Transparency.
    func surface<S: InsettableShape>(_ shape: S) -> some View {
        ZStack {
            if contrast == .increased {
                shape.fill(theme.surfaceOpaque)
            } else {
                shape.fill(theme.material)
                shape.fill(theme.surfaceTint)
            }
        }
        .overlay(shape.strokeBorder(contrast == .increased ? theme.ink : theme.stroke, lineWidth: contrast == .increased ? 2 : theme.strokeWidth))
    }
}

/// A group block's rows: one opened by a click at a time (an accordion), or all open (`always`). An urgent row starts open
/// and stays open until its own click closes it.
@MainActor @Observable final class PopupBlockState {
    var expanded: String?
    /// Urgent rows a click closed.
    var closed: Set<String> = []
    var always = false
    /// The card's height the screen leaves (visible frame minus margins and the shadow inset); rows that don't fit fold into "+N more".
    var room: CGFloat = .greatestFiniteMagnitude

    init(always: Bool = false) { self.always = always }

    func isOpen(_ row: PopupContent) -> Bool { always || expanded == row.id || (row.urgent && !closed.contains(row.id)) }

    /// A click on a row: a closed one opens and the row a click opened before closes; an open one closes.
    func toggle(_ row: PopupContent) {
        if isOpen(row) {
            if expanded == row.id { expanded = nil }
            if row.urgent { closed.insert(row.id) }
        } else {
            expanded = row.id
            closed.remove(row.id)
        }
    }

    func rowHeight(_ row: PopupContent) -> CGFloat { isOpen(row) ? PopupBlockLayout.openHeight(row) : PopupBlockLayout.row }
    func shown(_ rows: [PopupContent]) -> Int { PopupBlockLayout.shown(rows.map(rowHeight), room: room) }
    func height(_ rows: [PopupContent]) -> CGFloat { PopupBlockLayout.height(rows.map(rowHeight), shown: shown(rows)) }
}

/// The group block's geometry, pure: header, rows (each with its hairline above), footer (hairline, "+N more", the button).
enum PopupBlockLayout {
    static let maxRows = 5
    static let header: CGFloat = 36
    static let divider: CGFloat = 1
    static let row: CGFloat = 50
    /// An open row: its top line, a 2-line detail and the button row; a message's 3-line text adds `extraLine`.
    static let openRow: CGFloat = 122
    static let extraLine: CGFloat = 15
    static let footer: CGFloat = 44
    /// Five open messages: the block's panel never needs more.
    static var maxHeight: CGFloat { height(Array(repeating: openRow + extraLine, count: maxRows), shown: maxRows) }

    static func detailLines(_ row: PopupContent) -> Int { row.detailLines > 2 ? 3 : 2 }
    static func openHeight(_ row: PopupContent) -> CGFloat { openRow + (detailLines(row) > 2 ? extraLine : 0) }

    /// Rows shown (each at its height, hairline included): at most `maxRows`, and only as many as fit `room` (at least one).
    static func shown(_ heights: [CGFloat], room: CGFloat) -> Int {
        var count = min(heights.count, maxRows)
        while count > 1, height(heights, shown: count) > room { count -= 1 }
        return count
    }

    static func height(_ heights: [CGFloat], shown: Int) -> CGFloat { header + heights.prefix(shown).reduce(0, +) + footer }
}

/// The pop-up's buttons. Custom on purpose: the panel is never key, so system `.borderedProminent` buttons would draw in their
/// grey inactive look. `prominent` fills with the level hue (one per pop-up); the rest have a soft fill and no outline (an edge
/// only under Increase Contrast). `plain` (Hairline): flat until hovered.
struct PopupButtonStyle: ButtonStyle {
    let theme: PopupTheme
    let signal: Color
    let ink: Color
    let onSignal: Color
    var prominent = false
    var plain = false
    var padding: CGFloat = 10

    func makeBody(configuration: Configuration) -> some View {
        PopupButtonBody(cfg: configuration, style: self)
    }

    private struct PopupButtonBody: View {
        let cfg: Configuration
        let style: PopupButtonStyle
        @State private var hover = false
        @Environment(\.colorSchemeContrast) private var contrast

        var body: some View {
            let shape = RoundedRectangle(cornerRadius: style.theme.buttonRadius, style: .continuous)
            let rest = style.plain ? 0 : style.theme.buttonFill
            let fill = hover ? rest + (style.theme.buttonHoverFill - style.theme.buttonFill) : rest
            cfg.label
                .font(style.theme.buttonFont)
                .padding(.horizontal, style.padding)
                .padding(.vertical, 4)
                .foregroundStyle(style.prominent ? style.onSignal : style.ink)
                .background(shape.fill(style.prominent ? style.signal : style.ink.opacity(fill)))
                .overlay(shape.strokeBorder(contrast == .increased && !style.prominent ? style.ink : .clear, lineWidth: 1.5))
                .opacity(style.prominent && hover ? 0.92 : 1)  // never brighten the fill: the text would lose contrast
                .scaleEffect(cfg.isPressed ? 0.97 : 1)
                .contentShape(shape)
                .onHover { hover = $0 }
        }
    }
}

/// Hover opens a compact pop-up; it ends 0.3 s after the pointer leaves, so a pass across the edge doesn't flicker it. The hit
/// area is the card's shape, not the transparent inset around it.
struct HoverOpen<S: Shape>: ViewModifier {
    @Binding var hovering: Bool
    @Binding var generation: Int
    let shape: S
    let onTap: (() -> Void)?

    func body(content: Content) -> some View {
        content
            .contentShape(shape)
            .onTapGesture { onTap?() }
            .onHover { inside in
                generation += 1
                if inside {
                    hovering = true
                } else {
                    let mine = generation
                    Task { @MainActor in
                        try? await Task.sleep(for: .milliseconds(300))
                        if generation == mine { hovering = false }
                    }
                }
            }
    }
}
