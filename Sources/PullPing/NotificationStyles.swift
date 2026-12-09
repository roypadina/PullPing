import PullPingCore
import SwiftUI

/// The three panel looks (Settings › Pop-ups, one per `PopupCase`). Same content, buttons and hues in each; only shape and
/// density change. Capsule and Island collapse to one row and open on hover or the pin, so hover is never the only way in.
extension NotificationContent {
    // MARK: Hairline

    var hairlineCard: some View {
        let shape = RoundedRectangle(cornerRadius: 10, style: .continuous)
        let size = AlertStyle.hairline.expanded
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 6) {
                kindLabel(model.note != nil || model.moreCount != nil ? title : kindLine, size: 12).layoutPriority(1)
                if isPR {
                    Text(verbatim: repoLine).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                }
                Spacer(minLength: 4)
                closeButton
            }
            .padding(.trailing, -6)
            details(titleSize: 14, noteLines: 3).padding(.top, 4)
            Spacer(minLength: 6)
            actionRow(plain: true).padding(.leading, -8)
        }
        .padding(.horizontal, 16).padding(.vertical, 10)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(surface(shape))
        .clipShape(shape)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shape, onTap: isPR ? onOpen : nil))
    }

    /// Title and latest event, a note's text, or the summary's line.
    @ViewBuilder private func details(titleSize: CGFloat, noteLines: Int) -> some View {
        if let note = model.note {
            Text(verbatim: note.text).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(noteLines).help(note.text)
        } else if model.moreCount != nil {
            Text("Open the window to see them all.").font(.system(size: 12)).foregroundStyle(.secondary)
        } else {
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: model.pr.title).font(.system(size: titleSize, weight: .semibold)).lineLimit(1)
                if let eventLine { Text(verbatim: eventLine).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1) }
            }
        }
    }

    // MARK: Capsule

    var capsuleCard: some View {
        let open = isOpen
        let style = AlertStyle.capsule
        let size = open ? style.expanded : style.collapsed!
        let shape = RoundedRectangle(cornerRadius: 22, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            // The top row stays put when the pill opens: Open never moves under the pointer.
            HStack(spacing: 8) {
                kindLabel(title, size: 12).fixedSize(horizontal: !isPR, vertical: false).layoutPriority(isPR ? 0 : 1)
                if isPR {
                    Text(verbatim: model.pr.title).font(.system(size: 13, weight: .semibold)).lineLimit(1)
                        .frame(minWidth: 90, maxWidth: .infinity, alignment: .leading)
                } else {
                    Spacer(minLength: 4)
                }
                if model.note == nil { openButton(plain: false) }
                if pinnable { pinButton }
                closeButton
            }
            .frame(height: style.collapsed!.height)
            if open {
                VStack(alignment: .leading, spacing: 8) {
                    if isPR {
                        HStack(spacing: 6) {
                            Text(verbatim: [repoLine, model.events.count > 1 ? "\(model.events.count) updates" : nil, eventLine]
                                .compactMap { $0 }.joined(separator: " · "))
                                .lineLimit(1).truncationMode(.tail)
                            if model.account != nil {
                                Spacer(minLength: 4)
                                account
                            }
                        }
                        .font(.system(size: 12)).foregroundStyle(.secondary)
                    } else {
                        details(titleSize: 13, noteLines: 2)
                    }
                    actionRow(plain: false, skipOpen: true, showAccount: false)
                }
                .padding(.bottom, 12)
                .transition(.opacity)
            }
        }
        .padding(.leading, 16).padding(.trailing, 10)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(surface(shape))
        .clipShape(shape)
        .shadow(color: .black.opacity(0.3), radius: 12, y: 6)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shape, onTap: isPR ? onOpen : nil))
        .animation(openAnimation, value: open)
    }

    // MARK: Island

    var islandCard: some View {
        let open = isOpen
        let style = AlertStyle.island
        let size = open ? style.expanded : style.collapsed!
        let shape = RoundedRectangle(cornerRadius: open ? 20 : 18, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 7) {
                kindLabel(open ? (isPR ? kindLine : title) : title, size: 12)
                    .fixedSize(horizontal: !(isPR && !open), vertical: false)
                if isPR {
                    // Collapsed, the row names the item (Roy); open, the title has its own line.
                    Text(verbatim: open ? repoLine : model.pr.title)
                        .font(.system(size: open ? 12 : 13, weight: open ? .regular : .semibold))
                        .foregroundStyle(open ? AnyShapeStyle(.secondary) : AnyShapeStyle(.primary))
                        .lineLimit(1).truncationMode(open ? .middle : .tail)
                        .layoutPriority(-1)
                }
                Spacer(minLength: 6)
                if model.moreCount != nil { openButton(plain: false) }
                if pinnable { pinButton }
                closeButton
            }
            .frame(height: style.collapsed!.height)
            if open {
                VStack(alignment: .leading, spacing: 0) {
                    details(titleSize: 14, noteLines: 2)
                    Spacer(minLength: 8)
                    actionRow(plain: false)
                }
                .padding(.bottom, 14)
                .transition(.opacity)
            }
        }
        .padding(.leading, 16).padding(.trailing, 8)
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .background(shape.fill(Color.black))
        .clipShape(shape)
        .overlay { if contrast == .increased { shape.strokeBorder(Color.white, lineWidth: 2) } }
        .shadow(color: .black.opacity(0.45), radius: 12, y: 6)
        // Always dark, set in the view (not the panel's appearance) so offscreen renders and Guide pictures match.
        .environment(\.colorScheme, .dark)
        .modifier(HoverOpen(hovering: $hovering, generation: $hoverGeneration, shape: shape, onTap: isPR ? onOpen : nil))
        .animation(openAnimation, value: open)
    }
}

/// Hover opens a compact panel; it ends 0.3 s after the pointer leaves, so a pass across the edge doesn't flicker it. The hit
/// area is the card's shape, not the transparent inset around it. A click on the body is Open (the Open button is the
/// accessible path).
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
